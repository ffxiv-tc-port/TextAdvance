using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace TextAdvance;

/// <summary>
/// 本檔契約：挑任務獎勵不靠特徵碼，對 JournalResult 第 7 個節點上的元件自己的 vtable 呼叫 ReceiveEvent（槽 2）。
/// 呼叫前三道型別檢查（元件節點、元件有 Uld 物件、元件型別＝JournalCanvas）任一不過就不呼叫。
/// 只在 addon 存活的同一幀使用；取得的元件指標不跨幀保存。
/// </summary>
public unsafe class Memory
{
    // JournalResult 版面：第 7 個節點是獎勵清單（JournalCanvas 元件）。
    private const int RewardCanvasNodeIndex = 7;
    // 遊戲處理「點了第 index 項自選獎勵」的事件：型別 9、參數 7＋index。改版後語意變了＝選錯或沒反應，不會是位址錯。
    private const AtkEventType PickEventType = (AtkEventType)9;
    private const int PickEventParamBase = 7;

    /// <summary>false ＝ CS 沒解到 <see cref="Control.GetFlightAllowedStatus"/>（直接呼叫會擲）；<see cref="Utils.CanFly"/> 此時一律回「不能飛」。</summary>
    internal bool CanCheckFlight => Control.MemberFunctionPointers.GetFlightAllowedStatus != null;

    private Memory()
    {
        // 只在載入時印一次：每行＝一項沒對上的特徵碼，與因此停掉的功能。
        if (!this.CanCheckFlight) PluginLog.Warning($"[TextAdvance] 特徵碼對不上（Control.GetFlightAllowedStatus）：判斷不了能不能飛，一律當成不能飛：任務導航不起飛、改走地面。");
    }

    /// <summary>取出 JournalResult 的獎勵清單元件；任一檢查不過回 null，<paramref name="reason"/> 是給 log 的繁中理由。</summary>
    internal static AtkComponentBase* TryGetRewardCanvas(AtkUnitBase* addon, out string reason)
    {
        if (addon == null)
        {
            reason = "JournalResult 不在";
            return null;
        }
        if (addon->UldManager.NodeList == null || addon->UldManager.NodeListCount <= RewardCanvasNodeIndex)
        {
            reason = "節點清單尚未建好(NodeListCount 不足)";
            return null;
        }
        var node = addon->UldManager.NodeList[RewardCanvasNodeIndex];
        if (node == null)
        {
            reason = "獎勵清單節點是空指標";
            return null;
        }
        // 第一道：元件節點的型別值從 1000 起；不是元件節點時 ->Component 讀到的是別的欄位。
        if ((ushort)node->Type < 1000)
        {
            reason = $"獎勵清單節點不是元件節點(Type={(ushort)node->Type})";
            return null;
        }
        var canvas = ((AtkComponentNode*)node)->Component;
        if (canvas == null)
        {
            reason = "獎勵清單節點還沒有 Component";
            return null;
        }
        if ((nint)canvas < 1024)
        {
            DuoLog.Error($"TextAdvance anti-crash: canvas={(nint)canvas:X16} invalid data detected. Please report to developer.");
            reason = "Component 位址異常";
            return null;
        }
        // 第二、三道：元件的 Uld 物件就是 AtkUldComponentInfo，元件型別在 +0x10。不用 CS 的 GetComponentType（那條要特徵碼）。
        if (canvas->UldManager.Objects == null)
        {
            reason = "獎勵清單元件沒有 Uld 物件";
            return null;
        }
        var type = ((AtkUldComponentInfo*)canvas->UldManager.Objects)->ComponentType;
        if (type != ComponentType.JournalCanvas)
        {
            reason = $"獎勵清單元件型別不是 JournalCanvas({(byte)type})";
            return null;
        }
        reason = null;
        return canvas;
    }

    /// <summary>把第 <paramref name="index"/> 項自選獎勵交給遊戲選取；型別檢查不過就不呼叫、寫一行 Information 後回 false。</summary>
    internal bool PickRewardItemUnsafe(AtkUnitBase* addon, int index)
    {
        var canvas = TryGetRewardCanvas(addon, out var reason);
        if (canvas == null)
        {
            PluginLog.Information($"[TextAdvance] 挑任務獎勵：{reason}，這次不挑(第 {index} 項)。");
            return false;
        }
        PluginLog.Information($"[TextAdvance] 挑任務獎勵：第 {index} 項(元件 {(nint)canvas:X16})");
        // 緩衝大小照原本經 hook 呼叫時的 100／50 bytes。
        var emptyBytes = stackalloc byte[50];
        var data = stackalloc JournalCanvasInputData[1];
        canvas->ReceiveEvent(PickEventType, PickEventParamBase + index, (AtkEvent*)data, (AtkEventData*)emptyBytes);
        return true;
    }
}
