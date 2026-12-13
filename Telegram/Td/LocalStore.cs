//
// Copyright (c) Fela Ameghino 2015-2026
//
// Distributed under the GNU General Public License v3.0. (See accompanying
// file LICENSE or copy at https://www.gnu.org/licenses/gpl-3.0.txt)
//

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Telegram.Common;

#nullable enable

namespace Telegram.Td
{
    /// <summary>
    /// Fork addition: SQLite storage for <see cref="LocalClient"/>, on the raw
    /// SQLitePCL stack the app already bundles (SQLitePCLRaw.bundle_winsqlite3 via
    /// <see cref="LocalDatabase"/>) - no new package. One row per chat and user;
    /// one row per message carrying the full TDLib message JSON in
    /// <c>content_json</c> plus scalar columns for the queries the viewer runs
    /// (history paging, text search, last message). Message ids are globally
    /// unique, allocated from a meta counter in steps of 2^20 like TDLib server
    /// ids. Every access happens on LocalClient's single dispatch thread.
    /// </summary>
    public sealed class LocalStore : IDisposable
    {
        public const long MyId = 1000001;
        public const long PeerId = 2000002;
        public const long SeedChatId = 3000003;

        private readonly LocalDatabase _db = new();

        public LocalStore(string path)
        {
            _db.Initialize(path);
            _db.CreateTable("chats",
                new[] { "id", "title", "type_json", "peer_id", "basic_group_id", "member_count" },
                new[] { "INTEGER PRIMARY KEY", "TEXT", "TEXT", "INTEGER", "INTEGER", "INTEGER" });
            _db.CreateTable("users",
                new[] { "id", "user_json" },
                new[] { "INTEGER PRIMARY KEY", "TEXT" });
            _db.CreateTable("messages",
                new[] { "id", "chat_id", "sender_id", "is_outgoing", "date", "edit_date", "reply_to_id", "text", "content_json" },
                new[] { "INTEGER PRIMARY KEY", "INTEGER", "INTEGER", "INTEGER", "INTEGER", "INTEGER", "INTEGER", "TEXT", "TEXT" });
            _db.CreateTable("meta",
                new[] { "key", "value" },
                new[] { "TEXT PRIMARY KEY", "TEXT" });
            Exec("CREATE INDEX IF NOT EXISTS idx_messages_chat_date ON messages(chat_id, id);");
        }

        public void Dispose()
        {
            _db.Dispose();
        }

        public sealed class ChatRow
        {
            public long Id;
            public string Title = string.Empty;
            public string TypeJson = string.Empty;
            public long PeerId;
            public long BasicGroupId;
            public int MemberCount;
        }

        public sealed class MessageRow
        {
            public long Id;
            public long ChatId;
            public long SenderId;
            public bool IsOutgoing;
            public int Date;
            public int EditDate;
            public long ReplyToId;
            public string Text = string.Empty;
            public string ContentJson = string.Empty;
        }

        // ------------------------------------------------------------------ meta

        public string? GetMeta(string key)
        {
            var rows = _db.ExecuteSelectionQuery("SELECT value FROM meta WHERE key = ?;", new object[] { key });
            return rows.Count > 0 ? (string?)rows[0][0] : null;
        }

        public void SetMeta(string key, string value)
        {
            Exec("INSERT OR REPLACE INTO meta(key, value) VALUES(?, ?);", key, value);
        }

        public long AllocateMessageId()
        {
            var next = long.TryParse(GetMeta("next_message_id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : (6L << 20);
            SetMeta("next_message_id", (next + (1L << 20)).ToString(CultureInfo.InvariantCulture));
            return next;
        }

        public long AllocateBasicGroupId()
        {
            var next = long.TryParse(GetMeta("next_basic_group_id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : 7000001L;
            SetMeta("next_basic_group_id", (next + 1).ToString(CultureInfo.InvariantCulture));
            return next;
        }

        public long AllocateSupergroupId()
        {
            var next = long.TryParse(GetMeta("next_supergroup_id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : 8000001L;
            SetMeta("next_supergroup_id", (next + 1).ToString(CultureInfo.InvariantCulture));
            return next;
        }

        // ------------------------------------------------------------------ users

        public void UpsertUser(long id, string userJson)
        {
            Exec("INSERT OR REPLACE INTO users(id, user_json) VALUES(?, ?);", id, userJson);
        }

        public string? GetUserJson(long id)
        {
            var rows = _db.ExecuteSelectionQuery("SELECT user_json FROM users WHERE id = ?;", new object[] { id });
            return rows.Count > 0 ? (string?)rows[0][0] : null;
        }

        public List<long> ListUserIds()
        {
            var rows = _db.ExecuteSelectionQuery("SELECT id FROM users ORDER BY id;");
            var ids = new List<long>();
            foreach (var row in rows)
            {
                ids.Add((long)row[0]!);
            }
            return ids;
        }

        // ------------------------------------------------------------------ chats

        public void InsertChat(ChatRow chat)
        {
            Exec("INSERT OR REPLACE INTO chats(id, title, type_json, peer_id, basic_group_id, member_count) VALUES(?, ?, ?, ?, ?, ?);",
                chat.Id, chat.Title, chat.TypeJson, chat.PeerId, chat.BasicGroupId, (long)chat.MemberCount);
        }

        public ChatRow? GetChat(long id)
        {
            var rows = _db.ExecuteSelectionQuery("SELECT id, title, type_json, peer_id, basic_group_id, member_count FROM chats WHERE id = ?;", new object[] { id });
            return rows.Count > 0 ? ToChatRow(rows[0]) : null;
        }

        public List<ChatRow> ListChats()
        {
            var rows = _db.ExecuteSelectionQuery("SELECT id, title, type_json, peer_id, basic_group_id, member_count FROM chats ORDER BY id;");
            var chats = new List<ChatRow>();
            foreach (var row in rows)
            {
                chats.Add(ToChatRow(row));
            }
            return chats;
        }

        private static ChatRow ToChatRow(object[] row)
        {
            return new ChatRow
            {
                Id = (long)row[0]!,
                Title = (string?)row[1] ?? string.Empty,
                TypeJson = (string?)row[2] ?? string.Empty,
                PeerId = (long)row[3]!,
                BasicGroupId = (long)row[4]!,
                MemberCount = (int)(long)row[5]!
            };
        }

        // ------------------------------------------------------------------ messages

        public void InsertMessage(MessageRow message)
        {
            Exec("INSERT OR REPLACE INTO messages(id, chat_id, sender_id, is_outgoing, date, edit_date, reply_to_id, text, content_json) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?);",
                message.Id, message.ChatId, message.SenderId, message.IsOutgoing ? 1L : 0L, (long)message.Date,
                (long)message.EditDate, message.ReplyToId, message.Text, message.ContentJson);
        }

        public MessageRow? GetMessage(long id)
        {
            var rows = _db.ExecuteSelectionQuery("SELECT id, chat_id, sender_id, is_outgoing, date, edit_date, reply_to_id, text, content_json FROM messages WHERE id = ?;", new object[] { id });
            return rows.Count > 0 ? ToMessageRow(rows[0]) : null;
        }

        public int CountMessages(long chatId)
        {
            return _db.Count("messages", "chat_id", chatId);
        }

        public (long Id, string Json)? GetLastMessage(long chatId)
        {
            var rows = _db.ExecuteSelectionQuery("SELECT id, content_json FROM messages WHERE chat_id = ? ORDER BY id DESC LIMIT 1;", new object[] { chatId });
            if (rows.Count == 0)
            {
                return null;
            }
            return ((long)rows[0][0]!, (string?)rows[0][1] ?? string.Empty);
        }

        // Newest first, from the first message older than from_message_id, moved -offset
        // messages newer: TDLib leaves from_message_id itself out at offset 0, and the app
        // finds the start of a chat by a backward load from its oldest message coming
        // back empty. (Same paging contract as MockClient.GetHistory.)
        public (int Total, List<string> Messages) GetHistory(long chatId, long fromMessageId, int offset, int limit)
        {
            var total = CountMessages(chatId);
            var messages = new List<string>();
            if (limit <= 0)
            {
                return (total, messages);
            }

            long start = 0;
            if (fromMessageId != 0)
            {
                start = _db.ExecuteScalarQuery("SELECT COUNT(*) FROM messages WHERE chat_id = ? AND id >= ?;", new object[] { chatId, fromMessageId });
            }
            start = Math.Max(0, start + offset);

            var rows = _db.ExecuteSelectionQuery("SELECT content_json FROM messages WHERE chat_id = ? ORDER BY id DESC LIMIT ? OFFSET ?;",
                new object[] { chatId, (long)limit, start });
            foreach (var row in rows)
            {
                messages.Add((string?)row[0] ?? string.Empty);
            }
            return (total, messages);
        }

        public (int Total, List<string> Messages, long NextFromMessageId) Search(long chatId, string query, long fromMessageId, int offset, int limit)
        {
            var messages = new List<string>();
            if (query.Length == 0 || limit <= 0)
            {
                return (0, messages, 0);
            }

            var pattern = "%" + EscapeLike(query) + "%";
            var rows = _db.ExecuteSelectionQuery("SELECT id, content_json FROM messages WHERE chat_id = ? AND text LIKE ? ESCAPE '\\' ORDER BY id DESC;",
                new object[] { chatId, pattern });

            var start = 0;
            if (fromMessageId != 0)
            {
                while (start < rows.Count && (long)rows[start][0]! >= fromMessageId)
                {
                    start++;
                }
            }
            start = Math.Max(0, start + offset);
            var end = Math.Min(rows.Count, start + limit);
            for (int i = start; i < end; i++)
            {
                messages.Add((string?)rows[i][1] ?? string.Empty);
            }

            var next = end < rows.Count && end > start ? (long)rows[end - 1][0]! : 0L;
            return (rows.Count, messages, next);
        }

        public void UpdateMessageContent(long id, string text, int editDate, string contentJson)
        {
            _db.Update("messages", new[] { "text", "edit_date", "content_json" }, new object[] { text, editDate, contentJson }, "id", id);
        }

        public void DeleteMessages(IReadOnlyList<long> ids)
        {
            if (ids.Count > 0)
            {
                _db.Delete("messages", "id", ids.Cast<object>().ToArray());
            }
        }

        private void Exec(string sql, params object[] args)
        {
            _db.ExecuteSelectionQuery(sql, args.Length == 0 ? null : args);
        }

        private static MessageRow ToMessageRow(object[] row)
        {
            return new MessageRow
            {
                Id = (long)row[0]!,
                ChatId = (long)row[1]!,
                SenderId = (long)row[2]!,
                IsOutgoing = (long)row[3]! != 0,
                Date = (int)(long)row[4]!,
                EditDate = (int)(long)row[5]!,
                ReplyToId = (long)row[6]!,
                Text = (string?)row[7] ?? string.Empty,
                ContentJson = (string?)row[8] ?? string.Empty
            };
        }

        private static string EscapeLike(string value)
        {
            return value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        }

        // ------------------------------------------------------------------ seed

        public void SeedIfEmpty()
        {
            if (GetUserJson(MyId) != null)
            {
                return;
            }

            UpsertUser(MyId, BuildUserJson(MyId, "Local", "User", string.Empty).ToJsonString());
            UpsertUser(PeerId, BuildUserJson(PeerId, "Local", "Peer", "localpeer").ToJsonString());
            InsertChat(new ChatRow
            {
                Id = SeedChatId,
                Title = "Local Peer",
                TypeJson = "{\"@type\":\"chatTypePrivate\",\"user_id\":" + PeerId + "}",
                PeerId = PeerId,
                BasicGroupId = 0,
                MemberCount = 0
            });

            var now = Now();
            SeedMessage(1L << 20, PeerId, false, "Hi. This conversation only exists on this machine.", now - 240, 0);
            SeedMessage(2L << 20, MyId, true, "No Telegram servers involved - everything is local.", now - 180, 0);
            SeedMessage(3L << 20, PeerId, false, "Right-click any bubble to edit it.", now - 120, 0);
            SeedMessage(4L << 20, MyId, true, "And sending lands here instantly.", now - 60, 0);
            SeedMessage(5L << 20, PeerId, false, "Try typing something below.", now - 15, 0);

            SetMeta("next_message_id", (6L << 20).ToString(CultureInfo.InvariantCulture));
            SetMeta("next_basic_group_id", "7000001");
        }

        private void SeedMessage(long id, long senderId, bool outgoing, string text, int date, long replyToId)
        {
            InsertMessage(new MessageRow
            {
                Id = id,
                ChatId = SeedChatId,
                SenderId = senderId,
                IsOutgoing = outgoing,
                Date = date,
                EditDate = 0,
                ReplyToId = replyToId,
                Text = text,
                ContentJson = BuildMessageJson(id, SeedChatId, senderId, outgoing, text, date, replyToId).ToJsonString()
            });
        }

        // ------------------------------------------------------------------ import

        /// <summary>
        /// Imports a Telegram Desktop HTML/JSON export (<c>result.json</c>): chats with
        /// their <c>messages</c> arrays. Only <c>type == "message"</c> entries and plain
        /// text are imported; service entries and media degrade to text or are skipped.
        /// Returns the chat and user ids touched so the caller can broadcast updates.
        /// </summary>
        /// <summary>
        /// Imports a telegram-saver user archive (<c>user_archive/archive.db</c> plus the
        /// per-user media folders beside it) into the local store: archived profiles become
        /// users (photo + bio kept), archived groups become supergroup chats, and every
        /// archived message becomes a row - media messages point at their blob files on
        /// disk instead of degraded text when the blob is present.
        /// </summary>
        public (List<long> ChatIds, List<long> UserIds, int MessageCount) ImportSaverArchive(string archiveDbPath, string archiveRoot)
        {
            var src = new LocalDatabase();
            src.Initialize(archiveDbPath);

            var touchedUsers = new HashSet<long>();
            var chatIds = new List<long>();

            void EnsureSender(long senderId)
            {
                if (touchedUsers.Contains(senderId))
                {
                    return;
                }
                touchedUsers.Add(senderId);
                if (_db == null || GetUserJson(senderId) == null)
                {
                    UpsertUser(senderId, BuildUserJson(senderId, "用户" + (senderId % 100000).ToString(CultureInfo.InvariantCulture), string.Empty, string.Empty).ToJsonString());
                }
            }

            foreach (var row in src.ExecuteSelectionQuery("SELECT user_id, display_name, username, about, common_chats_count, profile_photo_id FROM users"))
            {
                var userId = SrcLong(row[0]);
                if (userId == 0)
                {
                    continue;
                }
                var displayName = SrcString(row[1]) ?? string.Empty;
                var username = SrcString(row[2]) ?? string.Empty;
                var about = SrcString(row[3]) ?? string.Empty;
                var commonChats = (int)SrcLong(row[4]);
                var userJson = BuildUserJson(userId, displayName, string.Empty, username);
                var photoPath = FindProfilePhoto(archiveRoot, userId, SrcLong(row[5]));
                if (photoPath != null)
                {
                    userJson["profile_photo"] = new JsonObject
                    {
                        ["@type"] = "photo",
                        ["id"] = "0",
                        ["has_stickers"] = false,
                        ["sizes"] = new JsonArray { ArchivePhotoSize(photoPath) }
                    };
                }
                UpsertUser(userId, userJson.ToJsonString());
                touchedUsers.Add(userId);
                SetMeta("fullinfo:" + userId.ToString(CultureInfo.InvariantCulture), new JsonObject
                {
                    ["bio"] = about,
                    ["common_chats_count"] = commonChats
                }.ToJsonString());
            }

            var groupInfo = new Dictionary<long, (string Title, int Participants)>();
            foreach (var row in src.ExecuteSelectionQuery("SELECT raw_id, title, participants_count FROM groups"))
            {
                var rawId = SrcLong(row[0]);
                if (rawId <= 0)
                {
                    continue;
                }
                var title = SrcString(row[1]) ?? string.Empty;
                var participants = (int)SrcLong(row[2]);
                if (!groupInfo.TryGetValue(rawId, out var current) || current.Title.Length == 0 || participants > current.Participants)
                {
                    groupInfo[rawId] = (title, participants);
                }
            }

            var blobByOccurrence = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in src.ExecuteSelectionQuery("SELECT o.cache_label, o.msg_id, o.user_id, o.blob_sha, b.ext FROM occurrences o LEFT JOIN blobs b ON b.sha256 = o.blob_sha"))
            {
                var label = SrcString(row[0]);
                var sha = SrcString(row[3]);
                if (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(sha))
                {
                    continue;
                }
                var ownerId = SrcLong(row[2]);
                var ext = SrcString(row[4]) ?? string.Empty;
                var path = Path.Combine(archiveRoot, ownerId.ToString(CultureInfo.InvariantCulture), "media", "blobs", sha + ext);
                blobByOccurrence[label + "|" + SrcLong(row[1]).ToString(CultureInfo.InvariantCulture)] = path;
            }

            var pending = new List<(long GlobalId, long ChatId, long SenderId, int Date, string Text, long ReplyToSrc, string ChatKey, long SrcMsgId, string CacheLabel, bool HasMedia, string MediaType, string Mime, string MediaName)>();
            var idMap = new Dictionary<string, long>(StringComparer.Ordinal);
            var sendersByChat = new Dictionary<long, HashSet<long>>();

            foreach (var row in src.ExecuteSelectionQuery("SELECT chat_key, msg_id, sender_id, date, text, has_media, reply_to, media_type, mime_type, media_name, cache_label FROM messages ORDER BY chat_key, date, msg_id"))
            {
                var chatKey = SrcString(row[0]);
                if (string.IsNullOrEmpty(chatKey) || chatKey.Length < 2 || chatKey[0] != 'g' || !long.TryParse(chatKey.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawId))
                {
                    continue;
                }
                var chatId = -(1000000000000L + rawId);
                var srcMsgId = SrcLong(row[1]);
                var senderId = SrcLong(row[2]);
                if (senderId != 0)
                {
                    EnsureSender(senderId);
                }
                if (!sendersByChat.TryGetValue(chatId, out var senders))
                {
                    senders = new HashSet<long>();
                    sendersByChat[chatId] = senders;
                }
                senders.Add(senderId);

                var globalId = AllocateMessageId();
                idMap[chatKey + "|" + srcMsgId.ToString(CultureInfo.InvariantCulture)] = globalId;
                pending.Add((globalId, chatId, senderId, ParseIsoDate(SrcString(row[3])), SrcString(row[4]) ?? string.Empty, SrcLong(row[6]), chatKey, srcMsgId, SrcString(row[10]) ?? string.Empty, SrcLong(row[5]) != 0, SrcString(row[7]) ?? string.Empty, SrcString(row[8]) ?? string.Empty, SrcString(row[9]) ?? string.Empty));
            }

            foreach (var pair in sendersByChat)
            {
                var rawId = -(pair.Key + 1000000000000L);
                groupInfo.TryGetValue(rawId, out var info);
                var participants = info.Participants > 0 ? info.Participants : pair.Value.Count;
                InsertChat(new ChatRow
                {
                    Id = pair.Key,
                    Title = info.Title != null && info.Title.Length > 0 ? info.Title : "Group " + rawId.ToString(CultureInfo.InvariantCulture),
                    TypeJson = "{\"@type\":\"chatTypeSupergroup\",\"supergroup_id\":" + rawId.ToString(CultureInfo.InvariantCulture) + "}",
                    PeerId = 0,
                    BasicGroupId = rawId,
                    MemberCount = participants
                });
                chatIds.Add(pair.Key);
            }

            foreach (var item in pending)
            {
                var replyToGlobal = 0L;
                if (item.ReplyToSrc != 0 && idMap.TryGetValue(item.ChatKey + "|" + item.ReplyToSrc.ToString(CultureInfo.InvariantCulture), out var mapped))
                {
                    replyToGlobal = mapped;
                }

                string? blobPath = null;
                if (item.HasMedia && blobByOccurrence.TryGetValue(item.CacheLabel + "|" + item.SrcMsgId.ToString(CultureInfo.InvariantCulture), out var candidate) && File.Exists(candidate))
                {
                    blobPath = candidate;
                }

                JsonObject content;
                if (blobPath != null && (item.MediaType == "MessageMediaPhoto" || (item.MediaType == "MessageMediaDocument" && item.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))))
                {
                    content = ArchivePhotoContent(blobPath, item.Text);
                }
                else if (blobPath != null && item.MediaType == "MessageMediaDocument")
                {
                    content = ArchiveDocumentContent(blobPath, item.Mime, item.MediaName, item.Text);
                }
                else
                {
                    content = TextContentJson(item.Text);
                }

                var message = BuildMessageJson(item.GlobalId, item.ChatId, item.SenderId, false, item.Text, item.Date, replyToGlobal);
                message["content"] = content;
                InsertMessage(new MessageRow
                {
                    Id = item.GlobalId,
                    ChatId = item.ChatId,
                    SenderId = item.SenderId,
                    IsOutgoing = false,
                    Date = item.Date,
                    EditDate = 0,
                    ReplyToId = replyToGlobal,
                    Text = item.Text,
                    ContentJson = message.ToJsonString()
                });
            }

            return (chatIds, new List<long>(touchedUsers), pending.Count);
        }

        private static long SrcLong(object? value)
        {
            return value == null ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        private static string? SrcString(object? value)
        {
            return value?.ToString();
        }

        private static int ParseIsoDate(string? value)
        {
            if (value != null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return (int)parsed.ToUnixTimeSeconds();
            }
            return 1700000000;
        }

        private static string? FindProfilePhoto(string archiveRoot, long userId, long photoId)
        {
            if (photoId == 0)
            {
                return null;
            }
            var dir = Path.Combine(archiveRoot, userId.ToString(CultureInfo.InvariantCulture), "profile_photos");
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp" })
            {
                var candidate = Path.Combine(dir, photoId.ToString(CultureInfo.InvariantCulture) + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            return null;
        }

        private static JsonObject ArchiveFileJson(string path)
        {
            long size = 0;
            try { size = new FileInfo(path).Length; } catch (Exception) { }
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

        private static JsonObject ArchivePhotoSize(string path)
        {
            return new JsonObject
            {
                ["@type"] = "photoSize",
                ["type"] = "y",
                ["photo"] = ArchiveFileJson(path),
                ["width"] = 0,
                ["height"] = 0,
                ["progressive_sizes"] = new JsonArray()
            };
        }

        private static JsonObject ArchiveCaption(string text)
        {
            return new JsonObject { ["@type"] = "formattedText", ["text"] = text, ["entities"] = new JsonArray() };
        }

        private static JsonObject ArchivePhotoContent(string path, string caption)
        {
            return new JsonObject
            {
                ["@type"] = "messagePhoto",
                ["photo"] = new JsonObject
                {
                    ["@type"] = "photo",
                    ["id"] = "0",
                    ["has_stickers"] = false,
                    ["sizes"] = new JsonArray { ArchivePhotoSize(path) }
                },
                ["caption"] = ArchiveCaption(caption),
                ["show_caption_above_media"] = false,
                ["has_spoiler"] = false
            };
        }

        private static JsonObject ArchiveDocumentContent(string path, string mime, string name, string caption)
        {
            return new JsonObject
            {
                ["@type"] = "messageDocument",
                ["document"] = new JsonObject
                {
                    ["@type"] = "document",
                    ["id"] = 0L,
                    ["file_name"] = name.Length > 0 ? name : Path.GetFileName(path),
                    ["mime_type"] = mime.Length > 0 ? mime : "application/octet-stream",
                    ["duration"] = 0,
                    ["date"] = Now(),
                    ["file"] = ArchiveFileJson(path)
                },
                ["caption"] = ArchiveCaption(caption)
            };
            }

        public (List<long> ChatIds, List<long> UserIds, int MessageCount) ImportTelegramExport(string json)
        {
            var chatIds = new List<long>();
            var userIds = new List<long>();
            var count = 0;

            if (JsonNode.Parse(json) is not JsonObject root
                || root["chats"] is not JsonObject chats
                || chats["list"] is not JsonArray list)
            {
                return (chatIds, userIds, 0);
            }

            foreach (var node in list)
            {
                if (node is not JsonObject chatObj)
                {
                    continue;
                }

                count += ImportChat(chatObj, chatIds, userIds);
            }

            return (chatIds, userIds, count);
        }

        private int ImportChat(JsonObject chatObj, List<long> chatIds, List<long> userIds)
        {
            var exportChatId = ReadLong(chatObj["id"]);
            var name = (string?)chatObj["name"] ?? (string?)chatObj["title"] ?? "Imported chat";
            var exportType = (string?)chatObj["type"] ?? string.Empty;
            var isGroup = exportType == "group" || exportChatId < 0;

            long chatId;
            string typeJson;
            long peerId = 0;
            long basicGroupId = 0;
            if (isGroup)
            {
                basicGroupId = exportChatId < 0 ? -exportChatId : AllocateBasicGroupId();
                chatId = -basicGroupId;
                typeJson = "{\"@type\":\"chatTypeBasicGroup\",\"basic_group_id\":" + basicGroupId.ToString(CultureInfo.InvariantCulture) + "}";
            }
            else
            {
                peerId = exportChatId > 0 ? exportChatId : PeerId;
                chatId = peerId;
                typeJson = "{\"@type\":\"chatTypePrivate\",\"user_id\":" + peerId.ToString(CultureInfo.InvariantCulture) + "}";
                if (peerId != MyId && GetUserJson(peerId) == null)
                {
                    UpsertUser(peerId, BuildUserJson(peerId, name, string.Empty, string.Empty).ToJsonString());
                    userIds.Add(peerId);
                }
            }

            InsertChat(new ChatRow
            {
                Id = chatId,
                Title = name,
                TypeJson = typeJson,
                PeerId = peerId,
                BasicGroupId = basicGroupId,
                MemberCount = isGroup ? 1 : 0
            });
            chatIds.Add(chatId);

            if (chatObj["messages"] is not JsonArray messages)
            {
                return 0;
            }

            // First pass allocates global ids so reply mapping works in the second pass.
            var pending = new List<(long ExportId, long SenderId, int Date, string Text, long ReplyExportId)>();
            var idMap = new Dictionary<long, long>();
            foreach (var entry in messages)
            {
                if (entry is not JsonObject messageObj || (string?)messageObj["type"] != "message")
                {
                    continue;
                }

                var exportId = ReadLong(messageObj["id"]);
                var senderId = ParseFromId((string?)messageObj["from_id"], peerId);
                if (senderId != MyId && GetUserJson(senderId) == null)
                {
                    var fromName = (string?)messageObj["from"] ?? "Imported user";
                    UpsertUser(senderId, BuildUserJson(senderId, fromName, string.Empty, string.Empty).ToJsonString());
                    userIds.Add(senderId);
                }

                var globalId = AllocateMessageId();
                idMap[exportId] = globalId;
                pending.Add((exportId, senderId, ParseExportDate((string?)messageObj["date"]), ExtractText(messageObj["text"]), ReadLong(messageObj["reply_to_message_id"])));
            }

            var inserted = 0;
            foreach (var item in pending)
            {
                var replyId = item.ReplyExportId != 0 && idMap.TryGetValue(item.ReplyExportId, out var mapped) ? mapped : 0L;
                var globalId = idMap[item.ExportId];
                InsertMessage(new MessageRow
                {
                    Id = globalId,
                    ChatId = chatId,
                    SenderId = item.SenderId,
                    IsOutgoing = item.SenderId == MyId,
                    Date = item.Date,
                    EditDate = 0,
                    ReplyToId = replyId,
                    Text = item.Text,
                    ContentJson = BuildMessageJson(globalId, chatId, item.SenderId, item.SenderId == MyId, item.Text, item.Date, replyId).ToJsonString()
                });
                inserted++;
            }

            return inserted;
        }

        private static long ParseFromId(string? fromId, long peerId)
        {
            if (fromId != null && fromId.StartsWith("user", StringComparison.Ordinal)
                && long.TryParse(fromId.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                return id;
            }
            return peerId;
        }

        private static int ParseExportDate(string? value)
        {
            if (value != null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, out var parsed))
            {
                return (int)parsed.ToUnixTimeSeconds();
            }
            return 1700000000;
        }

        private static string ExtractText(JsonNode? node)
        {
            if (node == null)
            {
                return string.Empty;
            }
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                return text;
            }
            if (node is JsonArray array)
            {
                var builder = new System.Text.StringBuilder();
                foreach (var part in array)
                {
                    if (part is JsonValue partValue && partValue.TryGetValue<string>(out var partText))
                    {
                        builder.Append(partText);
                    }
                    else if (part is JsonObject partObject && (string?)partObject["text"] is string objectText)
                    {
                        builder.Append(objectText);
                    }
                }
                return builder.ToString();
            }
            return string.Empty;
        }

        // ------------------------------------------------------------------ JSON builders

        // Verbatim completions from MockClient.Templates.
        private const string PermissionsJson = """{ "can_send_basic_messages": true, "can_send_audios": true, "can_send_documents": true, "can_send_photos": true, "can_send_videos": true, "can_send_video_notes": true, "can_send_polls": true, "can_send_other_messages": true, "can_add_link_previews": true, "can_react_to_messages": true, "can_edit_tag": false, "can_change_info": true, "can_invite_users": true, "can_pin_messages": true, "can_create_topics": true }""";
        private const string NotificationSettingsJson = """{ "@type": "chatNotificationSettings", "use_default_mute_for": true, "mute_for": 0, "use_default_sound": true, "sound_id": "0", "use_default_show_preview": true, "show_preview": true, "use_default_mute_stories": true, "mute_stories": false, "use_default_story_sound": true, "story_sound_id": "0", "use_default_show_story_poster": true, "show_story_poster": true, "use_default_disable_pinned_message_notifications": true, "disable_pinned_message_notifications": false, "use_default_disable_mention_notifications": true, "disable_mention_notifications": false }""";
        private const string AvailableReactionsJson = """{ "@type": "chatAvailableReactionsAll", "max_reaction_count": 11 }""";
        private const string VideoChatJson = """{ "@type": "videoChat", "group_call_id": 0, "has_participants": false }""";

        public static JsonObject MainPosition()
        {
            return new JsonObject
            {
                ["@type"] = "chatPosition",
                ["list"] = new JsonObject { ["@type"] = "chatListMain" },
                ["order"] = "1000",
                ["is_pinned"] = false
            };
        }

        public static JsonObject BuildChatJson(ChatRow row, long lastMessageId, string? lastMessageJson)
        {
            var chat = new JsonObject
            {
                ["@type"] = "chat",
                ["id"] = row.Id,
                ["title"] = row.Title,
                ["type"] = JsonNode.Parse(row.TypeJson),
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

            if (lastMessageJson != null)
            {
                chat["last_message"] = JsonNode.Parse(lastMessageJson);
                chat["last_read_inbox_message_id"] = lastMessageId;
                chat["last_read_outbox_message_id"] = lastMessageId;
            }

            return chat;
        }

        public static JsonObject BuildBasicGroupJson(long basicGroupId, int memberCount)
        {
            return new JsonObject
            {
                ["@type"] = "basicGroup",
                ["id"] = basicGroupId,
                ["member_count"] = memberCount,
                ["status"] = new JsonObject { ["@type"] = "chatMemberStatusMember", ["member_until_date"] = 0 },
                ["is_active"] = true,
                ["upgraded_to_supergroup_id"] = 0L
            };
        }

        public static JsonObject BuildSupergroupJson(long supergroupId, int memberCount)
        {
            return new JsonObject
            {
                ["@type"] = "supergroup",
                ["id"] = supergroupId,
                ["usernames"] = new JsonObject
                {
                    ["@type"] = "usernames",
                    ["active_usernames"] = new JsonArray(),
                    ["disabled_usernames"] = new JsonArray(),
                    ["editable_username"] = string.Empty,
                    ["collectible_usernames"] = new JsonArray()
                },
                ["date"] = Now(),
                ["status"] = new JsonObject { ["@type"] = "chatMemberStatusMember", ["member_until_date"] = 0 },
                ["member_count"] = memberCount,
                ["boost_level"] = 0,
                ["has_automatic_translation"] = false,
                ["has_linked_chat"] = false,
                ["has_location"] = false,
                ["sign_messages"] = false,
                ["show_message_sender"] = true,
                ["is_hidden_from_chat_lists"] = false,
                ["join_to_send_messages"] = false,
                ["join_by_request"] = false,
                ["is_forum"] = false,
                ["has_forum_topics"] = false,
                ["is_verified"] = false,
                ["is_restricted"] = false,
                ["is_scam"] = false,
                ["is_fake"] = false
            };
        }

        public static JsonObject BuildUserJson(long id, string firstName, string lastName, string username)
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

        public static JsonObject BuildMessageJson(long id, long chatId, long senderId, bool outgoing, string text, int date, long replyToMessageId)
        {
            var message = new JsonObject
            {
                ["@type"] = "message",
                ["id"] = id,
                ["sender_id"] = new JsonObject { ["@type"] = "messageSenderUser", ["user_id"] = senderId },
                ["chat_id"] = chatId,
                ["date"] = date,
                ["edit_date"] = 0,
                ["is_outgoing"] = outgoing,
                ["can_be_saved"] = true,
                ["unread_reactions"] = new JsonArray(),
                ["content"] = TextContentJson(text)
            };

            if (replyToMessageId != 0)
            {
                message["reply_to"] = new JsonObject
                {
                    ["@type"] = "messageReplyToMessage",
                    ["chat_id"] = chatId,
                    ["message_id"] = replyToMessageId
                };
            }

            return message;
        }

        public static JsonObject TextContentJson(string text)
        {
            return new JsonObject
            {
                ["@type"] = "messageText",
                ["text"] = new JsonObject
                {
                    ["@type"] = "formattedText",
                    ["text"] = text,
                    ["entities"] = new JsonArray()
                }
            };
        }

        public static int Now()
        {
            return (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        public static long ReadLong(JsonNode? node)
        {
            if (node == null)
            {
                return 0;
            }
            var text = node.ToJsonString().Trim('"');
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
        }
    }
}
