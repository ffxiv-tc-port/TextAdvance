using Dalamud.Interface.Utility;

namespace TextAdvance.Gui;

internal class Overlay : Window
{
    // 順序與 on[] 對應；代號不翻譯，設定頁勾選框標籤帶同樣代號。
    private static readonly string[] OverlayCodes = ["QA", "QC", "RP", "CS", "CC", "RH", "RF", "TS", "IN", "KI"];

    public Overlay() : base("TextAdvance overlay",
        ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoFocusOnAppearing
        | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.AlwaysUseWindowPadding | ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.IsOpen = true;
        this.RespectCloseHotkey = false;
    }

    public override bool DrawConditions()
    {
        return C.EnableOverlay && P.IsEnabled(true);
    }

    public override void PreDraw()
    {
        // Dalamud Window 基底類別的 PreDraw() 負責推每視窗不透明度(標題列右鍵選單那個滑桿)。
        // 覆寫而不呼叫 base 會讓那個內建功能對本視窗靜默半失效;base 的 push 要在最外層,
        // 才能與 PostDraw 結尾的 base.PostDraw() 構成後進先出的成對 pop。
        base.PreDraw();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
    }

    public override void Draw()
    {
        var blocked = P.BlockList.Count != 0;
        var col = blocked ? ImGuiColors.DalamudRed : ImGuiColors.DalamudOrange;
        if (S.IPCProvider.IsInExternalControl() && !blocked)
        {
            col = EColor.GreenBright;
        }
        if (P.IsDisableButtonHeld())
        {
            col = ImGuiColors.DalamudRed;
        }
        ImGuiEx.Text(col, "TextAdvance: ".Loc());
        ImGui.SameLine(0, 0);
        if (!blocked || Environment.TickCount64 % 2000 > 1000)
        {
            Span<bool> on = stackalloc bool[OverlayCodes.Length];
            on[0] = C.GetEnableQuestAccept();
            on[1] = C.GetEnableQuestComplete();
            on[2] = C.GetEnableRewardPick();
            on[3] = C.GetEnableCutsceneEsc();
            on[4] = C.GetEnableCutsceneSkipConfirm();
            on[5] = C.GetEnableRequestHandin();
            on[6] = C.GetEnableRequestFill();
            on[7] = C.GetEnableTalkSkip();
            on[8] = C.GetEnableAutoInteract();
            on[9] = C.GetEnableUseEventItem();
            var onCount = 0;
            foreach (var b in on)
            {
                if (b) onCount++;
            }
            if (onCount == on.Length)
            {
                ImGuiEx.Text(col, "All on".Loc());
            }
            else if (onCount == 0)
            {
                ImGuiEx.Text(ImGuiColors.DalamudGrey2, "All off".Loc());
            }
            else
            {
                // 只列例外：關掉的不比開著的多就列關掉的（灰），否則列開著的（狀態色）。每段各畫一次，不組字串。
                var listOff = on.Length - onCount <= onCount;
                var tagCol = listOff ? ImGuiColors.DalamudGrey2 : col;
                ImGuiEx.Text(tagCol, listOff ? "Off:".Loc() : "Only on:".Loc());
                var gap = ImGui.GetFontSize() / 4;
                for (var i = 0; i < on.Length; i++)
                {
                    if (on[i] == listOff) continue;
                    ImGui.SameLine(0, gap);
                    ImGuiEx.Text(tagCol, OverlayCodes[i]);
                }
            }
        }
        else
        {
            ImGuiEx.Text(ImGuiColors.DalamudRed, "paused externally".Loc());
        }

        this.Position = ImGuiHelpers.MainViewport.Pos + new Vector2(ImGuiHelpers.MainViewport.Size.X / 2 - ImGui.GetWindowSize().X / 2, 0) - C.OverlayOffset;
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar();
        base.PostDraw();
    }
}
