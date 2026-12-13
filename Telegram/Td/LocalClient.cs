//
// Copyright (c) Fela Ameghino 2015-2026
//
// Distributed under the GNU General Public License v3.0. (See accompanying
// file LICENSE or copy at https://www.gnu.org/licenses/gpl-3.0.txt)
//

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Telegram.Common;
using Telegram.Td.Api;
using JsonValue = System.Text.Json.Nodes.JsonValue;

#nullable enable

namespace Telegram.Td
{
    /// <summary>
    /// Fork addition: a fully local stand-in for TDLib (this fork is an offline chat
    /// viewer, so <see cref="IsEnabled"/> is unconditionally true). Mirrors the shape of
    /// <see cref="MockClient"/> - requests are answered and updates emitted on one
    /// dedicated thread, in order, as TDLib's do - but the scenario is built in code:
    /// one seeded private chat, an in-memory message list, and send-message handling
    /// that appends to that list and broadcasts the usual updates. Requests that are
    /// not handled fall back to Ok so no caller is left waiting; Phase 3 replaces
    /// the fallback case by case as the viewer grows write operations.
    /// </summary>
    public sealed class LocalClient
    {
        /// <summary>Always true in this fork: the app never touches tdjson.dll.</summary>
        public static bool IsEnabled => true;

        private const long MyId = 1000001;
        private const long PeerId = 2000002;
        private const long ChatId = 3000003;

        private const string OkJson = "{\"@type\":\"ok\"}";
        private const string NotFoundJson = "{\"@type\":\"error\",\"code\":404,\"message\":\"Not Found\"}";
        private const string ApplicationConfigJson = "{\"@type\":\"jsonValueObject\",\"members\":[]}";

        // Verbatim completions from MockClient.Templates: what TDLib always sends and
        // the generated classes leave null when a field is absent.
        private const string PermissionsJson = """{ "can_send_basic_messages": true, "can_send_audios": true, "can_send_documents": true, "can_send_photos": true, "can_send_videos": true, "can_send_video_notes": true, "can_send_voice_notes": true, "can_send_polls": true, "can_send_other_messages": true, "can_add_link_previews": true, "can_react_to_messages": true, "can_edit_tag": false, "can_change_info": true, "can_invite_users": true, "can_pin_messages": true, "can_create_topics": true }""";
        private const string NotificationSettingsJson = """{ "@type": "chatNotificationSettings", "use_default_mute_for": true, "mute_for": 0, "use_default_sound": true, "sound_id": "0", "use_default_show_preview": true, "show_preview": true, "use_default_mute_stories": true, "mute_stories": false, "use_default_story_sound": true, "story_sound_id": "0", "use_default_show_story_poster": true, "show_story_poster": true, "use_default_disable_pinned_message_notifications": true, "disable_pinned_message_notifications": false, "use_default_disable_mention_notifications": true, "disable_mention_notifications": false }""";
        private const string AvailableReactionsJson = """{ "@type": "chatAvailableReactionsAll", "max_reaction_count": 11 }""";
        private const string VideoChatJson = """{ "@type": "videoChat", "group_call_id": 0, "has_participants": false }""";
        private const string UserFullInfoJson = """{ "@type": "userFullInfo", "can_be_called": true, "supports_video_calls": true, "gift_settings": { "@type": "giftSettings", "show_gift_button": false, "accepted_gift_types": { "@type": "acceptedGiftTypes", "unlimited_gifts": true, "limited_gifts": true, "upgraded_gifts": true, "gifts_from_channels": true, "premium_subscription": true } } }""";

        private static readonly HashSet<string> _acknowledged = new()
        {
            "setOption",
            "setNetworkType",
            "closeChat",
            "viewMessages",
            "setChatDraftMessage",
            "sendChatAction",
            "cancelDownloadFile",
            "readAllChatMentions",
            "readAllChatReactions"
        };

        // Responses and updates go out on one thread of their own, in order, as TDLib's do.
        private static readonly BlockingCollection<Action> _queue = new();
        private static readonly object _threadLock = new();
        private static Thread? _thread;

        // Well clear of the ids td_create_client_id hands out, which count up from 1.
        private static int _nextId = 1 << 20;

        private readonly ClientResultHandler _handler;

        // Message JSON, newest first. Only touched on the dispatch thread.
        private readonly List<(long Id, string Json)> _messages = new();
        private long _nextMessageId = 6L << 20;
        private bool _started;

        public int Id { get; }

        public LocalClient(ClientResultHandler handler)
        {
            _handler = handler;
            Id = Interlocked.Increment(ref _nextId);

            var now = Now();
            Seed(2L << 20, PeerId, false, "Hi. This conversation only exists on this machine.", now - 240, 0);
            Seed(3L << 20, MyId, true, "No Telegram servers involved - everything is local.", now - 180, 0);
            Seed(4L << 20, PeerId, false, "Right-click any bubble to edit it.", now - 120, 0);
            Seed(5L << 20, MyId, true, "And sending lands here instantly.", now - 60, 0);
            Seed(6L << 20, PeerId, false, "Try typing something below.", now - 15, 0);

            Post(EmitWaitParameters);
        }

        private void Seed(long id, long senderId, bool outgoing, string text, int date, long replyToId)
        {
            _messages.Insert(0, (id, BuildMessageJson(id, senderId, outgoing, text, date, replyToId).ToJsonString()));
        }

        /// <summary>Synchronous requests (<see cref="Client.Execute"/>) answered locally.</summary>
        public static Object ExecuteLocal(Function function)
        {
            switch (function)
            {
                // No language database on disk: the caller falls back to the strings
                // the app ships with, exactly as it does for MockClient pack misses.
                case GetLanguagePackString:
                    return new Error(404, "Not Found");
                case GetThemeParametersJsonString:
                    return new Text(string.Empty);
                case CleanFileName clean:
                    return new Text(clean.FileName);
                default:
                    return new Ok();
            }
        }

        public void Send(Function function, Action<Object>? handler)
        {
            string request;
            using (var buffer = new ArrayPoolBufferWriter())
            {
                ClientJson.ToJson(buffer, function);
                request = Encoding.UTF8.GetString(buffer.Bytes, 0, buffer.WrittenCount);
            }

            Post(() => Handle(request, handler));
        }

        private static void Post(Action action)
        {
            lock (_threadLock)
            {
                if (_thread == null)
                {
                    _thread = new Thread(Run)
                    {
                        Name = "TdLocal",
                        IsBackground = true
                    };
                    _thread.Start();
                }
            }

            _queue.Add(action);
        }

        private static void Run()
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                action();
            }
        }

        private void Handle(string request, Action<Object>? handler)
        {
            string response;
            try
            {
                response = Respond(JsonNode.Parse(request)!.AsObject());
            }
            catch (Exception)
            {
                response = ErrorJson(500, "LOCAL_FAILED");
            }

            // Outside the catch, as in MockClient: an exception in the app's own handler
            // must surface as it would with TDLib, not be filed as a local-engine error.
            var result = Parse(response);
            if (result != null)
            {
                handler?.Invoke(result);
            }
        }

        private void Emit(string update)
        {
            var result = Parse(update);
            if (result != null)
            {
                _handler.OnResult(result);
            }
        }

        private Object? Parse(string json)
        {
            try
            {
                return ClientJson.FromJson(json, _handler);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void EmitWaitParameters()
        {
            Emit("{\"@type\":\"updateAuthorizationState\",\"authorization_state\":{\"@type\":\"authorizationStateWaitTdlibParameters\"}}");
        }

        private void EmitStartup()
        {
            // my_id first: InitializeReady reads Options.MyId the moment Ready lands.
            Emit(new JsonObject
            {
                ["@type"] = "updateOption",
                ["name"] = "my_id",
                ["value"] = new JsonObject { ["@type"] = "optionValueInteger", ["value"] = MyId.ToString(CultureInfo.InvariantCulture) }
            }.ToJsonString());

            Emit(UpdateUserJson(BuildUserJson(MyId, "Local", "User", "")));
            Emit("{\"@type\":\"updateAuthorizationState\",\"authorization_state\":{\"@type\":\"authorizationStateReady\"}}");
            Emit("{\"@type\":\"updateConnectionState\",\"state\":{\"@type\":\"connectionStateReady\"}}");
            Emit(UpdateUserJson(BuildUserJson(PeerId, "Local", "Peer", "localpeer")));
            Emit(new JsonObject { ["@type"] = "updateNewChat", ["chat"] = BuildChatJson() }.ToJsonString());
        }

        private static string UpdateUserJson(JsonObject user)
        {
            return new JsonObject { ["@type"] = "updateUser", ["user"] = user }.ToJsonString();
        }

        private string Respond(JsonObject request)
        {
            var type = (string?)request["@type"] ?? string.Empty;

            switch (type)
            {
                case "setTdlibParameters":
                    if (!_started)
                    {
                        _started = true;
                        // Queued behind this Ok, which is the order TDLib answers in.
                        Post(EmitStartup);
                    }
                    return OkJson;
                case "getOption":
                    return GetOptionJson((string?)request["name"]);
                case "getApplicationConfig":
                    // UpdateConfig only reads a JsonValueObject; an empty one keeps defaults.
                    return ApplicationConfigJson;
                case "loadChats":
                    // Chats went out as updateNewChat at startup; 404 is how TDLib says a
                    // list has nothing more to load, and anything else re-asks forever.
                    return NotFoundJson;
                case "getChat":
                    return ReadLong(request["chat_id"]) == ChatId ? BuildChatJson().ToJsonString() : NotFoundJson;
                case "createPrivateChat":
                    var userId = ReadLong(request["user_id"]);
                    return userId == MyId || userId == PeerId ? BuildChatJson().ToJsonString() : NotFoundJson;
                case "getUser":
                    return GetUserJson(ReadLong(request["user_id"]));
                case "getUserFullInfo":
                    return ReadLong(request["user_id"]) == MyId || ReadLong(request["user_id"]) == PeerId ? UserFullInfoJson : NotFoundJson;
                case "getMe":
                    return BuildUserJson(MyId, "Local", "User", "").ToJsonString();
                case "getChatHistory":
                    return GetHistoryJson(ReadLong(request["chat_id"]), ReadLong(request["from_message_id"]), (int)ReadLong(request["offset"]), (int)ReadLong(request["limit"]));
                case "searchChatMessages":
                    return SearchJson(ReadLong(request["chat_id"]), (string?)request["query"] ?? string.Empty, ReadLong(request["from_message_id"]), (int)ReadLong(request["offset"]), (int)ReadLong(request["limit"]));
                case "getMessage":
                case "getMessageLocally":
                    return GetMessageJson(ReadLong(request["chat_id"]), ReadLong(request["message_id"])) ?? NotFoundJson;
                case "getMessages":
                    return GetMessagesJson(ReadLong(request["chat_id"]), request["message_ids"] as JsonArray);
                case "sendMessage":
                    return SendMessageJson(request);
                case "close":
                case "destroy":
                case "logOut":
                    // No AuthorizationStateClosed: Session would destroy and re-create
                    // the client in a loop. There is nowhere to log out to.
                    return OkJson;
            }

            if (_acknowledged.Contains(type))
            {
                return OkJson;
            }

            // Fallback for everything not yet implemented: answer Ok so no caller is
            // left waiting on a Task that never completes. Phase 3 replaces these
            // case by case with properly typed responses.
            return OkJson;
        }

        private string SendMessageJson(JsonObject request)
        {
            if (ReadLong(request["chat_id"]) != ChatId)
            {
                return NotFoundJson;
            }

            var text = string.Empty;
            if (request["input_message_content"] is JsonObject content
                && (string?)content["@type"] == "messageText"
                && content["text"] is JsonObject formatted)
            {
                text = (string?)formatted["text"] ?? string.Empty;
            }

            var replyToId = 0L;
            if (request["reply_to"] is JsonObject reply && (string?)reply["@type"] == "messageReplyToMessage")
            {
                replyToId = ReadLong(reply["message_id"]);
            }

            var id = _nextMessageId;
            _nextMessageId += 1L << 20;

            var json = BuildMessageJson(id, MyId, true, text, Now(), replyToId).ToJsonString();
            _messages.Insert(0, (id, json));

            // After this response, as TDLib orders them: the message lands in the
            // chat's history and becomes its last message.
            Post(() =>
            {
                Emit(new JsonObject { ["@type"] = "updateNewMessage", ["message"] = JsonNode.Parse(json) }.ToJsonString());
                Emit(new JsonObject
                {
                    ["@type"] = "updateChatLastMessage",
                    ["chat_id"] = ChatId,
                    ["last_message"] = JsonNode.Parse(json),
                    ["positions"] = new JsonArray { MainPosition() }
                }.ToJsonString());
            });

            return json;
        }

        private string GetUserJson(long userId)
        {
            if (userId == MyId)
            {
                return BuildUserJson(MyId, "Local", "User", "").ToJsonString();
            }

            if (userId == PeerId)
            {
                return BuildUserJson(PeerId, "Local", "Peer", "localpeer").ToJsonString();
            }

            return NotFoundJson;
        }

        private string? GetMessageJson(long chatId, long messageId)
        {
            if (chatId != ChatId)
            {
                return null;
            }

            foreach (var message in _messages)
            {
                if (message.Id == messageId)
                {
                    return message.Json;
                }
            }

            return null;
        }

        private string GetMessagesJson(long chatId, JsonArray? messageIds)
        {
            var messages = new JsonArray();
            if (chatId == ChatId && messageIds != null)
            {
                foreach (var node in messageIds)
                {
                    var json = GetMessageJson(chatId, ReadLong(node));
                    if (json != null)
                    {
                        messages.Add(JsonNode.Parse(json));
                    }
                }
            }

            return new JsonObject
            {
                ["@type"] = "messages",
                ["total_count"] = messages.Count,
                ["messages"] = messages
            }.ToJsonString();
        }

        private string GetHistoryJson(long chatId, long fromMessageId, int offset, int limit)
        {
            if (chatId != ChatId)
            {
                return "{\"@type\":\"messages\",\"total_count\":0,\"messages\":[]}";
            }

            var (start, end) = SliceRange(_messages, fromMessageId, offset, limit);
            var messages = new JsonArray();
            for (int i = start; i < end; i++)
            {
                messages.Add(JsonNode.Parse(_messages[i].Json));
            }

            return new JsonObject
            {
                ["@type"] = "messages",
                ["total_count"] = _messages.Count,
                ["messages"] = messages
            }.ToJsonString();
        }

        private string SearchJson(long chatId, string query, long fromMessageId, int offset, int limit)
        {
            var found = chatId == ChatId && query.Length > 0
                ? _messages.Where(m => m.Json.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList()
                : new List<(long Id, string Json)>();

            var (start, end) = SliceRange(found, fromMessageId, offset, limit);
            var messages = new JsonArray();
            for (int i = start; i < end; i++)
            {
                messages.Add(JsonNode.Parse(found[i].Json));
            }

            return new JsonObject
            {
                ["@type"] = "foundChatMessages",
                ["total_count"] = found.Count,
                ["messages"] = messages,
                ["next_from_message_id"] = end < found.Count && end > start ? found[end - 1].Id : 0L
            }.ToJsonString();
        }

        // Newest first, from the first message older than from_message_id, moved -offset
        // messages newer: TDLib leaves from_message_id itself out at offset 0, and the app
        // finds the start of a chat by a backward load from its oldest message coming
        // back empty. (Same paging contract as MockClient.GetHistory.)
        private static (int Start, int End) SliceRange(List<(long Id, string Json)> messages, long fromMessageId, int offset, int limit)
        {
            var start = 0;
            if (fromMessageId != 0)
            {
                while (start < messages.Count && messages[start].Id >= fromMessageId)
                {
                    start++;
                }
            }

            start = Math.Max(0, start + offset);
            var end = Math.Min(messages.Count, start + Math.Max(0, limit));
            return (start, end);
        }

        private static string GetOptionJson(string? name)
        {
            if (name == "my_id")
            {
                return "{\"@type\":\"optionValueInteger\",\"value\":\"" + MyId.ToString(CultureInfo.InvariantCulture) + "\"}";
            }

            if (name == "version")
            {
                return "{\"@type\":\"optionValueString\",\"value\":\"local\"}";
            }

            return "{\"@type\":\"optionValueString\",\"value\":\"\"}";
        }

        private static string ErrorJson(int code, string message)
        {
            return "{\"@type\":\"error\",\"code\":" + code.ToString(CultureInfo.InvariantCulture) + ",\"message\":" + JsonValue.Create(message)!.ToJsonString() + "}";
        }

        private JsonObject BuildChatJson()
        {
            var chat = new JsonObject
            {
                ["@type"] = "chat",
                ["id"] = ChatId,
                ["title"] = "Local Peer",
                ["type"] = new JsonObject { ["@type"] = "chatTypePrivate", ["user_id"] = PeerId },
                ["accent_color_id"] = 0,
                ["background_custom_emoji_id"] = "0",
                ["profile_accent_color_id"] = -1,
                ["profile_background_custom_emoji_id"] = "0",
                ["permissions"] = JsonNode.Parse(PermissionsJson),
                ["positions"] = new JsonArray { MainPosition() },
                ["chat_lists"] = new JsonArray(),
                ["can_be_deleted_only_for_self"] = true,
                ["notification_settings"] = JsonNode.Parse(NotificationSettingsJson),
                ["available_reactions"] = JsonNode.Parse(AvailableReactionsJson),
                ["video_chat"] = JsonNode.Parse(VideoChatJson),
                ["client_data"] = string.Empty,
                ["unread_count"] = 0
            };

            if (_messages.Count > 0)
            {
                chat["last_message"] = JsonNode.Parse(_messages[0].Json);
                chat["last_read_inbox_message_id"] = _messages[0].Id;
                chat["last_read_outbox_message_id"] = _messages[0].Id;
            }

            return chat;
        }

        private static JsonObject MainPosition()
        {
            return new JsonObject
            {
                ["@type"] = "chatPosition",
                ["list"] = new JsonObject { ["@type"] = "chatListMain" },
                ["order"] = "1000",
                ["is_pinned"] = false
            };
        }

        private static JsonObject BuildUserJson(long id, string firstName, string lastName, string username)
        {
            var usernames = new JsonObject
            {
                ["@type"] = "usernames",
                ["active_usernames"] = username.Length > 0 ? new JsonArray { username } : new JsonArray(),
                ["disabled_usernames"] = new JsonArray(),
                ["editable_username"] = string.Empty,
                ["collectible_usernames"] = new JsonArray()
            };

            return new JsonObject
            {
                ["@type"] = "user",
                ["id"] = id,
                ["first_name"] = firstName,
                ["last_name"] = lastName,
                ["usernames"] = usernames,
                ["phone_number"] = string.Empty,
                ["status"] = new JsonObject { ["@type"] = "userStatusRecently", ["by_my_privacy_settings"] = false },
                ["background_custom_emoji_id"] = "0",
                ["profile_accent_color_id"] = -1,
                ["profile_background_custom_emoji_id"] = "0",
                ["is_contact"] = true,
                ["is_mutual_contact"] = true,
                ["have_access"] = true,
                ["type"] = new JsonObject { ["@type"] = "userTypeRegular" },
                ["language_code"] = string.Empty
            };
        }

        private static JsonObject BuildMessageJson(long id, long senderId, bool outgoing, string text, int date, long replyToMessageId)
        {
            var message = new JsonObject
            {
                ["@type"] = "message",
                ["id"] = id,
                ["sender_id"] = new JsonObject { ["@type"] = "messageSenderUser", ["user_id"] = senderId },
                ["chat_id"] = ChatId,
                ["date"] = date,
                ["edit_date"] = 0,
                ["is_outgoing"] = outgoing,
                ["can_be_saved"] = true,
                ["unread_reactions"] = new JsonArray(),
                ["content"] = new JsonObject
                {
                    ["@type"] = "messageText",
                    ["text"] = new JsonObject
                    {
                        ["@type"] = "formattedText",
                        ["text"] = text,
                        ["entities"] = new JsonArray()
                    }
                }
            };

            if (replyToMessageId != 0)
            {
                message["reply_to"] = new JsonObject
                {
                    ["@type"] = "messageReplyToMessage",
                    ["chat_id"] = ChatId,
                    ["message_id"] = replyToMessageId
                };
            }

            return message;
        }

        private static int Now()
        {
            return (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        // Reads an integer written either way TDLib writes one: int53 as a number, int64 as a string.
        private static long ReadLong(JsonNode? node)
        {
            if (node == null)
            {
                return 0;
            }

            var text = node.ToJsonString().Trim('"');
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : 0;
        }
    }
}
