using ECommons.ChatMethods;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using static TextAdvance.Executors.BarterStackMergeRules;
using AtkValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace TextAdvance.Executors;

/// <summary>
/// 以物易物商店（ShopExchangeItem）開著、這一刻沒有在交易時，把交易扣掉的道具（及商店所需道具）的未滿疊合併，
/// 下一筆的「任務需求」選單才列得出數量夠的那一疊。不按任何遊戲視窗；不綁 TextAdvance 主開關。
/// 本檔假設與契約：
/// - 每一步都在同一幀內「掃背包→挑兩疊→呼叫」，不跨幀保存任何原生指標；跨幀只存容器／格號。
/// - 一次只送一步，等本機背包反映這一步（或逾時）才送下一步；結果不如預期就整個商店期間停手。
/// - 驗的是本機容器（送出當幀就同步更新），驗不到伺服器接受與否；伺服器拒絕後的回滾不在此驗證，下一步一律從實際背包重新規劃。
/// - 別的插件暫停 TextAdvance（Locked）或按住暫時停用鍵時不動：兩邊同時搬同一疊會互相打架。
/// </summary>
internal static unsafe class ExecBarterStackMerge
{
    // 商店開好太快送東西遊戲會靜默忽略（實機 0.35～0.44 秒被忽略），比照 ICE 等滿 1 秒。
    private const long ShopSettleMs = 1000;
    // 交易視窗收掉後，扣數要等伺服器回來才寫進背包；等 1 秒再看前後差，避免拿到半更新的背包。
    private const long AfterTradeSettleMs = 1000;
    private const long StepIntervalMs = 500;
    private const long StepTimeoutMs = 3000;
    private const long EvalIntervalMs = 200;
    private const long ShopGoneGraceMs = 2000;
    // 每一步都讓未滿疊數嚴格減少，背包 1～4 最多 140 格，超過＝遊戲行為和假設不同。
    private const int MaxStepsPerShop = 150;

    // 台服 7.3 以物易物交易途中會出現的視窗；任一可見＝交易中。
    private static readonly string[] TradeWindows =
        ["ShopExchangeItemDialog", "Request", "ContextIconMenu", "SelectYesno", "InputNumeric", "SelectString", "SelectIconString", "ContextMenu"];
    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    // 商店 AtkValue（ICE 只在票據那家實機驗過）：[3] 整家道具數；所需道具 k＝整家序號×3＋第幾種。
    private const int IdxTotalItems = 3;
    private const int IdxCostHeldStart = 2590;
    private const int IdxCostItemStart = 3139;

    private sealed class Session(long now, Dictionary<(uint, bool), long> baseline)
    {
        public readonly long ReadySince = now;
        public long LastBusyAt;
        public long LastEvalAt;
        public long LastStepAt;
        public long ShopGoneSince;
        public bool CostChecked;
        public bool Stopped;
        public int Steps;
        public readonly Dictionary<(uint ItemId, bool Hq), long> Baseline = baseline;
        public readonly HashSet<(uint ItemId, bool Hq)> Traded = [];
        public readonly HashSet<uint> CostItems = [];
        public (Stack Src, Stack Dst, long SentAt)? Step;
    }

    private static Session Current;
    private static bool Faulted;
    private static bool MissingFunctionNotified;
    private static bool LayoutMismatchLogged;
    private static bool UpFrontMergeNotified;
    private static readonly List<Stack> Scan = [];
    private static readonly Dictionary<(uint ItemId, bool Hq), long> Totals = [];
    private static readonly Dictionary<uint, int> StackMaxCache = [];

    internal static void Tick()
    {
        if (Faulted || !C.BarterStackMerge)
        {
            Current = null;
            return;
        }
        try
        {
            TickCore();
        }
        catch (Exception e)
        {
            Faulted = true;
            Current = null;
            PluginLog.Warning($"[TextAdvance] 以物易物殘疊合併擲例外，插件重新載入前停用：{e}");
            ChatPrinter.Orange($"[TextAdvance] {"Leftover stack merging hit an error and is disabled until the plugin reloads.".Loc()}");
        }
    }

    private static void TickCore()
    {
        var shop = (AtkUnitBase*)Svc.GameGui.GetAddonByName("ShopExchangeItem", 1).Address;
        var now = Environment.TickCount64;
        if (!IsAddonReady(shop))
        {
            if (Current == null) return;
            // 交易途中商店可能暫時隱藏；連續不見一段時間且沒有交易視窗才算關店，否則基準會被交易後的背包蓋掉。
            Current.LastBusyAt = now;
            if (Current.ShopGoneSince == 0) Current.ShopGoneSince = now;
            else if (now - Current.ShopGoneSince >= ShopGoneGraceMs && !TradeWindowUp())
            {
                PluginLog.Debug($"[TextAdvance] 以物易物商店關閉，殘疊合併本次共 {Current.Steps} 步");
                Current = null;
            }
            return;
        }
        if (Current != null) Current.ShopGoneSince = 0;
        var busy = P.Locked || P.IsDisableButtonHeld() || TradeWindowUp();
        if (Current == null)
        {
            if (!ScanBags()) return;
            Current = new Session(now, new Dictionary<(uint, bool), long>(Totals));
            PluginLog.Debug($"[TextAdvance] 以物易物商店就緒，記下背包基準（{Totals.Count} 種）");
        }
        var s = Current;
        if (busy) s.LastBusyAt = now;
        if (s.Stopped || now - s.LastEvalAt < EvalIntervalMs) return;
        s.LastEvalAt = now;
        if (!ScanBags()) return;

        if (s.Step is { } step)
        {
            if (!HandlePendingStep(s, step, busy, now)) return;
        }
        if (busy) return;
        if (now - s.ReadySince < ShopSettleMs || now - s.LastBusyAt < AfterTradeSettleMs || now - s.LastStepAt < StepIntervalMs) return;

        if (!s.CostChecked) CheckShopCosts(shop, s);
        var tradedBefore = s.Traded.Count;
        CollectDecreased(s.Baseline, Totals, s.Traded);
        if (s.Traded.Count != tradedBefore)
            PluginLog.Debug($"[TextAdvance] 以物易物：這次商店期間被扣過的道具 {string.Join(",", s.Traded.Select(k => $"{k.ItemId}{(k.Hq ? "HQ" : "")}"))}");
        if (s.Traded.Count == 0 && s.CostItems.Count == 0) return;

        if (PlanMerge(Scan, (id, hq) => s.Traded.Contains((id, hq)) || s.CostItems.Contains(id), StackMax) is not { } plan) return;
        var src = Scan[plan.Src];
        var dst = Scan[plan.Dst];
        // 目的格是別的道具或別的品質時遊戲會交換位置而不是合併；同一幀掃到的兩格必須同道具同品質才送。
        if (src.ItemId != dst.ItemId || src.Hq != dst.Hq || src.Collectable || dst.Collectable) return;

        if (InventoryManager.MemberFunctionPointers.MoveItemSlot == null)
        {
            s.Stopped = true;
            if (!MissingFunctionNotified)
            {
                MissingFunctionNotified = true;
                PluginLog.Information("[TextAdvance] 找不到 InventoryManager.MoveItemSlot，以物易物殘疊合併停用");
                ChatPrinter.Orange($"[TextAdvance] {"Cannot find the game's item move function; leftover stack merging after barter trades is disabled.".Loc()}");
            }
            return;
        }
        if (s.Steps >= MaxStepsPerShop)
        {
            StopShop(s, $"合併步數超過 {MaxStepsPerShop}", src.ItemId, src.Hq, timeout: false);
            return;
        }
        var inv = InventoryManager.Instance();
        if (inv == null) return;
        // 交易沒扣過、只因為是這家店的所需道具才合併＝開店先合併；動背包的理由使用者看不到，每次遊戲提示一次。
        if (!UpFrontMergeNotified && !s.Traded.Contains((src.ItemId, src.Hq)))
        {
            UpFrontMergeNotified = true;
            PluginLog.Information($"[TextAdvance] 以物易物開店先合併：道具 {src.ItemId}{(src.Hq ? "HQ" : "")} 是這家店的所需道具，第一次送出合併");
            ChatPrinter.Green($"[TextAdvance] {"This barter shop asks for ??, so its leftover partial stacks are being merged now that the shop is open (shown once per session; turn off 'Merge leftover stacks after barter trades' to stop this).".Loc(ItemName(src.ItemId) + (src.Hq ? " HQ" : ""))}");
        }
        PluginLog.Debug($"[TextAdvance] 以物易物殘疊合併送出：道具 {src.ItemId}{(src.Hq ? "HQ" : "")} {(InventoryType)src.Container}#{src.Slot}（{src.Quantity}）→ {(InventoryType)dst.Container}#{dst.Slot}（{dst.Quantity}）");
        // 第 5 個參數必須是 true：false 只改本機、不送伺服器（畫面看起來合併了其實沒有）。
        inv->MoveItemSlot((InventoryType)src.Container, (ushort)src.Slot, (InventoryType)dst.Container, (ushort)dst.Slot, true);
        s.Step = (src, dst, now);
        s.Steps++;
    }

    /// <summary>回 true＝這一步已了結（成功），可以往下規劃；false＝還在等或已停手。</summary>
    private static bool HandlePendingStep(Session s, (Stack Src, Stack Dst, long SentAt) step, bool busy, long now)
    {
        var srcNow = SlotNow(step.Src);
        var dstNow = SlotNow(step.Dst);
        var max = StackMax(step.Dst.ItemId);
        switch (CheckStep(step.Src, step.Dst, srcNow, dstNow, max))
        {
            case StepOutcome.Expected:
                PluginLog.Information($"[TextAdvance] 以物易物殘疊合併：道具 {step.Dst.ItemId}{(step.Dst.Hq ? "HQ" : "")} {(InventoryType)step.Src.Container}#{step.Src.Slot}（{step.Src.Quantity}）＋{(InventoryType)step.Dst.Container}#{step.Dst.Slot}（{step.Dst.Quantity}）→ {dstNow.Quantity}＋{srcNow.Quantity}");
                s.Step = null;
                s.LastStepAt = now;
                return true;
            case StepOutcome.Unexpected when busy:
                // 交易中或被別的插件接手時兩格可能是被交易本身改掉的，無法歸因；放掉這一步，之後從實際背包重新規劃。
                PluginLog.Debug($"[TextAdvance] 以物易物殘疊合併：交易中兩格變成 {srcNow.Quantity}／{dstNow.Quantity}，放掉這一步");
                s.Step = null;
                s.LastStepAt = now;
                return false;
            case StepOutcome.Unexpected:
                StopShop(s, $"合併結果不如預期：{step.Src.Quantity}＋{step.Dst.Quantity} 變成 來源 {srcNow.ItemId}×{srcNow.Quantity}、目的 {dstNow.ItemId}×{dstNow.Quantity}", step.Dst.ItemId, step.Dst.Hq, timeout: false);
                return false;
            default:
                if (now - step.SentAt >= StepTimeoutMs)
                    StopShop(s, $"送出合併 {StepTimeoutMs / 1000} 秒後兩格仍是 {srcNow.Quantity}／{dstNow.Quantity}", step.Dst.ItemId, step.Dst.Hq, timeout: true);
                return false;
        }
    }

    private static void StopShop(Session s, string reason, uint itemId, bool hq, bool timeout)
    {
        s.Stopped = true;
        s.Step = null;
        PluginLog.Information($"[TextAdvance] 以物易物殘疊合併停手（這次商店期間）：道具 {itemId}{(hq ? "HQ" : "")}，{reason}");
        var name = ItemName(itemId) + (hq ? " HQ" : "");
        ChatPrinter.Orange("[TextAdvance] " + (timeout
            ? "Merging leftover stacks of ?? got no response within ?? seconds; automatic merging is paused until this shop is closed. Please merge the stacks by hand.".Loc(name, StepTimeoutMs / 1000)
            : "Merging leftover stacks of ?? gave an unexpected result; automatic merging is paused until this shop is closed. Please check your inventory.".Loc(name)));
    }

    private static void CheckShopCosts(AtkUnitBase* shop, Session s)
    {
        s.CostChecked = true;
        if (!TryReadUInt(shop, IdxTotalItems, out var total)) return;
        var entries = new List<(uint ItemId, uint Held)>();
        for (long k = 0; k < (long)total * 3; k++)
        {
            if (!TryReadUInt(shop, IdxCostItemStart + (int)k, out var itemId) || !TryReadUInt(shop, IdxCostHeldStart + (int)k, out var held)) break;
            entries.Add((itemId, held));
        }
        var result = CheckCostLayout(entries, OwnHeld, id => StackMax(id) > 1, s.CostItems, out var mismatch);
        if (result == CostLayoutCheck.Mismatch && !LayoutMismatchLogged)
        {
            LayoutMismatchLogged = true;
            PluginLog.Information($"[TextAdvance] 以物易物商店所需道具的版面對不上（道具 {mismatch.ItemId}：商店說持有 {mismatch.Held}、背包算出 {mismatch.Own}；共讀 {entries.Count} 筆），開店時不先合併，只合併交易扣掉的道具");
            ChatPrinter.Orange($"[TextAdvance] {"Could not read this barter shop's list of required items as expected, so stacks are not merged when the shop opens; only leftover stacks of items spent in trades will be merged.".Loc()}");
        }
        else
        {
            PluginLog.Debug($"[TextAdvance] 以物易物商店所需道具校驗：{result}，讀 {entries.Count} 筆，先合併 {string.Join(",", s.CostItems)}");
        }
    }

    private static bool TryReadUInt(AtkUnitBase* addon, int index, out uint value)
    {
        value = 0;
        if (addon == null || addon->AtkValues == null || index < 0 || index >= addon->AtkValuesCount) return false;
        var v = addon->AtkValues[index];
        if (v.Type != AtkValueType.UInt && v.Type != AtkValueType.Int) return false;
        value = v.UInt;
        return true;
    }

    private static bool TradeWindowUp()
    {
        foreach (var name in TradeWindows)
        {
            var a = (AtkUnitBase*)Svc.GameGui.GetAddonByName(name, 1).Address;
            if (a != null && a->IsVisible) return true;
        }
        var stage = AtkStage.Instance();
        return stage != null && stage->DragDropManager.IsDragging;
    }

    /// <summary>重掃背包 1～4 到 <see cref="Scan"/>／<see cref="Totals"/>；任一容器還沒載入回 false。</summary>
    private static bool ScanBags()
    {
        Scan.Clear();
        Totals.Clear();
        var inv = InventoryManager.Instance();
        if (inv == null) return false;
        foreach (var type in Bags)
        {
            var c = inv->GetInventoryContainer(type);
            if (c == null || !c->IsLoaded || c->Items == null) return false;
            for (var i = 0; i < c->Size; i++)
            {
                var it = &c->Items[i];
                if (it->IsSymbolic || it->ItemId == 0 || it->Quantity <= 0) continue;
                var hq = (it->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                var col = (it->Flags & InventoryItem.ItemFlags.Collectable) != 0;
                Scan.Add(new Stack((int)type, i, it->ItemId, hq, col, it->Quantity));
                Totals[(it->ItemId, hq)] = Totals.GetValueOrDefault((it->ItemId, hq)) + it->Quantity;
            }
        }
        return true;
    }

    private static Stack SlotNow(in Stack before)
    {
        foreach (var x in Scan)
        {
            if (x.Container == before.Container && x.Slot == before.Slot) return x;
        }
        return new Stack(before.Container, before.Slot, 0, false, false, 0);
    }

    private static long OwnHeld(uint itemId) => Totals.GetValueOrDefault((itemId, false)) + Totals.GetValueOrDefault((itemId, true));

    /// <summary>道具表的單疊上限；收藏品、查不到的道具回 0（＝不合併）。</summary>
    private static int StackMax(uint itemId)
    {
        if (!StackMaxCache.TryGetValue(itemId, out var max))
        {
            var row = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
            max = row == null || row.Value.IsCollectable ? 0 : (int)Math.Min(row.Value.StackSize, int.MaxValue);
            StackMaxCache[itemId] = max;
        }
        return max;
    }

    private static string ItemName(uint itemId)
    {
        var name = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ExtractText();
        return string.IsNullOrEmpty(name) ? itemId.ToString() : name;
    }
}
