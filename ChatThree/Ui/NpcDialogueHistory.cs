using System.Numerics;
using ChatThree.Code;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace ChatThree.Ui;

public class NpcDialogueHistory : ThemedWindow
{

    private int MaxLines = 100;
    private bool CutsceneOnly;

    private readonly Plugin Plugin;
    private Message[] Messages = [];
    private bool IsLoading;
    private long NextRefresh;

    public NpcDialogueHistory(Plugin plugin) : base("NPC Dialogue###chat3-npc-dialogue")
    {
        Plugin = plugin;
        Size = new Vector2(450, 350);
        SizeCondition = ImGuiCond.FirstUseEver;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;

        Plugin.Commands.Register("/chat3npc", "Show recent NPC dialogue.", true).Execute += OnCommand;
    }

    public void Dispose()
    {
        Plugin.Commands.Register("/chat3npc").Execute -= OnCommand;
    }

    private void OnCommand(string _, string arguments)
    {
        var argument = arguments.Trim().ToLowerInvariant();

        if (argument == "cs")
            CutsceneOnly = true;
        else if (argument == "all")
            CutsceneOnly = false;
        else if (int.TryParse(argument, out var lines) && lines > 0)
            MaxLines = lines;
        else
        {
            Toggle();
            return;
        }

        WindowName = CutsceneOnly
            ? "NPC Dialogue (Cutscenes)###chat3-npc-dialogue"
            : "NPC Dialogue###chat3-npc-dialogue";

        NextRefresh = 0;
        IsOpen = true;
    }

    public override void OnOpen() => NextRefresh = 0;

    public override void PreDraw()
    {
        base.PreDraw(); // applies the theme
        BgAlpha = Plugin.Config.WindowAlpha / 100f;
    }
    public override void Draw()
    {
        Refresh();

        var atBottom = ImGui.GetScrollY() >= ImGui.GetScrollMaxY();

        //foreach (var message in Messages)
        //{
        //    Plugin.ChatLog.InputHandler.ChunkHandler.DrawChunks([.. message.Sender, .. message.Content]);
        //    ImGui.Spacing();
        //    ImGui.Separator();
        //}

        ImGui.Spacing();
        
        for (var i = 0; i < Messages.Length; i++)
        {
            if (i > 0)
            {

                ImGui.Separator();
                ImGui.Spacing();
            }

            var message = Messages[i];
            Plugin.ChatLog.InputHandler.ChunkHandler.DrawChunks([.. message.Sender, .. message.Content]);
            ImGui.Spacing();
        }

        if (atBottom)
            ImGui.SetScrollHereY(1.0f);
    }

    private void Refresh()
    {
        if (IsLoading || Environment.TickCount64 < NextRefresh)
            return;

        IsLoading = true;
        NextRefresh = Environment.TickCount64 + 1_000;
        var character = Plugin.PlayerState.ContentId;

        Task.Run(() =>
        {
            try
            {
                using var messages = Plugin.MessageManager.Store.GetMostRecentMessages(
                    character, DateTimeOffset.UtcNow.AddHours(-24), MaxLines,
                    [ChatType.NpcDialogue], CutsceneOnly);

                Messages = messages.ToArray();
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Failed reading NPC dialogue");
            }
            finally
            {
                IsLoading = false;
            }
        });
    }

}