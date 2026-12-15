using ECommons.Automation;
using ECommons.Automation.LegacyTaskManager;
using ECommons.ChatMethods;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using TextAdvance.Helpers;
using Callback = ECommons.Automation.Callback;

namespace TextAdvance.Executors;

//by Taurenkey https://github.com/PunishXIV/PandorasBox/blob/24a4352f5b01751767c7ca7f1d4b48369be98711/PandorasBox/Features/UI/AutoSelectTurnin.cs
internal static unsafe class ExecRequestFill
{
    private static bool active = false;

    private static List<int> SlotsFilled { get; set; } = [];

    private static TaskManager TaskManager => P.TaskManager;
    public static bool DontFillThisWindow = false;
    private static bool GateStopLogged = false;

    /// <summary>Request 不在時由 <c>TextAdvance.Tick</c> 每幀無條件呼叫（不受鎖、主開關、停用鍵影響）：重置這扇窗的狀態並清掉填格佇列。</summary>
    internal static void ResetWindow()
    {
        DontFillThisWindow = false;
        active = false;
        GateStopLogged = false;
        SlotsFilled.Clear();
        TaskManager.Abort();
    }

    internal static void Tick()
    {
        if (!TryGetAddonByName<AddonRequest>("Request", out var addon) || !IsAddonReady((AtkUnitBase*)addon)) return;
        if (DontFillThisWindow) return;
        if (SlotsFilled.Contains(addon->EntryCount))
        {
            TaskManager.Abort();
            return;
        }
        // 已有一批在跑就不再排：佇列一個 tick 只跑一個任務，每幀整批重排只會堆出重複任務。
        if (TaskManager.IsBusy) return;
        for (var i = 1; i <= addon->EntryCount; i++)
        {
            active = true;
            if (SlotsFilled.Contains(i)) continue;
            var val = i;
            // 在迴圈內另存一份再捕獲：捕獲 out 變數會讓 Request 沒開時每幀也配置閉包。
            var window = addon;
            TaskManager.Enqueue(() => TryClickItem(window, val));
        }
    }

    private static bool? TryClickItem(AddonRequest* addon, int i)
    {
        // Tick 的閘門只擋得住排入，擋不住已排入的任務：點擊當下重判，不過就回 null 清掉整條佇列。
        if (P.Locked || P.IsDisableButtonHeld() || !P.IsEnabled() || !C.GetEnableRequestFill())
        {
            if (!GateStopLogged)
            {
                GateStopLogged = true;
                PluginLog.Information("[TextAdvance] 填交納格：已暫停、停用或按住暫時停用鍵，清掉已排入的填格任務");
            }
            return null;
        }
        if (SlotsFilled.Contains(i)) return true;

        // 🔴 addon 是 Tick 那一幀捕獲、被 TaskManager 跨 tick 使用的原生指標。任務真正執行時先重查,絕不對捕獲的舊指標解參:
        //    Request 不在(或還沒 ready)→ 這一輪不碰、回 false(Request 消失時 ResetWindow 同一幀已 Abort 整條佇列;
        //    TextAdvance.Tick 先於 TaskManager 訂閱 Framework.Update,所以先被叫到);
        //    在但位址不同(舊窗已換成新窗)→ 這個任務已過期,回 true 讓佇列往下排空,Tick 會用新位址重新排。
        if (!TryGetAddonByName<AddonRequest>("Request", out var live) || !IsAddonReady((AtkUnitBase*)live)) return false;
        if (live != addon) return true;

        var contextMenu = (AtkUnitBase*)Svc.GameGui.GetAddonByName("ContextIconMenu", 1).Address;

        if (contextMenu is null || !contextMenu->IsVisible)
        {
            // 上一格選完的選單記號還沒解除（常駐窗要連續隱藏 20 幀）就開下一格，選單會在記號還在時重新出現、
            // 被守衛擋到 60 幀逃生口；先等記號解除再開。
            if (AddonPressGuard.HasPendingPress("ContextIconMenu")) return false;
            var slot = i - 1;

            // 刻意的重試迴圈(每 tick 重送直到 ContextIconMenu 出現)也要罩:同一扇 Request(位址)的同一格
            // 15 幀內不重送(選單通常 1~2 幀就出現,正常路徑不受影響);交出之後(不帶參數的 "Request" key
            // 記著這個位址)任何一格都不送 —— 使用者中途取消、窗關閉中那幾幀 IsAddonReady 仍全過,再 Fire 就是 AccessViolation。
            // 被擋回 false = 與「送了但選單還沒出現」同一條既有路徑,下一 tick 再來;不回 null(null 會清掉整條佇列)。
            if (!AddonPressGuard.TryPressOnce("Request", (nint)addon, "Request.Fill", paramKey: $"fill:{slot}", escapeIsRoutine: true)) return false;
            Callback.Fire(&addon->AtkUnitBase, false, 2, slot, 0, 0);

            return false;
        }
        else
        {
            // 🔴 選件即關 ContextIconMenu:同一扇(位址)只送一次。上一格選完、選單關閉中的那幾幀 IsVisible 仍真,
            //    下一格的任務(同一批 Enqueue 的)會走到這裡 —— 被擋回 false(不是 null:null 會清掉整條佇列),
            //    也不把這格記成已填;等選單真的收掉(常駐窗:連續隱藏;其餘:位址消失/PreFinalize)後再對 Request 重新開一次選單。
            if (!AddonPressGuard.TryPressOnce("ContextIconMenu", (nint)contextMenu, "ContextIconMenu.Select")) return false;

            var contextIconMenu = (AddonContextIconMenu*)contextMenu;
            var entryCount = contextIconMenu->EntryCount;

            // 選單一疊一項，不能用位置猜 HQ／NQ：讀每一項指向的背包格再選（規則在 RequestFillRules）。
            var qualityPref = C.GetRequestFillQualityPreference();
            bool? wantHq = qualityPref switch
            {
                RequestFillQualityPreference.HQ => true,
                RequestFillQualityPreference.NQ => false,
                _ => null,
            };
            var countMatches = MenuEntryCountMatches(contextMenu, entryCount);
            var picked = RequestFillRules.PickEntry(wantHq, entryCount, k => countMatches ? EntryIsHq(contextMenu, k) : null);
            if (picked is not { } selectedIndex)
            {
                PluginLog.Information($"[TextAdvance] 填充請求第 {i} 格：選單 {entryCount} 項，偏好 {qualityPref}，讀不出各項品質，這扇窗不自動填充");
                if (!QualityUnreadableNotified)
                {
                    QualityUnreadableNotified = true;
                    ChatPrinter.Orange($"[TextAdvance] {"Automatic request fill could not tell which items are HQ, so it stopped for this window instead of guessing. Please pick the item yourself.".Loc()}");
                }
                DontFillThisWindow = true;
                return null;
            }
            PluginLog.Information($"[TextAdvance] 填充請求第 {i} 格：選單 {entryCount} 項，偏好 {qualityPref}，選第 {selectedIndex} 項（{DescribeEntry(contextMenu, selectedIndex)}）");
            Callback.Fire(contextMenu, false, 0, selectedIndex, 1021003, 0, 0);
            SlotsFilled.Add(i);
            return true;
        }
    }

    // ContextIconMenu（任務需求的道具選單）AtkValue：[4] 項數；第 k 項 [12+8k]＝(背包種類<<16)|格。
    // 與 ICE HandInMenu 同一份版面知識（台服 7.3 離線讀執行檔）；改版時兩邊一起改。
    private const int IdxMenuCount = 4;
    private const int IdxFirstPacked = 12;
    private const int MenuEntryStride = 8;
    private static bool QualityUnreadableNotified;

    private static bool TryReadMenuUInt(AtkUnitBase* menu, int index, out uint value)
    {
        value = 0;
        if (menu->AtkValues == null || index >= menu->AtkValuesCount) return false;
        var v = menu->AtkValues[index];
        if (v.Type != FFXIVClientStructs.FFXIV.Component.GUI.ValueType.UInt && v.Type != FFXIVClientStructs.FFXIV.Component.GUI.ValueType.Int) return false;
        value = v.UInt;
        return true;
    }

    private static bool MenuEntryCountMatches(AtkUnitBase* menu, int entryCount)
        => TryReadMenuUInt(menu, IdxMenuCount, out var n) && n == entryCount;

    private static InventoryItem* EntryItem(AtkUnitBase* menu, int k)
    {
        if (!TryReadMenuUInt(menu, IdxFirstPacked + k * MenuEntryStride, out var packed)) return null;
        var (container, slot) = RequestFillRules.Unpack(packed);
        if (!RequestFillRules.IsReadableContainer(container)) return null;
        // CS 沒解到時直接呼叫會擲；當成讀不到，不讓「不指定品質」的既有路徑跟著壞。
        if (InventoryManager.MemberFunctionPointers.GetInventoryContainer == null) return null;
        var inv = InventoryManager.Instance();
        if (inv == null) return null;
        var c = inv->GetInventoryContainer((InventoryType)container);
        if (c == null || !c->IsLoaded || c->Items == null || slot >= c->Size) return null;
        var item = &c->Items[slot];
        return item->ItemId == 0 ? null : item;
    }

    private static bool? EntryIsHq(AtkUnitBase* menu, int k)
    {
        var item = EntryItem(menu, k);
        return item == null ? null : (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
    }

    private static string DescribeEntry(AtkUnitBase* menu, int k)
    {
        if (!TryReadMenuUInt(menu, IdxFirstPacked + k * MenuEntryStride, out var packed)) return "讀不到格號";
        var (container, slot) = RequestFillRules.Unpack(packed);
        var hq = EntryIsHq(menu, k);
        return $"{(InventoryType)container}#{slot}，HQ={(hq == null ? "?" : hq.Value ? "是" : "否")}";
    }

    internal static List<uint> GetRequestedItemList()
    {
        var ret = new List<uint>();
        if (TryGetAddonByName<AddonRequest>("Request", out var addon) && IsAddonReady((AtkUnitBase*)addon))
        {
            var invman = InventoryManager.Instance();
        }
        return ret;
    }
}
