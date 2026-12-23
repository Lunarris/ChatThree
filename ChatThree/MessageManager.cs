using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ChatThree.Code;
using ChatThree.Resources;
using ChatThree.Util;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Hooking;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Text.Expressions;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace ChatThree;

public class MessageManager : IAsyncDisposable
{
    public const int MessageDisplayLimit = 10_000;

    private Plugin Plugin { get; }
    public MessageStore Store { get; }

    private Dictionary<ChatType, NameFormatting> Formats { get; } = [];
    private ulong LastContentId { get; set; }

    // Messages go into the PendingSync queue first, which will be consumed one
    // at a time in the main thread. This is to delay the async processing until
    // after we've received the content ID from the ContentIdResolver hook.
    //
    // After that, the message is enqueued in the PendingAsync queue, which will
    // be consumed in a separate thread and perform more processing (emotes,
    // URLs) as well as inserting the message into the database.
    private Queue<PendingMessage> PendingSync { get; } = [];
    private BlockingCollection<PendingMessage> PendingAsync { get; } = new(new ConcurrentQueue<PendingMessage>());
    private readonly Thread PendingMessageThread;
    private readonly CancellationTokenSource PendingThreadCancellationToken = new();

    private Hook<RaptureLogModule.Delegates.AddMsgSourceEntry>? ContentIdResolverHook { get; init; }
    private volatile bool Disposed;

    // How many lines of the game's log are looked through for missed messages
    private const int RecoverScanLimit = 2_000;

    // How far apart a log line and a stored message can be and still count as
    // the same message. Stored dates come from our clock when the message was
    // processed, log lines from the game in whole seconds.
    private static readonly TimeSpan RecoverMatchWindow = TimeSpan.FromSeconds(30);

    // Unix seconds of when the chat event was subscribed, everything after it
    // has been caught by the event.
    private long SubscribedAt = long.MaxValue;

    // PendingMessage class
    public bool InCutscene;


    public ulong CurrentContentId
    {
        get
        {
            var contentId = Plugin.PlayerState.ContentId;
            return contentId == 0 ? LastContentId : contentId;
        }
    }

    public unsafe MessageManager(Plugin plugin)
    {
        Plugin = plugin;

        try
        {
            Store = new MessageStore(plugin, DatabasePath());
        }
        catch(Exception ex)
        {
            // migration failed, so we create a new database
            if (Plugin.Config.MigrationStatus == MigrationStatus.Failed)
            {
                Plugin.Log.Warning("Migration failed, attempting fresh database");
                Store = new MessageStore(plugin, DatabasePath());

                Plugin.Config.MigrationStatus = MigrationStatus.Finished;
                Plugin.SaveConfig();
            }
            else
            {
                // Something else went wrong, rethrow
                Plugin.Log.Error(ex, "Failed to open database");
                throw;
            }
        }

        PendingMessageThread = new Thread(() => ProcessPendingMessages(PendingThreadCancellationToken.Token));
        PendingMessageThread.Start();

        ContentIdResolverHook = Plugin.GameInteropProvider.HookFromAddress<RaptureLogModule.Delegates.AddMsgSourceEntry>(RaptureLogModule.MemberFunctionPointers.AddMsgSourceEntry, ContentIdResolver);
        ContentIdResolverHook.Enable();

        // Reading the game's log and subscribing in the same tick means every
        // message is caught exactly once, either by the backfill or the event.
        Plugin.Framework.RunOnFrameworkThread(() =>
        {
            if (Disposed)
                return;

            if (Plugin.Interface.Reason is not PluginLoadReason.Boot)
                _ = RecoverLinesAsync(ReadGameLog(long.MaxValue, true));

            Plugin.ChatGui.ChatMessageUnhandled += ChatMessage;
            SubscribedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        });
        Plugin.Framework.Update += OnFrameworkUpdate;
        Plugin.ClientState.Logout += Logout;
    }

    public async ValueTask DisposeAsync()
    {
        Disposed = true;
        ContentIdResolverHook?.Dispose();
        Plugin.ClientState.Logout -= Logout;
        Plugin.Framework.Update -= OnFrameworkUpdate;
        Plugin.ChatGui.ChatMessageUnhandled -= ChatMessage;

        await PendingThreadCancellationToken.CancelAsync();
        var timeout = 10_000; // 10s
        while (timeout > 0)
        {
            if (!PendingMessageThread.IsAlive)
                break;

            timeout -= 100;
            await Task.Delay(100);
            Plugin.Log.Debug("Sleeping because PendingMessageThread thread still alive");
        }

        Store.Dispose();
    }

    public static string DatabasePath()
    {
        return Path.Join(Plugin.Interface.ConfigDirectory.FullName, "chat-sqlite.db");
    }

    private void Logout(int _, int __)
    {
        LastContentId = 0;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var contentId = Plugin.PlayerState.ContentId;
        if (contentId != 0)
            LastContentId = contentId;

        // Drain the PendingSync queue into the PendingAsync queue.
        while (PendingSync.TryDequeue(out var pending))
            PendingAsync.Add(pending);
    }

    private void ProcessPendingMessages(CancellationToken token)
    {
        try
        {
            // Whatever is already queued is handled as one batch: the messages
            // are built, written to the database in one transaction, then
            // delivered to the tabs in order. Nothing waits for more messages
            // to arrive, so a batch is usually one message and only bursts
            // (logging in, recovery, busy moments) get grouped.
            foreach (var first in PendingAsync.GetConsumingEnumerable(token))
            {
                BuildInto(first);
                while (Batch.Count < MaxStoreBatch && PendingAsync.TryTake(out var next))
                    BuildInto(next);

                StoreBatch();

                foreach (var (pending, message) in Batch)
                {
                    try
                    {
                        Deliver(pending, message);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.Error(ex, "Error processing pending message");
                    }
                }

                Batch.Clear();
            }
        }
        catch (OperationCanceledException)
        {
            // Plugin is unloading.
        }
    }

    public void ClearAllTabs()
    {
        foreach (var tab in Plugin.Config.Tabs)
            tab.Clear();
    }

    public void FilterAllTabs()
    {
        DateTimeOffset? since = null;
        if (!Plugin.Config.FilterIncludePreviousSessions)
            since = Plugin.GameStarted;

        using var messages = Store.GetMostRecentMessages(CurrentContentId, since);

        // We store the pending messages to be added to the chat log in a
        // temporary list, and apply them all at once after filtering.
        var pendingTabs = Plugin.Config.Tabs.Select(tab => (tab, new List<Message>())).ToList();
        foreach (var message in messages)
            foreach (var (_, pendingMessages) in pendingTabs.Where(ptab => ptab.Item1.Matches(message)))
                pendingMessages.Add(message);

        // Apply the messages to the chat log in one go.
        foreach (var (tab, pendingMessages) in pendingTabs)
            tab.Messages.AddSortPrune(pendingMessages, MessageDisplayLimit);

        if (!messages.DidError) return;

        WrapperUtil.AddNotification(Language.LoadMessages_Error, NotificationType.Error);

        // Mark the failed messages as deleted so we don't try to load them
        // again.
        var failedIds = messages.FailedMessageIds();
        Plugin.Log.Info($"Marking {failedIds.Count} messages as deleted due to parse failures");
        foreach (var msgId in messages.FailedMessageIds())
        {
            Plugin.Log.Debug($"Marking message '{msgId}' as deleted due to parse failure");
            Store.DeleteMessage(msgId);
        }
    }

    public void FilterAllTabsAsync()
    {
        Task.Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                FilterAllTabs();
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Error in FilterAllTabs");
            }

            Plugin.Log.Debug($"FilterAllTabs took {stopwatch.ElapsedMilliseconds}ms");
        });
    }

    public (SeString? Sender, SeString? Message) LastMessage = (null, null);
    private void ChatMessage(IChatMessage message)
    {
        LastMessage = (message.Sender, message.Message);
        // Catch for tells being sent to an alert set user
        if (message.LogKind != XivChatType.TellOutgoing)
            PlayPlayerAlert(message.Sender);

        var pendingMessage = new PendingMessage
        {
            ContentId = 0,
            AccountId = 0,
            LogKind = message.LogKind,
            SourceKind = message.SourceKind,
            TargetKind = message.TargetKind,
            Sender = message.Sender,
            Content = message.Message,
            InCutscene = (ChatType)message.LogKind == ChatType.NpcDialogue && Plugin.CutsceneActive,
        };

        // Update colour codes.
        GlobalParametersCache.Refresh();

        // We delay messages to be handed off to the async processing thread
        // in the next tick, otherwise we can't get the content ID from the hook
        // below.
        PendingSync.Enqueue(pendingMessage);
    }

    /// <summary>
    /// Looks through the game's log for messages from before this load that
    /// never made it into the database, e.g. ones that came in while the plugin
    /// was reloading, and saves them. Only types that get stored are looked at,
    /// anything else was either caught by the event or can't be told apart
    /// from what is already in the tabs.
    /// </summary>
    /// <returns>How many messages were recovered.</returns>
    public async Task<int> RecoverMissedMessagesAsync()
    {
        var lines = await Plugin.Framework.RunOnFrameworkThread(() => ReadGameLog(SubscribedAt, false));
        return await RecoverLinesAsync(lines);
    }

    private record GameLogLines(ulong Receiver, List<PendingMessage> Lines);

    // Must run on the framework thread. Lines come back oldest first.
    private unsafe GameLogLines ReadGameLog(long upTo, bool includeUnstored)
    {
        var receiver = CurrentContentId;
        var lines = new List<PendingMessage>();
        if (receiver == 0)
            return new GameLogLines(receiver, lines);

        try
        {
            var gameStarted = new DateTimeOffset(Plugin.GameStarted).ToUnixTimeSeconds();
            var log = RaptureLogModule.Instance();
            var newest = (int) log->GetLogMessageCount() - 1;
            for (var i = newest; i >= 0 && newest - i < RecoverScanLimit; i--)
            {
                if (!log->GetLogMessageDetail(i, out var sender, out var content, out var logKind, out var sourceKind, out var targetKind, out var timestamp))
                    break;

                if (timestamp < gameStarted)
                    break;

                if (timestamp > upTo)
                    continue;

                var pending = new PendingMessage
                {
                    ContentId = 0,
                    AccountId = 0,
                    LogKind = (XivChatType) logKind,
                    SourceKind = (XivChatRelationKind) sourceKind,
                    TargetKind = (XivChatRelationKind) targetKind,
                    Sender = SeString.Parse(sender),
                    Content = SeString.Parse(content),
                    Date = DateTimeOffset.FromUnixTimeSeconds(timestamp),
                };

                if (includeUnstored || ShouldStore(new ChatCode(pending.LogKind, pending.SourceKind, pending.TargetKind)))
                    lines.Add(pending);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error reading the game's log");
        }

        lines.Reverse();
        return new GameLogLines(receiver, lines);
    }

    // Recovered messages have no content ID, the game doesn't keep one per
    // line. Each stored message can only match one line, so repeated lines
    // with the same text are counted properly.
    private Task<int> RecoverLinesAsync(GameLogLines log)
    {
        return Task.Run(() =>
        {
            try
            {
                if (log.Lines.Count == 0)
                    return 0;

                var stored = new Dictionary<(ChatType, string, string), List<DateTimeOffset>>();
                var after = log.Lines[0].Date!.Value - RecoverMatchWindow;
                var before = log.Lines[^1].Date!.Value + RecoverMatchWindow;
                foreach (var (date, type, sender, content) in Store.GetMessageTexts(log.Receiver, after, before))
                {
                    if (!stored.TryGetValue((type, sender, content), out var dates))
                        stored[(type, sender, content)] = dates = [];

                    dates.Add(date);
                }

                var missed = new List<PendingMessage>();
                foreach (var line in log.Lines)
                {
                    var key = (new ChatCode(line.LogKind, line.SourceKind, line.TargetKind).Type, line.Sender.TextValue, line.Content.TextValue);
                    if (stored.TryGetValue(key, out var dates))
                    {
                        var match = dates.FindIndex(date => (date - line.Date!.Value).Duration() <= RecoverMatchWindow);
                        if (match != -1)
                        {
                            dates.RemoveAt(match);
                            continue;
                        }
                    }

                    missed.Add(line);
                }

                if (missed.Count == 0)
                    return 0;

                missed[^1].SortTabsAfter = true;
                foreach (var pending in missed)
                    PendingAsync.Add(pending);

                Plugin.Log.Info($"Recovered {missed.Count} messages from the game's log");
                return missed.Count;
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Error recovering messages from the game's log");
                return 0;
            }
        });
    }

    private static bool ShouldStore(ChatCode code)
    {
        var isBattle = code.IsBattle();
        var isCraftOrGather = code.IsCraftOrGather();
        return (!isBattle && !isCraftOrGather) || (isBattle && Plugin.Config.DatabaseBattleMessages) || (isCraftOrGather && Plugin.Config.DatabaseGatherCraftMessages);
    }

    private static unsafe void PlayPlayerAlert(SeString sender)
    {
        if (Plugin.Config.PlayerAlerts.Count == 0)
            return;

        if (Plugin.Config.MuteAlertsInCutscenes && Plugin.CutsceneActive)
            return;

        if (sender.Payloads.FirstOrDefault(p => p is PlayerPayload) is not PlayerPayload player)
            return;

        var alert = Plugin.Config.PlayerAlerts.FirstOrDefault(a => a.Matches(player.PlayerName, player.World.RowId));
        if (alert != null)
            UIGlobals.PlayChatSoundEffect(alert.Sound);
    }

    // This hook is called immediately after receiving a message with the
    // message's content ID. If multiple messages are received in the same tick,
    // this will be called for each message immediately after ChatMessage is
    // called for each message.
    private unsafe void ContentIdResolver(RaptureLogModule* agent, ulong contentId, ulong accountId, int messageIndex, ushort worldId, ushort chatType)
    {
        try
        {
            ContentIdResolverHook?.Original(agent, contentId, accountId, messageIndex, worldId, chatType);
            if (PendingSync.Count == 0)
                return;

            PendingSync.Last().ContentId = contentId;
            PendingSync.Last().AccountId = accountId;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error in ContentIdResolver");
        }
    }

    private const int MaxStoreBatch = 256;
    private readonly List<(PendingMessage Pending, Message Message)> Batch = [];
    private readonly List<Message> ToStore = [];

    private void BuildInto(PendingMessage pendingMessage)
    {
        try
        {
            Batch.Add((pendingMessage, BuildMessage(pendingMessage)));
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Error processing pending message");
        }
    }

    private void StoreBatch()
    {
        ToStore.Clear();
        foreach (var (_, message) in Batch)
            if (ShouldStore(message.Code))
                ToStore.Add(message);

        if (ToStore.Count == 0)
            return;

        try
        {
            Store.UpsertMessages(ToStore);
        }
        catch (Exception ex)
        {
            // The transaction was rolled back, so try each message on its own
            // to keep every message that can be stored.
            Plugin.Log.Error(ex, $"Error storing {ToStore.Count} messages together, storing them one at a time");
            foreach (var message in ToStore)
            {
                try
                {
                    Store.UpsertMessages([message]);
                }
                catch (Exception inner)
                {
                    Plugin.Log.Error(inner, "Error storing message");
                }
            }
        }
    }

    private Message BuildMessage(PendingMessage pendingMessage)
    {
        var chatCode = new ChatCode(pendingMessage.LogKind, pendingMessage.SourceKind, pendingMessage.TargetKind);

        NameFormatting? formatting = null;
        if (pendingMessage.Sender.Payloads.Count > 0)
            formatting = FormatFor(chatCode.Type);

        var senderChunks = new List<Chunk>();
        if (formatting is { IsPresent: true })
        {
            senderChunks.Add(new TextChunk(ChunkSource.None, null, formatting.Before) { FallbackColor = chatCode.Type });
            senderChunks.AddRange(ChunkUtil.ToChunks(pendingMessage.Sender, ChunkSource.Sender, chatCode.Type));
            senderChunks.Add(new TextChunk(ChunkSource.None, null, formatting.After) { FallbackColor = chatCode.Type });
        }

        var contentChunks = ChunkUtil.ToChunks(pendingMessage.Content, ChunkSource.Content, chatCode.Type).ToList();
        return new Message(CurrentContentId, pendingMessage.ContentId, pendingMessage.AccountId, chatCode, senderChunks, contentChunks, pendingMessage.Sender, pendingMessage.Content, pendingMessage.Date)
        {
            InCutscene = pendingMessage.InCutscene,
        };
    }

    private void Deliver(PendingMessage pendingMessage, Message message)
    {
        // Recovered messages are old news, so they don't count as unread
        var recovered = pendingMessage.Date != null;
        var currentMatches = Plugin.CurrentTab.Matches(message);
        foreach (var tab in Plugin.Config.Tabs)
        {
            var unread = !recovered && !(tab.UnreadMode == UnreadMode.Unseen && Plugin.CurrentTab != tab && currentMatches);

            if (tab.Matches(message))
                tab.AddMessage(message, unread);
        }

        // Recovered messages are older than what's already in the tabs, so put
        // them in place once the whole batch is in.
        if (pendingMessage.SortTabsAfter)
            foreach (var tab in Plugin.Config.Tabs)
                tab.Messages.Sort();

        Plugin.TellWindows.ProcessMessage(message);
    }

    public class NameFormatting
    {
        public string Before { get; private set; } = string.Empty;
        public string After { get; private set; } = string.Empty;
        public bool IsPresent { get; private set; } = true;

        public static NameFormatting Empty()
        {
            return new NameFormatting { IsPresent = false, };
        }

        public static NameFormatting Of(string before, string after)
        {
            return new NameFormatting
            {
                Before = before,
                After = after,
            };
        }
    }

    private NameFormatting FormatFor(ChatType type)
    {
        if (Formats.TryGetValue(type, out var cached))
            return cached;

        var formats = Sheets.LogKindSheet.GetRow((uint)type).Format.ToList();
        static bool IsStringParam(ReadOnlySePayload payload, byte num)
        {
            if (payload.MacroCode != MacroCode.String)
                return false;

            return payload.TryGetExpression(out var expr1)
                && expr1.TryGetParameterExpression(out var expressionType, out var operand)
                && expressionType == (byte)ExpressionType.LocalString
                && operand.TryGetInt(out var lstrIndex)
                && lstrIndex == num;
        }

        var firstStringParam = formats.FindIndex(payload => IsStringParam(payload, 1));
        var secondStringParam = formats.FindIndex(payload => IsStringParam(payload, 2));

        if (firstStringParam == -1 || secondStringParam == -1)
            return NameFormatting.Empty();

        var before = formats
            .GetRange(0, firstStringParam)
            .Where(payload => payload.Type == ReadOnlySePayloadType.Text)
            .Select(text => Encoding.UTF8.GetString(text.Body.Span));
        var after = formats
            .GetRange(firstStringParam + 1, secondStringParam - firstStringParam)
            .Where(payload => payload.Type == ReadOnlySePayloadType.Text)
            .Select(text => Encoding.UTF8.GetString(text.Body.Span)); // Can't use `ToString()` as it defaults to macro

        var nameFormatting = NameFormatting.Of(string.Join("", before), string.Join("", after));
        Formats[type] = nameFormatting;

        return nameFormatting;
    }

    private class PendingMessage
    {
        public ulong ContentId; // 0 if unknown
        public ulong AccountId; // 0 if unknown
        public XivChatType LogKind;
        public XivChatRelationKind SourceKind;
        public XivChatRelationKind TargetKind;
        public required SeString Sender;
        public required SeString Content;
        public DateTimeOffset? Date; // null for now, set when recovered from the game's log
        public bool SortTabsAfter; // set on the last message of a recovered batch
        public bool InCutscene; //Denotes if the NPC dialogue was fdrom a cutscene
    }
}
