namespace TextAdvance.Executors;

/// <summary>
/// 以物易物殘疊合併的純規則：不碰遊戲記憶體，<c>tests/BarterStackMerge</c> 離線驗。
/// 契約：只在同道具、同品質、非收藏品、未滿的疊之間配對；每一步讓「未滿疊數」嚴格減少，所以會收斂、不會來回搬。
/// </summary>
internal static class BarterStackMergeRules
{
    public readonly record struct Stack(int Container, int Slot, uint ItemId, bool Hq, bool Collectable, int Quantity);

    public enum StepOutcome { Pending, Expected, Unexpected }

    public enum CostLayoutCheck { Ok, NoEntries, Mismatch }

    /// <summary>道具 ID 低於此值是 Gil、水晶、通貨，不在背包 1～4，持有數自己算不出來。</summary>
    public const uint FirstInventoryItemId = 100;

    public static bool IsMergeable(in Stack s, int stackMax)
        => s.ItemId != 0 && !s.Collectable && stackMax > 1 && s.Quantity > 0 && s.Quantity < stackMax;

    /// <summary>
    /// 下一步把哪一疊（Src）併進哪一疊（Dst）；回傳的是 <paramref name="stacks"/> 的索引，沒有可合併的回 null。
    /// 目的疊＝該道具最大的未滿疊（同數量取前面那疊），來源疊＝其餘最小的未滿疊。
    /// 兩疊保證同道具、同品質、都不是收藏品：目的格不是同一種道具時，遊戲會交換位置而不是合併。
    /// </summary>
    public static (int Src, int Dst)? PlanMerge(IReadOnlyList<Stack> stacks, Func<uint, bool, bool> isTarget, Func<uint, int> stackMax)
    {
        for (var i = 0; i < stacks.Count; i++)
        {
            var s = stacks[i];
            var max = stackMax(s.ItemId);
            if (!IsMergeable(s, max) || !isTarget(s.ItemId, s.Hq)) continue;
            if (SeenEarlier(stacks, i, max)) continue;

            var dst = -1;
            for (var j = i; j < stacks.Count; j++)
            {
                if (!SameKeyMergeable(stacks[j], s, max)) continue;
                if (dst < 0 || stacks[j].Quantity > stacks[dst].Quantity) dst = j;
            }
            var src = -1;
            for (var j = i; j < stacks.Count; j++)
            {
                if (j == dst || !SameKeyMergeable(stacks[j], s, max)) continue;
                if (src < 0 || stacks[j].Quantity <= stacks[src].Quantity) src = j;
            }
            if (src >= 0) return (src, dst);
        }
        return null;
    }

    private static bool SameKeyMergeable(in Stack x, in Stack key, int max)
        => x.ItemId == key.ItemId && x.Hq == key.Hq && IsMergeable(x, max);

    private static bool SeenEarlier(IReadOnlyList<Stack> stacks, int i, int max)
    {
        for (var j = 0; j < i; j++)
        {
            if (SameKeyMergeable(stacks[j], stacks[i], max)) return true;
        }
        return false;
    }

    /// <summary>
    /// 送出一步之後兩格在本機容器的現況：都沒變＝本機還沒反映；變成「目的補到 min(上限, 兩疊和)、來源剩差額（0 可以是空格）」＝如預期；
    /// 其他任何變化（例：遊戲把兩格交換位置）＝不如預期，呼叫端要停手。本機在送出當幀就更新，這裡驗不到伺服器是否接受。
    /// </summary>
    public static StepOutcome CheckStep(in Stack srcBefore, in Stack dstBefore, in Stack srcNow, in Stack dstNow, int stackMax)
    {
        if (srcNow == srcBefore && dstNow == dstBefore) return StepOutcome.Pending;
        var moved = Math.Min(srcBefore.Quantity, stackMax - dstBefore.Quantity);
        if (moved <= 0) return StepOutcome.Unexpected;
        var dstOk = dstNow.ItemId == dstBefore.ItemId && dstNow.Hq == dstBefore.Hq && dstNow.Quantity == dstBefore.Quantity + moved;
        var srcLeft = srcBefore.Quantity - moved;
        var srcOk = srcLeft == 0
            ? srcNow.ItemId == 0 || srcNow.Quantity == 0
            : srcNow.ItemId == srcBefore.ItemId && srcNow.Hq == srcBefore.Hq && srcNow.Quantity == srcLeft;
        return dstOk && srcOk ? StepOutcome.Expected : StepOutcome.Unexpected;
    }

    /// <summary>持有總數比基準少的（道具, 品質）加進 <paramref name="into"/>；現況沒有的鍵當 0。</summary>
    public static void CollectDecreased(IReadOnlyDictionary<(uint ItemId, bool Hq), long> baseline,
        IReadOnlyDictionary<(uint ItemId, bool Hq), long> current, ISet<(uint ItemId, bool Hq)> into)
    {
        foreach (var (key, before) in baseline)
        {
            if ((current.TryGetValue(key, out var now) ? now : 0) < before) into.Add(key);
        }
    }

    /// <summary>
    /// 商店 AtkValue 的所需道具版面自我校驗：每一個相關道具「遊戲算的持有數」都要等於自己算的才信，
    /// 一筆對不上就整份不信（<paramref name="into"/> 不動）。信了就把持有數 &gt; 0 的道具加進 <paramref name="into"/>。
    /// </summary>
    public static CostLayoutCheck CheckCostLayout(IReadOnlyList<(uint ItemId, uint Held)> entries, Func<uint, long> ownHeld,
        Func<uint, bool> relevant, ISet<uint> into, out (uint ItemId, uint Held, long Own) firstMismatch)
    {
        firstMismatch = default;
        var checkedCount = 0;
        foreach (var (itemId, held) in entries)
        {
            if (itemId < FirstInventoryItemId || !relevant(itemId)) continue;
            var own = ownHeld(itemId);
            if (held != own)
            {
                firstMismatch = (itemId, held, own);
                return CostLayoutCheck.Mismatch;
            }
            checkedCount++;
        }
        if (checkedCount == 0) return CostLayoutCheck.NoEntries;
        foreach (var (itemId, held) in entries)
        {
            if (itemId >= FirstInventoryItemId && held > 0 && relevant(itemId)) into.Add(itemId);
        }
        return CostLayoutCheck.Ok;
    }
}
