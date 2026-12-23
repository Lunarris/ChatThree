using System.Buffers;
using System.Collections;
using System.Data.Common;
using ChatThree.Code;
using ChatThree.Resources;
using ChatThree.Ui;
using ChatThree.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ImGuiNotification;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;
using Microsoft.Data.Sqlite;

using DalamudUtil = Dalamud.Utility.Util;
using Encoding = System.Text.Encoding;

namespace ChatThree;

public static class DbExtensions
{
    public static void Execute(this DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

public enum PayloadMessagePackType : byte
{
    Achievement,
    PartyFinder,
    Uri,
    Emote,
    Other = 255,
}

public class PayloadMessagePackFormatter : IMessagePackFormatter<Payload?>
{
    public void Serialize(ref MessagePackWriter writer, Payload? value, MessagePackSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNil();
            return;
        }

        writer.WriteArrayHeader(2);
        switch (value)
        {
            case AchievementPayload achievementPayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.Achievement);
                writer.WriteUInt32(achievementPayload.Id);
                break;
            case PartyFinderPayload partyFinderPayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.PartyFinder);
                writer.WriteUInt32(partyFinderPayload.Id);
                break;
            case UriPayload uriPayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.Uri);
                writer.WriteString(Encoding.UTF8.GetBytes(uriPayload.Uri.ToString()));
                break;
            default:
                writer.WriteUInt8((byte)PayloadMessagePackType.Other);
                writer.Write(value.Encode());
                break;
        }
    }

    public Payload? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        if (reader.TryReadNil())
            return null;

        if (reader.ReadArrayHeader() != 2)
            throw new InvalidOperationException("Invalid array count for Payload object");

        var type = (PayloadMessagePackType)reader.ReadByte();
        switch (type)
        {
            case PayloadMessagePackType.Achievement:
                return new AchievementPayload(reader.ReadUInt32());
            case PayloadMessagePackType.PartyFinder:
                return new PartyFinderPayload(reader.ReadUInt32());
            case PayloadMessagePackType.Uri:
                return new UriPayload(new Uri(reader.ReadString() ?? ""));
            case PayloadMessagePackType.Emote:
                // Emotes are no longer supported, older databases can still contain them
                reader.ReadString();
                return null;
            case PayloadMessagePackType.Other:
            default:
                var bytes = reader.ReadBytes() ?? new ReadOnlySequence<byte>();
                var binReader = new BinaryReader(new MemoryStream(bytes.ToArray()));
                return Payload.Decode(binReader);
        }
    }
}

public class SeStringMessagePackFormatter : IMessagePackFormatter<SeString?>
{
    public void Serialize(ref MessagePackWriter writer, SeString? value, MessagePackSerializerOptions options)
    {
        options.Resolver.GetFormatter<List<Payload>>()!.Serialize(ref writer, value?.Payloads ?? [], options);
    }

    public SeString Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        return new SeString(options.Resolver.GetFormatter<List<Payload>>()!.Deserialize(ref reader, options));
    }
}

public class MessageStore : IDisposable
{
    private const int MessageQueryLimit = 10_000;

    private Plugin Plugin;
    private string DbPath { get; }

    private SqliteConnection Connection { get; set; }

    // Only used by the pending message thread, so batched inserts can run in a
    // transaction without catching the UI's queries on the main connection.
    private SqliteConnection? WriteConnection { get; set; }

    public static readonly MessagePackSerializerOptions MsgPackOptions = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create([new PayloadMessagePackFormatter(), new SeStringMessagePackFormatter()], [StandardResolver.Instance]));

    public MessageStore(Plugin plugin, string dbPath)
    {
        Plugin = plugin;
        DbPath = dbPath;
        Connection = Connect();
        Migrate();
        WriteConnection = Connect();
    }

    public void Dispose()
    {
        WriteConnection?.Close();
        WriteConnection?.Dispose();
        Connection.Close();
        Connection.Dispose();
        // Closing the connection doesn't immediately release the file.
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private SqliteConnection Connect()
    {
        var uriBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            DefaultTimeout = 5,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWriteCreate,
        };

        var conn = new SqliteConnection(uriBuilder.ToString());
        conn.Open();
        conn.Execute(@"PRAGMA journal_mode=WAL;");
        conn.Execute(@"PRAGMA synchronous=NORMAL;");
        if (DalamudUtil.IsWine())
            conn.Execute(@"PRAGMA cache_size = 32768;");
        return conn;
    }

    private void Migrate()
    {
        // Get current user_version.
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var userVersion = Convert.ToInt32(cmd.ExecuteScalar());

        var migrationsToDo = new List<Action>();
        switch (userVersion)
        {
            case <= 0:
                migrationsToDo.Add(Migrate0);

                // Migration support was only added in version 1. Migrate 0 is
                // idempotent.
                migrationsToDo.Add(Migrate1);
                migrationsToDo.Add(Migrate2);
                migrationsToDo.Add(Migrate3);
                migrationsToDo.Add(Migrate4);
                break;
            case 1:
                migrationsToDo.Add(Migrate2);
                migrationsToDo.Add(Migrate3);
                migrationsToDo.Add(Migrate4);
                break;
            case 2:
                migrationsToDo.Add(Migrate3);
                migrationsToDo.Add(Migrate4);
                break;
            case 3: 
                migrationsToDo.Add(Migrate4);
                break;
        }

        foreach (var migration in migrationsToDo)
            migration();
    }

    private void Migrate0()
    {
        Plugin.Log.Information("Running migration 0: Creating tables");
        Connection.Execute(@"
            CREATE TABLE IF NOT EXISTS messages (
                Id BLOB PRIMARY KEY NOT NULL,  -- Guid
                Receiver INTEGER NOT NULL,     -- uint64 (first bits are always 0)
                ContentId INTEGER NOT NULL,    -- uint64 (first bits are always 0)
                Date INTEGER NOT NULL,         -- unix timestamp with millisecond precision
                Code INTEGER NOT NULL,         -- ChatCode encoding
                Sender BLOB NOT NULL,          -- Chunk[] msgpack
                Content BLOB NOT NULL,         -- Chunk[] msgpack
                SenderSource BLOB NOT NULL,    -- SeString
                ContentSource BLOB NOT NULL,   -- SeString
                SortCode INTEGER NOT NULL,     -- SortCode encoding
                ExtraChatChannel BLOB NOT NULL -- Guid
            );

            CREATE INDEX IF NOT EXISTS idx_messages_receiver ON messages (Receiver);
            CREATE INDEX IF NOT EXISTS idx_messages_date ON messages (Date);
        ");

        SetMigrationVersion(0);
    }

    private void Migrate1()
    {
        Plugin.Log.Information("Running migration 1: Adding Deleted column");
        Connection.Execute(@"
            -- Migration 1: Add Deleted column
            ALTER TABLE messages ADD COLUMN Deleted BOOLEAN NOT NULL DEFAULT false;
        ");

        SetMigrationVersion(1);
    }

    private void Migrate2()
    {
        Plugin.Log.Information("Running migration 2: Adding Channel generated column");
        Connection.Execute(@"
            -- Migration 2: Add Channel generated column
            ALTER TABLE messages ADD COLUMN Channel INTEGER GENERATED ALWAYS AS (Code & 0x7f) VIRTUAL;
            CREATE INDEX IF NOT EXISTS idx_messages_channel ON messages (Channel);
        ");

        SetMigrationVersion(2);
    }

    private void Migrate3()
    {
        Plugin.Log.Information("Running migration 3: Fix log kinds to fit the new format");

        // Only set this the first
        if (Plugin.Config.MigrationStatus == MigrationStatus.NotStarted)
        {
            Plugin.Config.MigrationStatus = MigrationStatus.Started;
            Plugin.SaveConfig();
        }

        try
        {
            // Only backup if this is the first time
            if (Plugin.Config.MigrationStatus == MigrationStatus.Started)
            {
                File.Copy(DbPath, $"{DbPath}-migration-bak");

                Plugin.Config.MigrationStatus = MigrationStatus.Copied;
                Plugin.SaveConfig();
            }

            Connection.Execute(@"
                -- Migration 3: Fix log kinds to fit the new format
                -- Add new ChatType, SourceKind, TargetKind (byte), SortCodeV2
                -- Migrate OldChatColumn
                    -- ChatType = OldChatColumn & 0x7f
                    -- SourceKind = log2(1 << ((OldChatColumn >> 11) & 0xF))
                    -- TargetKind = trunc(log2(1 << ((OldChatColumn >> 7) & 0xF)))
                    -- Virtual SortCodeV2 = ChatType << 16 | SourceKind << 8 | TargetKind
                -- Delete OldChatColumn, Virtual Channel

                ALTER TABLE messages ADD COLUMN ChatType INTEGER;
                CREATE INDEX IF NOT EXISTS idx_messages_chat_type ON messages (ChatType);
                ALTER TABLE messages ADD COLUMN SourceKind INTEGER;
                ALTER TABLE messages ADD COLUMN TargetKind INTEGER;

                UPDATE messages SET
                                    ChatType = Code & 0x7f,
                                    SourceKind = trunc(log2(1 << ((Code >> 11) & 0xF))),
                                    TargetKind = trunc(log2(1 << ((Code >> 7) & 0xF)))
                WHERE true;

                DROP INDEX idx_messages_channel;
                ALTER TABLE messages DROP COLUMN Channel;
                ALTER TABLE messages DROP COLUMN Code;
                ALTER TABLE messages DROP COLUMN SortCode;
            ");

            SetMigrationVersion(3);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to migrate database");
            Plugin.Notification.AddNotification(
                new Notification
                {
                    Title = Language.Database_Migration_Error_Title,
                    Content = Language.Database_Migration_Error_Desc,
                    Type = NotificationType.Error,
                    Minimized = false,
                    UserDismissable = true,
                    InitialDuration = TimeSpan.FromSeconds(100000),
                });

            Connection.Close();
            Connection.Dispose();

            File.Delete(DbPath);

            Plugin.Config.MigrationStatus = MigrationStatus.Failed;
            Plugin.SaveConfig();

            throw;
        }

        // Only delete backup if migration has successfully ran the first time
        if (Plugin.Config.MigrationStatus == MigrationStatus.Copied)
        {
            File.Delete($"{DbPath}-migration-bak");

            Plugin.Config.MigrationStatus = MigrationStatus.Finished;
            Plugin.SaveConfig();
        }
    }

    private void Migrate4()
    {
        Plugin.Log.Information("Running migration 4: Adding InCutscene column");
        Connection.Execute("ALTER TABLE messages ADD COLUMN InCutscene BOOLEAN NOT NULL DEFAULT false;");
        SetMigrationVersion(4);
    }

    private void SetMigrationVersion(int version)
    {
        Plugin.Log.Information($"Setting version {version}");
        using var cmd = Connection.CreateCommand();
        // Parameters aren't supported for PRAGMA queries, and you can't set the
        // version with a pragma_ function.
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();
    }

    public void ClearMessages()
    {
        Connection.Execute("DELETE FROM messages;");
        PerformMaintenance();
    }

    public void PerformMaintenance()
    {
        Connection.Execute(@"
            VACUUM;
            REINDEX messages;
            ANALYZE;
        ");
    }

    private string LogPath => DbPath + "-wal";
    public long DatabaseSize() => !File.Exists(DbPath) ? 0 : new FileInfo(DbPath).Length;
    public long DatabaseLogSize() => !File.Exists(LogPath) ? 0 : new FileInfo(LogPath).Length;

    public int MessageCount()
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public void UpsertMessage(Message message) => Upsert(Connection, null, message);

    // Writes the messages in one transaction on the write connection. Each
    // insert touches the table and every index, so committing a batch at once
    // writes those shared pages to the WAL once instead of once per message.
    // Only call this from the pending message thread.
    public void UpsertMessages(IReadOnlyList<Message> messages)
    {
        var conn = WriteConnection ?? Connection;
        if (messages.Count == 1)
        {
            Upsert(conn, null, messages[0]);
            return;
        }

        using var transaction = conn.BeginTransaction();
        foreach (var message in messages)
            Upsert(conn, transaction, message);

        transaction.Commit();
    }

    private static void Upsert(SqliteConnection conn, SqliteTransaction? transaction, Message message)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
            INSERT INTO messages (
                Id,
                Receiver,
                ContentId,
                Date,
                ChatType,
                SourceKind,
                TargetKind,
                Sender,
                Content,
                SenderSource,
                ContentSource,
                ExtraChatChannel,
                Deleted,
                InCutscene
            ) VALUES (
                $Id,
                $Receiver,
                $ContentId,
                $Date,
                $ChatType,
                $SourceKind,
                $TargetKind,
                $Sender,
                $Content,
                $SenderSource,
                $ContentSource,
                $ExtraChatChannel,
                false,
                $InCutscene
            )
            ON CONFLICT (id) DO UPDATE SET
                Receiver = excluded.Receiver,
                ContentId = excluded.ContentId,
                Date = excluded.Date,
                ChatType = excluded.ChatType,
                SourceKind = excluded.SourceKind,
                TargetKind = excluded.TargetKind,
                Sender = excluded.Sender,
                Content = excluded.Content,
                SenderSource = excluded.SenderSource,
                ContentSource = excluded.ContentSource,
                ExtraChatChannel = excluded.ExtraChatChannel,
                Deleted = false,
                InCutscene = excluded.InCutscene;
        ";

        cmd.Parameters.AddWithValue("$Id", message.Id);
        cmd.Parameters.AddWithValue("$Receiver", message.Receiver);
        cmd.Parameters.AddWithValue("$ContentId", message.ContentId);
        cmd.Parameters.AddWithValue("$Date", message.Date.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$ChatType", message.Code.Type);
        cmd.Parameters.AddWithValue("$SourceKind", message.Code.Source);
        cmd.Parameters.AddWithValue("$TargetKind", message.Code.Target);
        cmd.Parameters.AddWithValue("$Sender", MessagePackSerializer.Serialize(message.Sender, MsgPackOptions));
        cmd.Parameters.AddWithValue("$Content", MessagePackSerializer.Serialize(message.Content, MsgPackOptions));
        cmd.Parameters.AddWithValue("$SenderSource", MessagePackSerializer.Serialize(message.SenderSource, MsgPackOptions));
        cmd.Parameters.AddWithValue("$ContentSource", MessagePackSerializer.Serialize(message.ContentSource, MsgPackOptions));
        cmd.Parameters.AddWithValue("$ExtraChatChannel", message.ExtraChatChannel);
        cmd.Parameters.AddWithValue("$InCutscene", message.InCutscene);

        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Get the most recent messages.
    /// </summary>
    /// <param name="receiver">The receiver content ID to filter by. If null, no filtering is performed.</param>
    /// <param name="since">Only show messages since this date. If null, no filtering is performed.</param>
    /// <param name="count">The amount to return. Defaults to 10,000.</param>
    /// <param name="chatTypes">Only return these chat types. If null, no filtering is performed.</param>
    public MessageEnumerator GetMostRecentMessages(ulong? receiver = null, DateTimeOffset? since = null, int count = MessageQueryLimit, IEnumerable<ChatType>? chatTypes = null, bool cutsceneOnly = false)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");
        if (since != null)
            whereClauses.Add("Date >= $Since");
        if (chatTypes != null)
            whereClauses.Add($"ChatType IN ({string.Join(", ", chatTypes.Select(type => (ushort) type))})");
        if (cutsceneOnly)                              // new
            whereClauses.Add("InCutscene = true");     // new

        var whereClause = "WHERE " + string.Join(" AND ", whereClauses);

        var cmd = Connection.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT *
            FROM (
                SELECT
                    Id,
                    Receiver,
                    ContentId,
                    Date,
                    ChatType,
                    SourceKind,
                    TargetKind,
                    Sender,
                    Content,
                    SenderSource,
                    ContentSource,
                    ExtraChatChannel,
                    InCutscene
                FROM messages
                " + whereClause + @"
                ORDER BY Date DESC
                LIMIT $Count
            )
            ORDER BY Date ASC;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);
        if (since != null)
            cmd.Parameters.AddWithValue("$Since", since.Value.ToUnixTimeMilliseconds());

        cmd.Parameters.AddWithValue("$Count", count);

        return new MessageEnumerator(cmd.ExecuteReader());
    }

    /// <summary>
    /// Get the date and sender of the most recent tells, newest first, without
    /// decoding the rest of each message.
    /// </summary>
    public List<(DateTimeOffset Date, SeString SenderSource)> GetTellSenders(ulong receiver, int count = MessageQueryLimit)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT Date, SenderSource
            FROM messages
            WHERE deleted = false
              AND Receiver = $Receiver
              AND ChatType IN ({(ushort) ChatType.TellOutgoing}, {(ushort) ChatType.TellIncoming})
            ORDER BY Date DESC
            LIMIT $Count;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        cmd.Parameters.AddWithValue("$Receiver", receiver);
        cmd.Parameters.AddWithValue("$Count", count);

        var senders = new List<(DateTimeOffset, SeString)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var date = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0));
                var sender = MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(1), MsgPackOptions);
                senders.Add((date, sender));
            }
            catch (Exception)
            {
                // Unreadable rows are reported and cleaned up by the normal
                // message load, so they are only skipped here.
            }
        }

        return senders;
    }

    /// <summary>
    /// Get the date, type and plain sender and content text of every message
    /// in a date range, without decoding the rest of each message. Used to
    /// match the game's log against what is already stored.
    /// </summary>
    public List<(DateTimeOffset Date, ChatType Type, string Sender, string Content)> GetMessageTexts(ulong receiver, DateTimeOffset after, DateTimeOffset before)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            SELECT Date, ChatType, SenderSource, ContentSource
            FROM messages
            WHERE deleted = false
              AND Receiver = $Receiver
              AND Date BETWEEN $After AND $Before;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        cmd.Parameters.AddWithValue("$Receiver", receiver);
        cmd.Parameters.AddWithValue("$After", after.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", before.ToUnixTimeMilliseconds());

        var texts = new List<(DateTimeOffset, ChatType, string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var date = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0));
                var type = (ChatType) reader.GetInt32(1);
                var sender = MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(2), MsgPackOptions);
                var content = MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(3), MsgPackOptions);
                texts.Add((date, type, sender.TextValue, content.TextValue));
            }
            catch (Exception)
            {
                // Unreadable rows are reported and cleaned up by the normal
                // message load, so they are only skipped here.
            }
        }

        return texts;
    }

    /// <summary>
    /// Marks a message as deleted so it won't get returned in queries.
    /// </summary>
    public void DeleteMessage(Guid id)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "UPDATE messages SET Deleted = true WHERE Id = $Id;";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.ExecuteNonQuery();
    }

    public long CountDateRange(DateTime after, DateTime before, IEnumerable<byte> channels, ulong? receiver = null, bool cutsceneOnly = false)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");

        whereClauses.Add("Date BETWEEN $After AND $Before");
        whereClauses.Add($"ChatType IN ({string.Join(", ", channels)})");
        if (cutsceneOnly)
            whereClauses.Add("InCutscene = true");
            
        var whereClause = "WHERE " + string.Join(" AND ", whereClauses);

        using var cmd = Connection.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT COUNT(*)
            FROM messages
            " + whereClause;

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);

        cmd.Parameters.AddWithValue("$After", ((DateTimeOffset) after).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", ((DateTimeOffset) before).ToUnixTimeMilliseconds());
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        return (long) cmd.ExecuteScalar()!;
    }

    public MessageEnumerator GetDateRange(DateTime after, DateTime before, IEnumerable<byte> channels, ulong? receiver = null, bool cutsceneOnly = false)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");

        whereClauses.Add("Date BETWEEN $After AND $Before");
        whereClauses.Add($"ChatType IN ({string.Join(", ", channels)})");
        if (cutsceneOnly)
            whereClauses.Add("InCutscene = true");

        var whereClause = $"WHERE {string.Join(" AND ", whereClauses)}";

        var cmd = Connection.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT
                Id,
                Receiver,
                ContentId,
                Date,
                ChatType,
                SourceKind,
                TargetKind,
                Sender,
                Content,
                SenderSource,
                ContentSource,
                ExtraChatChannel,
                InCutscene
            FROM messages
            " + whereClause + @"
            ORDER BY Date;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);

        cmd.Parameters.AddWithValue("$After", ((DateTimeOffset) after).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", ((DateTimeOffset) before).ToUnixTimeMilliseconds());

        return new MessageEnumerator(cmd.ExecuteReader());
    }

    public MessageEnumerator GetPagedDateRange(DateTime after, DateTime before, IEnumerable<byte> channels, ulong? receiver = null, int page = 0, bool cutsceneOnly = false)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");

        whereClauses.Add("Date BETWEEN $After AND $Before");
        whereClauses.Add($"ChatType IN ({string.Join(", ", channels)})");
        if (cutsceneOnly)
            whereClauses.Add("InCutscene = true");

        var whereClause = $"WHERE {string.Join(" AND ", whereClauses)}";

        var cmd = Connection.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT
                Id,
                Receiver,
                ContentId,
                Date,
                ChatType,
                SourceKind,
                TargetKind,
                Sender,
                Content,
                SenderSource,
                ContentSource,
                ExtraChatChannel,
                InCutscene
            FROM messages
            " + whereClause + @"
            ORDER BY Date
            LIMIT $Offset, $OffsetCount;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);

        cmd.Parameters.AddWithValue("$After", ((DateTimeOffset) after).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", ((DateTimeOffset) before).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Offset", DbViewer.RowPerPage * page);
        cmd.Parameters.AddWithValue("$OffsetCount", DbViewer.RowPerPage);

        return new MessageEnumerator(cmd.ExecuteReader());
    }
}

public class MessageEnumerator(DbDataReader reader) : IEnumerable<Message>, IDisposable, IAsyncDisposable
{
    private const int MaxErrorLogs = 10;

    // FailedIds and FailedCount are separate, because messages might fail to
    // even parse the ID field.
    private readonly List<Guid> FailedIds = [];
    private int FailedCount;
    public bool DidError => FailedCount > 0;

    public IEnumerator<Message> GetEnumerator()
    {
        while (reader.Read())
        {
            var id = Guid.Empty;
            Message msg;
            try
            {
                id = reader.GetGuid(0);
                msg = new Message(
                    id,
                    (ulong)reader.GetInt64(1),
                    (ulong)reader.GetInt64(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                    new ChatCode((byte)reader.GetInt32(4), (byte)reader.GetInt32(5), (byte)reader.GetInt32(6)),
                    MessagePackSerializer.Deserialize<List<Chunk>>(reader.GetFieldValue<byte[]>(7), MessageStore.MsgPackOptions),
                    MessagePackSerializer.Deserialize<List<Chunk>>(reader.GetFieldValue<byte[]>(8), MessageStore.MsgPackOptions),
                    MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(9), MessageStore.MsgPackOptions),
                    MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(10), MessageStore.MsgPackOptions),
                    reader.GetGuid(11)
                )                
                {
                    InCutscene = reader.GetBoolean(12),
                };
            }
            catch (Exception e)
            {
                if (FailedCount < MaxErrorLogs)
                    Plugin.Log.Error($"Exception while reading message '{id}' from database: {e}");
                FailedCount++;
                if (FailedCount == MaxErrorLogs)
                    Plugin.Log.Error("Further parsing errors will not be logged");
                if (id != Guid.Empty)
                    FailedIds.Add(id);

                continue;
            }

            yield return msg;
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public IReadOnlyList<Guid> FailedMessageIds()
    {
        return FailedIds;
    }

    public void Dispose()
    {
        reader.Dispose();
    }
    public async ValueTask DisposeAsync()
    {
        await reader.DisposeAsync();
    }
}
