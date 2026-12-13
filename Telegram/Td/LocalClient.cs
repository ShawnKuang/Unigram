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
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Common;
using Telegram.Td.Api;
using Windows.Storage;
using JsonValue = System.Text.Json.Nodes.JsonValue;

#nullable enable

namespace Telegram.Td
{
    /// <summary>
    /// Fork addition: a fully local stand-in for TDLib (this fork is an offline chat
    /// viewer, so <see cref="IsEnabled"/> is unconditionally true). Mirrors the shape of
    /// <see cref="MockClient"/> - requests are answered and updates emitted on one
    /// dedicated thread, in order, as TDLib's do - but backed by <see cref="LocalStore"/>
    /// (SQLite) instead of a scenario file: seeded chat on first run, history paging and
    /// text search in SQL, send/edit/delete operating on stored rows, and any message
    /// editable regardless of sender (the point of the fork). Unhandled requests fall
    /// back to Ok so no caller is left waiting.
    /// </summary>
    public sealed class LocalClient
    {
        /// <summary>Always true in this fork: the app never touches tdjson.dll.</summary>
        public static bool IsEnabled => true;

        private const long MyId = LocalStore.MyId;

        private const string OkJson = "{\"@type\":\"ok\"}";
        private const string NotFoundJson = "{\"@type\":\"error\",\"code\":404,\"message\":\"Not Found\"}";
        private const string ApplicationConfigJson = "{\"@type\":\"jsonValueObject\",\"members\":[]}";
        private const string UserFullInfoJson = """{ "@type": "userFullInfo", "can_be_called": true, "supports_video_calls": true, "gift_settings": { "@type": "giftSettings", "show_gift_button": false, "accepted_gift_types": { "@type": "acceptedGiftTypes", "unlimited_gifts": true, "limited_gifts": true, "upgraded_gifts": true, "gifts_from_channels": true, "premium_subscription": true } } }""";
        private const string BasicGroupFullInfoJson = """{ "@type": "basicGroupFullInfo", "description": "", "creator_user_id": 1000001, "members": [], "can_hide_members": false, "can_toggle_aggressive_anti_spam": false, "bot_commands": [] }""";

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
        private readonly LocalStore _store;
        private bool _started;

        public int Id { get; }

        public LocalClient(ClientResultHandler handler)
        {
            _handler = handler;
            Id = Interlocked.Increment(ref _nextId);

            LocalStore store;
            try
            {
                var folder = string.Empty;
                try
                {
                    if (ApplicationData.Current.LocalSettings.Values.TryGetValue("LocalViewerDbFolder", out var saved))
                    {
                        folder = saved as string ?? string.Empty;
                    }
                }
                catch { }
                var path = folder.Length > 0 ? Path.Combine(folder, "local-viewer.db") : Path.Combine(AppPaths.LocalPath, "local-viewer.db");
                store = new LocalStore(path);
            }
            catch (Exception)
            {
                // Same SQL code paths, just without persistence.
                store = new LocalStore(":memory:");
            }
            _store = store;
            _store.SeedIfEmpty();

            Post(EmitWaitParameters);
        }

        private static bool IsChinese(string? languageCode)
        {
            return languageCode != null && languageCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Synchronous requests (<see cref="Client.Execute"/>) answered locally.</summary>
        public static Object ExecuteLocal(Function function)
        {
            switch (function)
            {
                // No language database on disk: the caller falls back to the strings
                // the app ships with, exactly as it does for MockClient pack misses.
                case GetLanguagePackString pack when IsChinese(pack.LanguagePackId) && LocalZhStrings.TryGet(pack.Key, out var value):
                    return new LanguagePackStringValueOrdinary(value);
                case GetLanguagePackString:
                    // Misses (and every other language) fall back to the app's embedded
                    // English table, as upstream does without a downloaded pack.
                    return new Error(404, "Not Found");
                case GetThemeParametersJsonString:
                    return new Text(string.Empty);
                case CleanFileName clean:
                    return new Text(clean.FileName);
                default:
                    return new Ok();
            }
        }

        /// <summary>
        /// Imports a Telegram Desktop JSON export (<c>result.json</c>) into the local
        /// store and broadcasts the new chats/users. Runs on the dispatch thread like
        /// every other store access; Phase 4's file picker calls this.
        /// </summary>
        public Task<(int Chats, int Messages)> ImportExportAsync(string json)
        {
            var source = new TaskCompletionSource<(int Chats, int Messages)>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try
                {
                    var (chatIds, userIds, count) = _store.ImportTelegramExport(json);
                    foreach (var userId in userIds)
                    {
                        var userJson = _store.GetUserJson(userId);
                        if (userJson != null)
                        {
                            Emit(new JsonObject { ["@type"] = "updateUser", ["user"] = JsonNode.Parse(userJson) }.ToJsonString());
                        }
                    }
                    foreach (var chatId in chatIds)
                    {
                        var row = _store.GetChat(chatId);
                        if (row == null)
                        {
                            continue;
                        }
                        EmitChatRow(row);
                    }
                    source.SetResult((chatIds.Count, count));
                }
                catch (Exception ex)
                {
                    source.SetException(ex);
                }
            });
            return source.Task;
        }

        /// <summary>
        /// Imports a telegram-saver user archive folder (the one containing archive.db)
        /// into the local store and broadcasts the new chats/users. Runs on the dispatch
        /// thread like every other store access.
        /// </summary>
        public Task<(int Chats, int Messages)> ImportArchiveFolderAsync(string folderPath)
        {
            var source = new TaskCompletionSource<(int Chats, int Messages)>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try
                {
                    var dbPath = Path.Combine(folderPath, "archive.db");
                    if (!System.IO.File.Exists(dbPath))
                    {
                        throw new FileNotFoundException(dbPath);
                    }
                    var (chatIds, userIds, count) = _store.ImportSaverArchive(dbPath, folderPath);
                    foreach (var userId in userIds)
                    {
                        var userJson = _store.GetUserJson(userId);
                        if (userJson != null)
                        {
                            Emit(new JsonObject { ["@type"] = "updateUser", ["user"] = JsonNode.Parse(userJson) }.ToJsonString());
                        }
                    }
                    foreach (var chatId in chatIds)
                    {
                        var row = _store.GetChat(chatId);
                        if (row != null)
                        {
                            EmitChatRow(row);
                        }
                    }
                    source.SetResult((chatIds.Count, count));
                }
                catch (Exception ex)
                {
                    source.SetException(ex);
                }
            });
            return source.Task;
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

            foreach (var userId in _store.ListUserIds())
            {
                var userJson = _store.GetUserJson(userId);
                if (userJson != null)
                {
                    Emit(new JsonObject { ["@type"] = "updateUser", ["user"] = JsonNode.Parse(userJson) }.ToJsonString());
                }
            }

            Emit("{\"@type\":\"updateAuthorizationState\",\"authorization_state\":{\"@type\":\"authorizationStateReady\"}}");
            Emit("{\"@type\":\"updateConnectionState\",\"state\":{\"@type\":\"connectionStateReady\"}}");

            foreach (var row in _store.ListChats())
            {
                EmitChatRow(row);
            }
        }

        private void EmitChatRow(LocalStore.ChatRow row)
        {
            if (row.TypeJson.IndexOf("chatTypeSupergroup", StringComparison.Ordinal) >= 0)
            {
                Emit(new JsonObject
                {
                    ["@type"] = "updateSupergroup",
                    ["supergroup"] = LocalStore.BuildSupergroupJson(row.BasicGroupId, row.MemberCount)
                }.ToJsonString());
            }
            else if (row.BasicGroupId != 0)
            {
                Emit(new JsonObject
                {
                    ["@type"] = "updateBasicGroup",
                    ["basic_group"] = LocalStore.BuildBasicGroupJson(row.BasicGroupId, row.MemberCount)
                }.ToJsonString());
            }
            Emit(new JsonObject { ["@type"] = "updateNewChat", ["chat"] = BuildChatJson(row) }.ToJsonString());
        }

        private JsonObject BuildChatJson(LocalStore.ChatRow row)
        {
            var last = _store.GetLastMessage(row.Id);
            return LocalStore.BuildChatJson(row, last?.Id ?? 0, last?.Json);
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
                    var chatRow = _store.GetChat(ReadLong(request["chat_id"]));
                    return chatRow != null ? BuildChatJson(chatRow).ToJsonString() : NotFoundJson;
                case "createPrivateChat":
                    return CreatePrivateChatJson(ReadLong(request["user_id"]));
                case "getUser":
                    return _store.GetUserJson(ReadLong(request["user_id"])) ?? NotFoundJson;
                case "getUserFullInfo":
                    var fullInfoUserId = ReadLong(request["user_id"]);
                    return UserFullInfoFor(fullInfoUserId);
                case "getMe":
                    return _store.GetUserJson(MyId) ?? NotFoundJson;
                case "getBasicGroup":
                    return GetBasicGroupJson(ReadLong(request["basic_group_id"]));
                case "getBasicGroupFullInfo":
                    return GetBasicGroupJson(ReadLong(request["basic_group_id"])) != NotFoundJson ? BasicGroupFullInfoJson : NotFoundJson;
                case "getChatHistory":
                    return GetHistoryJson(ReadLong(request["chat_id"]), ReadLong(request["from_message_id"]), (int)ReadLong(request["offset"]), (int)ReadLong(request["limit"]));
                case "searchChatMessages":
                    return SearchJson(ReadLong(request["chat_id"]), (string?)request["query"] ?? string.Empty, ReadLong(request["from_message_id"]), (int)ReadLong(request["offset"]), (int)ReadLong(request["limit"]));
                case "getMessage":
                case "getMessageLocally":
                    var message = _store.GetMessage(ReadLong(request["message_id"]));
                    return message != null && message.ChatId == ReadLong(request["chat_id"]) ? message.ContentJson : NotFoundJson;
                case "getMessages":
                    return GetMessagesJson(ReadLong(request["chat_id"]), request["message_ids"] as JsonArray);
                case "sendMessage":
                    return SendMessageJson(request);
                case "editMessageText":
                    return EditMessageTextJson(request);
                case "editMessageCaption":
                    return EditMessageCaptionJson(request);
                case "deleteMessages":
                    return DeleteMessagesJson(request);
                case "createNewBasicGroupChat":
                    return CreateBasicGroupJson(request);
                case "getLocalizationTargetInfo":
                    return LocalizationInfoJson();
                case "getContacts":
                    return UsersJson();
                case "createNewSupergroupChat":
                    return CreateSupergroupJson(request);
                case "getSupergroup":
                    return GetSupergroupJson(ReadLong(request["supergroup_id"]));
                case "getSupergroupFullInfo":
                    return GetSupergroupFullInfoJson(ReadLong(request["supergroup_id"]));
                case "getChatMember":
                    return ChatMemberJsonFrom(request);
                case "getChatMembers":
                    return ChatMembersJson(request);
                case "toggleChatIsMarkedAsUnread":
                    var unreadChatId = ReadLong(request["chat_id"]);
                    var markedUnread = ReadBool(request["is_marked_as_unread"]);
                    Post(() => Emit(new JsonObject { ["@type"] = "updateChatIsMarkedAsUnread", ["chat_id"] = unreadChatId, ["is_marked_as_unread"] = markedUnread }.ToJsonString()));
                    return OkJson;
                case "getArchiveChatListSettings":
                    return "{\"@type\":\"archiveChatListSettings\",\"archive_and_mute_new_chats_from_unknown_users\":false,\"keep_unmuted_chats_archived\":false,\"keep_chats_from_folders_archived\":false}";
                case "setArchiveChatListSettings":
                    return OkJson;
                case "setChatNotificationSettings":
                    var settingsChatId = ReadLong(request["chat_id"]);
                    var settingsNode = request["notification_settings"]?.DeepClone();
                    Post(() => Emit(new JsonObject { ["@type"] = "updateChatNotificationSettings", ["chat_id"] = settingsChatId, ["notification_settings"] = settingsNode }.ToJsonString()));
                    return OkJson;
                case "forwardMessages":
                    return ForwardMessagesJson(request);
                case "pinChatMessage":
                    return PinChatMessageJson(request, true);
                case "unpinChatMessage":
                    return PinChatMessageJson(request, false);
                case "getChatPinnedMessage":
                    return PinnedMessageJson(ReadLong(request["chat_id"]));
                case "getInstalledStickerSets":
                    return "{\"@type\":\"stickerSets\",\"total_count\":0,\"sets\":[]}";
                case "getRecentStickers":
                case "searchStickers":
                case "getCustomEmojiStickers":
                    return "{\"@type\":\"stickers\",\"stickers\":[]}";
                case "searchMessages":
                    return "{\"@type\":\"foundMessages\",\"total_count\":0,\"messages\":[],\"next_offset\":\"\"}";
                case "getUserPrivacySettingRules":
                    return "{\"@type\":\"userPrivacySettingsRules\",\"rules\":[]}";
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
            // left waiting on a Task that never completes. Phase by phase these cases
            // get properly typed responses instead.
            return OkJson;
        }

        private string CreatePrivateChatJson(long userId)
        {
            foreach (var row in _store.ListChats())
            {
                if (row.PeerId == userId)
                {
                    return BuildChatJson(row).ToJsonString();
                }
            }
            // InitializeReady asks for a private chat with ourselves (Saved Messages in
            // TDLib); the response is discarded there, so the first chat will do.
            var chats = _store.ListChats();
            return chats.Count > 0 ? BuildChatJson(chats[0]).ToJsonString() : NotFoundJson;
        }

        private string GetBasicGroupJson(long basicGroupId)
        {
            foreach (var row in _store.ListChats())
            {
                if (row.BasicGroupId == basicGroupId)
                {
                    return LocalStore.BuildBasicGroupJson(basicGroupId, row.MemberCount).ToJsonString();
                }
            }
            return NotFoundJson;
        }

        private string LocalizationInfoJson()
        {
            JsonObject Pack(string id, string name, string nativeName, string pluralCode, bool installed, int translated)
            {
                return new JsonObject
                {
                    ["@type"] = "languagePackInfo",
                    ["id"] = id,
                    ["base_language_pack_id"] = string.Empty,
                    ["name"] = name,
                    ["native_name"] = nativeName,
                    ["plural_code"] = pluralCode,
                    ["is_official"] = true,
                    ["is_rtl"] = false,
                    ["is_beta"] = false,
                    ["is_installed"] = installed,
                    ["total_string_count"] = 7237,
                    ["translated_string_count"] = translated,
                    ["local_string_count"] = 0,
                    ["translation_url"] = string.Empty
                };
            }

            return new JsonObject
            {
                ["@type"] = "localizationTargetInfo",
                ["language_packs"] = new JsonArray
                {
                    Pack("en", "English", "English", "en", true, 7237),
                    Pack("zh-Hans", "Chinese (Simplified)", "简体中文", "zh", true, 270),
                    Pack("zh-Hant", "Chinese (Traditional)", "繁體中文", "zh", true, 0)
                }
            }.ToJsonString();
        }

        private string UsersJson()
        {
            var ids = _store.ListUserIds();
            return new JsonObject
            {
                ["@type"] = "users",
                ["total_count"] = ids.Count,
                ["user_ids"] = ToJsonArray(ids)
            }.ToJsonString();
        }

        private string CreateSupergroupJson(JsonObject request)
        {
            var title = (string?)request["title"] ?? string.Empty;
            var isChannel = ReadBool(request["is_channel"]);
            var supergroupId = _store.AllocateSupergroupId();
            var row = new LocalStore.ChatRow
            {
                Id = -supergroupId,
                Title = title.Length > 0 ? title : (isChannel ? "Channel" : "Group"),
                TypeJson = "{\"@type\":\"chatTypeSupergroup\",\"supergroup_id\":" + supergroupId.ToString(CultureInfo.InvariantCulture) + "}",
                PeerId = 0,
                BasicGroupId = supergroupId,
                MemberCount = 1
            };
            _store.InsertChat(row);
            Post(() => EmitChatRow(row));
            return BuildChatJson(row).ToJsonString();
        }

        private LocalStore.ChatRow? FindSupergroupRow(long supergroupId)
        {
            foreach (var row in _store.ListChats())
            {
                if (row.BasicGroupId == supergroupId && row.TypeJson.IndexOf("chatTypeSupergroup", StringComparison.Ordinal) >= 0)
                {
                    return row;
                }
            }
            return null;
        }

        private string GetSupergroupJson(long supergroupId)
        {
            var row = FindSupergroupRow(supergroupId);
            return row != null ? LocalStore.BuildSupergroupJson(supergroupId, row.MemberCount).ToJsonString() : NotFoundJson;
        }

        private string GetSupergroupFullInfoJson(long supergroupId)
        {
            var row = FindSupergroupRow(supergroupId);
            if (row == null)
            {
                return NotFoundJson;
            }
            return new JsonObject
            {
                ["@type"] = "supergroupFullInfo",
                ["description"] = string.Empty,
                ["member_count"] = row.MemberCount,
                ["administrator_count"] = 0,
                ["restricted_count"] = 0,
                ["banned_count"] = 0,
                ["linked_chat_id"] = 0L,
                ["slow_mode_delay"] = 0
            }.ToJsonString();
        }

        private static JsonObject ChatMemberNode(long userId)
        {
            return new JsonObject
            {
                ["@type"] = "chatMember",
                ["member_id"] = new JsonObject { ["@type"] = "messageSenderUser", ["user_id"] = userId },
                ["tag"] = string.Empty,
                ["inviter_user_id"] = MyId,
                ["joined_chat_date"] = LocalStore.Now(),
                ["status"] = new JsonObject { ["@type"] = "chatMemberStatusMember", ["member_until_date"] = 0 }
            };
        }

        private string ChatMemberJsonFrom(JsonObject request)
        {
            var senderId = request["member_id"] is JsonObject member ? ReadLong(member["user_id"]) : 0L;
            return ChatMemberNode(senderId).ToJsonString();
        }

        private string ChatMembersJson(JsonObject request)
        {
            var limit = (int)ReadLong(request["limit"]);
            var members = new JsonArray();
            foreach (var userId in _store.ListUserIds())
            {
                if (limit > 0 && members.Count >= limit)
                {
                    break;
                }
                members.Add(ChatMemberNode(userId));
            }
            return new JsonObject
            {
                ["@type"] = "chatMembers",
                ["total_count"] = _store.ListUserIds().Count,
                ["members"] = members
            }.ToJsonString();
        }

        private string ForwardMessagesJson(JsonObject request)
        {
            var targetChatId = ReadLong(request["chat_id"]);
            var fromChatId = ReadLong(request["from_chat_id"]);
            if (_store.GetChat(targetChatId) == null)
            {
                return NotFoundJson;
            }

            var copies = new List<string>();
            if (request["message_ids"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    var source = _store.GetMessage(ReadLong(node));
                    if (source == null || source.ChatId != fromChatId)
                    {
                        continue;
                    }
                    var id = _store.AllocateMessageId();
                    var now = LocalStore.Now();
                    var message = LocalStore.BuildMessageJson(id, targetChatId, source.SenderId, source.SenderId == MyId, source.Text, now, 0);
                    if (JsonNode.Parse(source.ContentJson) is JsonObject sourceMessage && sourceMessage["content"] is JsonObject content)
                    {
                        message["content"] = content.DeepClone();
                    }
                    var json = message.ToJsonString();
                    _store.InsertMessage(new LocalStore.MessageRow
                    {
                        Id = id,
                        ChatId = targetChatId,
                        SenderId = source.SenderId,
                        IsOutgoing = source.SenderId == MyId,
                        Date = now,
                        EditDate = 0,
                        ReplyToId = 0,
                        Text = source.Text,
                        ContentJson = json
                    });
                    copies.Add(json);
                }
            }

            if (copies.Count > 0)
            {
                Post(() =>
                {
                    foreach (var copy in copies)
                    {
                        Emit(new JsonObject { ["@type"] = "updateNewMessage", ["message"] = JsonNode.Parse(copy) }.ToJsonString());
                    }
                    Emit(BuildLastMessageUpdate(targetChatId, _store.GetLastMessage(targetChatId)));
                });
            }

            return new JsonObject
            {
                ["@type"] = "messages",
                ["total_count"] = copies.Count,
                ["messages"] = ToJsonArray(copies)
            }.ToJsonString();
        }

        private string PinChatMessageJson(JsonObject request, bool pin)
        {
            var chatId = ReadLong(request["chat_id"]);
            if (_store.GetChat(chatId) == null)
            {
                return NotFoundJson;
            }
            var messageId = pin ? ReadLong(request["message_id"]) : 0L;
            _store.SetMeta("pinned:" + chatId.ToString(CultureInfo.InvariantCulture), messageId.ToString(CultureInfo.InvariantCulture));
            return OkJson;
        }

        private string PinnedMessageJson(long chatId)
        {
            var raw = _store.GetMeta("pinned:" + chatId.ToString(CultureInfo.InvariantCulture));
            if (raw != null && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var messageId) && messageId != 0)
            {
                var row = _store.GetMessage(messageId);
                if (row != null && row.ChatId == chatId)
                {
                    return row.ContentJson;
                }
            }
            return NotFoundJson;
        }

        private string UserFullInfoFor(long userId)
        {
            if (_store.GetUserJson(userId) == null)
            {
                return NotFoundJson;
            }
            var meta = _store.GetMeta("fullinfo:" + userId.ToString(CultureInfo.InvariantCulture));
            if (meta == null)
            {
                return UserFullInfoJson;
            }
            try
            {
                var info = JsonNode.Parse(UserFullInfoJson)!.AsObject();
                var extra = JsonNode.Parse(meta)!.AsObject();
                if (extra["bio"] is JsonNode bio)
                {
                    info["bio"] = bio.DeepClone();
                }
                if (extra["common_chats_count"] is JsonNode common)
                {
                    info["common_chats_count"] = common.DeepClone();
                }
                return info.ToJsonString();
            }
            catch (Exception)
            {
                return UserFullInfoJson;
            }
        }

        private string SendMessageJson(JsonObject request)
        {
            var chatId = ReadLong(request["chat_id"]);
            if (_store.GetChat(chatId) == null)
            {
                return NotFoundJson;
            }

            var replyToId = 0L;
            if (request["reply_to"] is JsonObject reply && (string?)reply["@type"] == "messageReplyToMessage")
            {
                replyToId = ReadLong(reply["message_id"]);
            }

            var content = request["input_message_content"] as JsonObject;
            var (contentJson, text) = BuildOutgoingContent(content);

            var id = _store.AllocateMessageId();
            var now = LocalStore.Now();
            var message = LocalStore.BuildMessageJson(id, chatId, MyId, true, text, now, replyToId);
            message["content"] = contentJson;
            var json = message.ToJsonString();

            _store.InsertMessage(new LocalStore.MessageRow
            {
                Id = id,
                ChatId = chatId,
                SenderId = MyId,
                IsOutgoing = true,
                Date = now,
                EditDate = 0,
                ReplyToId = replyToId,
                Text = text,
                ContentJson = json
            });

            // After this response, as TDLib orders them: the message lands in the
            // chat's history and becomes its last message.
            Post(() => EmitSentMessage(chatId, json));
            return json;
        }

        private void EmitSentMessage(long chatId, string messageJson)
        {
            Emit(new JsonObject { ["@type"] = "updateNewMessage", ["message"] = JsonNode.Parse(messageJson) }.ToJsonString());
            Emit(new JsonObject
            {
                ["@type"] = "updateChatLastMessage",
                ["chat_id"] = chatId,
                ["last_message"] = JsonNode.Parse(messageJson),
                ["positions"] = new JsonArray { LocalStore.MainPosition() }
            }.ToJsonString());
        }

        private static (JsonObject Content, string Text) BuildOutgoingContent(JsonObject? content)
        {
            if (content == null)
            {
                return (LocalStore.TextContentJson(string.Empty), string.Empty);
            }

            switch ((string?)content["@type"])
            {
                case "messageText":
                    var text = ReadFormattedText(content["text"]);
                    return (LocalStore.TextContentJson(text), text);
                case "messagePhoto":
                    var path = ReadLocalFilePath(content["photo"]);
                    var caption = CaptionNode(content);
                    return (PhotoContentJson(path, caption, ReadBool(content["show_caption_above_media"]), ReadBool(content["has_spoiler"])), ReadFormattedText(content["caption"]));
                case "messageDocument":
                    var documentPath = ReadLocalFilePath(content["document"]?["document"]);
                    var documentCaption = CaptionNode(content);
                    return (DocumentContentJson(documentPath, documentCaption), ReadFormattedText(content["caption"]));
                default:
                    // Other input types (voice, video, stickers, ...) degrade to an
                    // empty text bubble until their builders land; the send still
                    // round-trips instead of stalling the composer.
                    return (LocalStore.TextContentJson(string.Empty), string.Empty);
            }
        }

        private string EditMessageTextJson(JsonObject request)
        {
            var chatId = ReadLong(request["chat_id"]);
            var messageId = ReadLong(request["message_id"]);
            var row = _store.GetMessage(messageId);
            if (row == null || row.ChatId != chatId)
            {
                return NotFoundJson;
            }

            var content = request["input_message_content"] as JsonObject;
            var text = content != null ? ReadFormattedText(content["text"]) : row.Text;
            var newContent = content != null && (string?)content["@type"] == "messageText"
                ? LocalStore.TextContentJson(text)
                : content?.DeepClone() as JsonObject ?? LocalStore.TextContentJson(text);

            return ApplyEdit(row, newContent, text);
        }

        private string EditMessageCaptionJson(JsonObject request)
        {
            var chatId = ReadLong(request["chat_id"]);
            var messageId = ReadLong(request["message_id"]);
            var row = _store.GetMessage(messageId);
            if (row == null || row.ChatId != chatId)
            {
                return NotFoundJson;
            }

            var caption = request["caption"]?.DeepClone() as JsonObject ?? FormattedEmptyJson();
            var text = ReadFormattedText(request["caption"]);

            if (JsonNode.Parse(row.ContentJson) is not JsonObject message)
            {
                return NotFoundJson;
            }
            if (message["content"] is not JsonObject messageContent)
            {
                message["content"] = LocalStore.TextContentJson(text);
                return ApplyEdit(row, LocalStore.TextContentJson(text), text, message);
            }

            if (messageContent.ContainsKey("caption"))
            {
                messageContent["caption"] = caption;
                if (messageContent.ContainsKey("show_caption_above_media"))
                {
                    messageContent["show_caption_above_media"] = ReadBool(request["show_caption_above_media"]);
                }
            }
            else if ((string?)messageContent["@type"] == "messageText")
            {
                messageContent["text"] = caption;
            }
            else
            {
                return row.ContentJson;
            }

            return ApplyEdit(row, messageContent, text, message);
        }

        private string ApplyEdit(LocalStore.MessageRow row, JsonObject newContent, string text, JsonObject? message = null)
        {
            message ??= JsonNode.Parse(row.ContentJson) as JsonObject;
            if (message == null)
            {
                return NotFoundJson;
            }

            var now = LocalStore.Now();
            message["content"] = newContent;
            message["edit_date"] = now;
            var json = message.ToJsonString();

            _store.UpdateMessageContent(row.Id, text, now, json);

            var contentJson = newContent.ToJsonString();
            Post(() =>
            {
                Emit(new JsonObject
                {
                    ["@type"] = "updateMessageContent",
                    ["chat_id"] = row.ChatId,
                    ["message_id"] = row.Id,
                    ["new_content"] = JsonNode.Parse(contentJson)
                }.ToJsonString());
                Emit(new JsonObject
                {
                    ["@type"] = "updateMessageEdited",
                    ["chat_id"] = row.ChatId,
                    ["message_id"] = row.Id,
                    ["edit_date"] = now
                }.ToJsonString());
            });

            return json;
        }

        private string DeleteMessagesJson(JsonObject request)
        {
            var chatId = ReadLong(request["chat_id"]);
            var ids = new List<long>();
            if (request["message_ids"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    var id = ReadLong(node);
                    var row = id != 0 ? _store.GetMessage(id) : null;
                    if (row != null && row.ChatId == chatId)
                    {
                        ids.Add(id);
                    }
                }
            }

            _store.DeleteMessages(ids);

            if (ids.Count > 0)
            {
                var last = _store.GetLastMessage(chatId);
                Post(() =>
                {
                    Emit(new JsonObject
                    {
                        ["@type"] = "updateDeleteMessages",
                        ["chat_id"] = chatId,
                        ["message_ids"] = ToJsonArray(ids),
                        ["is_permanent"] = true,
                        ["from_cache"] = false
                    }.ToJsonString());
                    Emit(BuildLastMessageUpdate(chatId, last));
                });
            }

            return OkJson;
        }

        private string BuildLastMessageUpdate(long chatId, (long Id, string Json)? last)
        {
            var update = new JsonObject
            {
                ["@type"] = "updateChatLastMessage",
                ["chat_id"] = chatId,
                ["positions"] = new JsonArray { LocalStore.MainPosition() }
            };
            if (last != null)
            {
                update["last_message"] = JsonNode.Parse(last.Value.Json);
            }
            return update.ToJsonString();
        }

        private string CreateBasicGroupJson(JsonObject request)
        {
            var title = (string?)request["title"] ?? string.Empty;
            var userIds = new List<long>();
            if (request["user_ids"] is JsonArray array)
            {
                foreach (var node in array)
                {
                    userIds.Add(ReadLong(node));
                }
            }

            var basicGroupId = _store.AllocateBasicGroupId();
            var chatId = -basicGroupId;
            var row = new LocalStore.ChatRow
            {
                Id = chatId,
                Title = title.Length > 0 ? title : "New group",
                TypeJson = "{\"@type\":\"chatTypeBasicGroup\",\"basic_group_id\":" + basicGroupId.ToString(CultureInfo.InvariantCulture) + "}",
                PeerId = 0,
                BasicGroupId = basicGroupId,
                MemberCount = userIds.Count + 1
            };
            _store.InsertChat(row);

            foreach (var userId in userIds)
            {
                if (userId != 0 && _store.GetUserJson(userId) == null)
                {
                    _store.UpsertUser(userId, LocalStore.BuildUserJson(userId, "User " + (userId % 100000).ToString(CultureInfo.InvariantCulture), string.Empty, string.Empty).ToJsonString());
                }
            }

            Post(() => EmitChatRow(row));

            return new JsonObject
            {
                ["@type"] = "createdBasicGroupChat",
                ["chat_id"] = chatId,
                ["failed_to_add_members"] = new JsonObject { ["@type"] = "failedToAddMembers", ["user_ids"] = new JsonArray() }
            }.ToJsonString();
        }

        private string GetHistoryJson(long chatId, long fromMessageId, int offset, int limit)
        {
            if (_store.GetChat(chatId) == null)
            {
                return "{\"@type\":\"messages\",\"total_count\":0,\"messages\":[]}";
            }

            var (total, messages) = _store.GetHistory(chatId, fromMessageId, offset, limit);
            return new JsonObject
            {
                ["@type"] = "messages",
                ["total_count"] = total,
                ["messages"] = ToJsonArray(messages)
            }.ToJsonString();
        }

        private string SearchJson(long chatId, string query, long fromMessageId, int offset, int limit)
        {
            var (total, messages, next) = _store.Search(chatId, query, fromMessageId, offset, limit);
            return new JsonObject
            {
                ["@type"] = "foundChatMessages",
                ["total_count"] = total,
                ["messages"] = ToJsonArray(messages),
                ["next_from_message_id"] = next
            }.ToJsonString();
        }

        private string GetMessagesJson(long chatId, JsonArray? messageIds)
        {
            var messages = new List<string>();
            if (messageIds != null)
            {
                foreach (var node in messageIds)
                {
                    var row = _store.GetMessage(ReadLong(node));
                    if (row != null && row.ChatId == chatId)
                    {
                        messages.Add(row.ContentJson);
                    }
                }
            }

            return new JsonObject
            {
                ["@type"] = "messages",
                ["total_count"] = messages.Count,
                ["messages"] = ToJsonArray(messages)
            }.ToJsonString();
        }

        private static JsonObject PhotoContentJson(string path, JsonObject caption, bool showAbove, bool spoiler)
        {
            return new JsonObject
            {
                ["@type"] = "messagePhoto",
                ["photo"] = new JsonObject
                {
                    ["@type"] = "photo",
                    ["id"] = "0",
                    ["has_stickers"] = false,
                    ["sizes"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["@type"] = "photoSize",
                            ["type"] = "y",
                            ["photo"] = FileJson(path),
                            ["width"] = 0,
                            ["height"] = 0,
                            ["progressive_sizes"] = new JsonArray()
                        }
                    }
                },
                ["caption"] = caption,
                ["show_caption_above_media"] = showAbove,
                ["has_spoiler"] = spoiler
            };
        }

        private static JsonObject DocumentContentJson(string path, JsonObject caption)
        {
            return new JsonObject
            {
                ["@type"] = "messageDocument",
                ["document"] = new JsonObject
                {
                    ["@type"] = "document",
                    ["id"] = 0L,
                    ["file_name"] = Path.GetFileName(path),
                    ["mime_type"] = "application/octet-stream",
                    ["duration"] = 0,
                    ["date"] = LocalStore.Now(),
                    ["file"] = FileJson(path)
                },
                ["caption"] = caption
            };
        }

        private static JsonObject FileJson(string path)
        {
            long size = 0;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch (Exception)
            {
            }

            return new JsonObject
            {
                ["@type"] = "file",
                ["id"] = 0,
                ["size"] = size,
                ["expected_size"] = size,
                ["local"] = new JsonObject
                {
                    ["@type"] = "localFile",
                    ["path"] = path,
                    ["can_be_downloaded"] = false,
                    ["can_be_deleted"] = true,
                    ["is_downloading_active"] = false,
                    ["is_downloading_completed"] = true,
                    ["download_offset"] = 0L,
                    ["downloaded_prefix_size"] = 0L,
                    ["downloaded_size"] = size
                },
                ["remote"] = new JsonObject
                {
                    ["@type"] = "remoteFile",
                    ["id"] = string.Empty,
                    ["unique_id"] = string.Empty,
                    ["is_uploading_active"] = false,
                    ["is_uploading_completed"] = true,
                    ["uploaded_size"] = 0L
                }
            };
        }

        private static JsonObject CaptionNode(JsonObject content)
        {
            return content["caption"]?.DeepClone() as JsonObject ?? FormattedEmptyJson();
        }

        private static JsonObject FormattedEmptyJson()
        {
            return new JsonObject { ["@type"] = "formattedText", ["text"] = string.Empty, ["entities"] = new JsonArray() };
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

        private static JsonArray ToJsonArray(IEnumerable<string> jsons)
        {
            var array = new JsonArray();
            foreach (var json in jsons)
            {
                array.Add(JsonNode.Parse(json));
            }
            return array;
        }

        private static JsonArray ToJsonArray(IEnumerable<long> ids)
        {
            var array = new JsonArray();
            foreach (var id in ids)
            {
                array.Add(id);
            }
            return array;
        }

        private static string ReadFormattedText(JsonNode? node)
        {
            return node is JsonObject formatted ? (string?)formatted["text"] ?? string.Empty : string.Empty;
        }

        private static string ReadLocalFilePath(JsonNode? node)
        {
            return node is JsonObject file ? (string?)file["path"] ?? string.Empty : string.Empty;
        }

        private static bool ReadBool(JsonNode? node)
        {
            return node is JsonValue value && value.TryGetValue<bool>(out var result) && result;
        }

        private static long ReadLong(JsonNode? node)
        {
            return LocalStore.ReadLong(node);
        }
    }
}
