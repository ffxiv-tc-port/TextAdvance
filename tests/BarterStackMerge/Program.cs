// 以物易物殘疊合併純規則的離線探針：dotnet run（exit 0＝全過）。突變體用 -p:RulesPath=<改過的副本>。
using TextAdvance.Executors;
using static TextAdvance.Executors.BarterStackMergeRules;

var checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new Exception("FAIL: " + message);
}

const uint Voucher = 1000;  // 上限 999
const uint Potion = 2000;   // 上限 99
const uint Gear = 3000;     // 不能疊
int Max(uint id) => id switch { Potion => 99, Gear => 1, 0 => 0, _ => 999 };
bool All(uint id, bool hq) => true;
Stack S(int slot, uint id, int q, bool hq = false, bool col = false, int container = 0) => new(container, slot, id, hq, col, q);

// 遊戲合併語意：目的補到上限，來源剩差額（0＝空格）。
List<Stack> Apply(List<Stack> list, (int Src, int Dst) p)
{
    var src = list[p.Src];
    var dst = list[p.Dst];
    var moved = Math.Min(src.Quantity, Max(dst.ItemId) - dst.Quantity);
    var next = new List<Stack>(list);
    next[p.Dst] = dst with { Quantity = dst.Quantity + moved };
    next[p.Src] = src.Quantity - moved == 0 ? new Stack(src.Container, src.Slot, 0, false, false, 0) : src with { Quantity = src.Quantity - moved };
    Check(CheckStep(src, dst, next[p.Src], next[p.Dst], Max(dst.ItemId)) == StepOutcome.Expected, "simulated game merge is Expected");
    return next;
}

// 不同品質、不同道具不合。
Check(PlanMerge([S(0, Voucher, 300), S(1, Voucher, 200, hq: true)], All, Max) is null, "NQ and HQ never pair");
Check(PlanMerge([S(0, Voucher, 300), S(1, Voucher + 1, 200)], All, Max) is null, "different items never pair");
Check(PlanMerge([S(0, Voucher, 300), S(1, Voucher, 200, hq: true), S(2, Voucher, 100, hq: true)], All, Max) == (2, 1), "HQ pair found, NQ single left alone");

// 滿疊不動。
Check(PlanMerge([S(0, Voucher, 999), S(1, Voucher, 500)], All, Max) is null, "full + one partial -> nothing");
Check(PlanMerge([S(0, Voucher, 999), S(1, Voucher, 500), S(2, Voucher, 400)], All, Max) == (2, 1), "full stack is never src or dst");
Check(PlanMerge([S(0, Potion, 99), S(1, Potion, 99)], All, Max) is null, "per-item cap (99) respected");

// 兩疊加起來超過上限：只補滿一疊，剩的留著。
{
    var list = new List<Stack> { S(0, Voucher, 600), S(1, Voucher, 500) };
    var p = PlanMerge(list, All, Max);
    Check(p == (1, 0), "smaller into larger");
    list = Apply(list, p!.Value);
    Check(list[0].Quantity == 999 && list[1].Quantity == 101, "overflow fills one stack, remainder stays");
    Check(PlanMerge(list, All, Max) is null, "after overflow only one partial remains -> done");
}

// 沒有可合併的回 null。
Check(PlanMerge([], All, Max) is null, "empty");
Check(PlanMerge([S(0, Voucher, 356)], All, Max) is null, "single partial");
Check(PlanMerge([S(0, Gear, 1), S(1, Gear, 1)], All, Max) is null, "non-stackable never pairs");
Check(PlanMerge([S(0, Voucher, 300, col: true), S(1, Voucher, 200, col: true)], All, Max) is null, "collectables never pair");
Check(PlanMerge([S(0, Voucher, 300, col: true), S(1, Voucher, 200), S(2, Voucher, 100)], All, Max) == (2, 1), "collectable excluded, others pair");
Check(PlanMerge([S(0, 0, 5), S(1, 0, 5)], All, Max) is null, "empty item id never pairs");

// 只合併目標鍵。
Check(PlanMerge([S(0, Voucher, 300), S(1, Voucher, 200)], (id, hq) => hq, Max) is null, "NQ not targeted -> nothing");
Check(PlanMerge([S(0, Potion, 30), S(1, Voucher, 300), S(2, Voucher, 200), S(3, Potion, 20)], (id, hq) => id == Voucher, Max) == (2, 1), "only targeted item");

// 實機案例：99+999+356 → 999+455。
{
    var list = new List<Stack> { S(0, Voucher, 99, container: 1), S(7, Voucher, 356, container: 3), S(3, Voucher, 999, container: 2) };
    var p = PlanMerge(list, All, Max);
    Check(p == (0, 1), "live case: 99 into 356");
    list = Apply(list, p!.Value);
    Check(list[1].Quantity == 455 && list[0].ItemId == 0 && PlanMerge(list, All, Max) is null, "live case result 999+455");
}

// 多疊、多道具：會收斂、不來回、總數不變、每鍵最後最多一疊未滿。
var starts = new List<List<Stack>>
{
    new() { S(0, Voucher, 34), S(1, Voucher, 999), S(2, Voucher, 500), S(3, Voucher, 700), S(4, Voucher, 12) },
    new() { S(0, Voucher, 998), S(1, Voucher, 998), S(2, Voucher, 998) },
    new() { S(0, Voucher, 1), S(1, Voucher, 1), S(2, Voucher, 1), S(3, Voucher, 1), S(4, Voucher, 1), S(5, Voucher, 1) },
    new() { S(0, Potion, 50), S(1, Voucher, 300), S(2, Potion, 60), S(3, Voucher, 800, hq: true), S(4, Voucher, 700, hq: true), S(5, Voucher, 300), S(6, Potion, 98) },
    new() { S(0, Voucher, 300), S(1, Voucher, 300) },
};
var rng = new Random(12345);
for (var n = 0; n < 200; n++)
{
    var l = new List<Stack>();
    for (var i = 0; i < 40; i++)
    {
        var id = (uint)(rng.Next(3) switch { 0 => Voucher, 1 => Potion, _ => Voucher + 1 });
        l.Add(S(i, id, rng.Next(1, Max(id) + 1), hq: rng.Next(4) == 0));
    }
    starts.Add(l);
}
foreach (var start in starts)
{
    var list = new List<Stack>(start);
    long Sum(uint id, bool hq) => list.Where(x => x.ItemId == id && x.Hq == hq).Sum(x => (long)x.Quantity);
    var keys = start.Select(x => (x.ItemId, x.Hq)).Distinct().ToList();
    var totals = keys.ToDictionary(k => k, k => Sum(k.ItemId, k.Hq));
    var steps = 0;
    while (PlanMerge(list, All, Max) is { } p && steps < 200)
    {
        Check(list[p.Src].ItemId == list[p.Dst].ItemId && list[p.Src].Hq == list[p.Dst].Hq, "pair is same item and quality");
        Check(p.Src != p.Dst, "src != dst");
        var partialsBefore = list.Count(x => IsMergeable(x, Max(x.ItemId)));
        list = Apply(list, p);
        Check(list.Count(x => IsMergeable(x, Max(x.ItemId))) < partialsBefore, "every step strictly reduces partial stacks");
        steps++;
    }
    Check(steps < 200, "converges");
    foreach (var k in keys)
    {
        Check(Sum(k.ItemId, k.Hq) == totals[k], "total preserved");
        Check(list.Count(x => x.ItemId == k.ItemId && x.Hq == k.Hq && IsMergeable(x, Max(x.ItemId))) <= 1, "at most one partial per key");
    }
}

// 送出後的判讀：沒變＝等；交換位置＝不如預期；只動一格＝不如預期。
{
    var src = S(0, Voucher, 99, container: 1);
    var dst = S(7, Voucher, 356, container: 3);
    Check(CheckStep(src, dst, src, dst, 999) == StepOutcome.Pending, "unchanged -> pending");
    Check(CheckStep(src, dst, src with { Quantity = 356 }, dst with { Quantity = 99 }, 999) == StepOutcome.Unexpected, "swap -> unexpected");
    Check(CheckStep(src, dst, new Stack(1, 0, 0, false, false, 0), dst, 999) == StepOutcome.Unexpected, "src vanished but dst unchanged -> unexpected");
    Check(CheckStep(src, dst, new Stack(1, 0, 0, false, false, 0), dst with { Quantity = 455 }, 999) == StepOutcome.Expected, "merge -> expected");
    Check(CheckStep(src, S(7, Voucher + 1, 356, container: 3), src, S(7, Voucher + 1, 356, container: 3), 999) == StepOutcome.Pending, "pending regardless of ids");
    Check(CheckStep(S(0, Voucher, 600), S(1, Voucher, 500), S(0, Voucher, 999), S(1, Voucher, 101), 999) == StepOutcome.Unexpected, "wrong direction -> unexpected");
    Check(CheckStep(S(0, Voucher, 600), S(1, Voucher, 500), S(0, Voucher, 101), S(1, Voucher, 999), 999) == StepOutcome.Expected, "overflow merge -> expected");
}

// 交易前後差：只收持有變少的鍵。
{
    var baseline = new Dictionary<(uint, bool), long> { [(Voucher, false)] = 2354, [(Potion, false)] = 5, [(Potion, true)] = 3 };
    var current = new Dictionary<(uint, bool), long> { [(Voucher, false)] = 1454, [(Potion, false)] = 6, [(Gear, false)] = 1 };
    var into = new HashSet<(uint, bool)>();
    CollectDecreased(baseline, current, into);
    Check(into.SetEquals(new[] { (Voucher, false), (Potion, true) }), "decreased (and vanished) keys only");
    CollectDecreased(baseline, baseline, into);
    Check(into.Count == 2, "no change adds nothing");
}

// 商店所需道具版面自我校驗。
{
    var own = new Dictionary<uint, long> { [Voucher] = 2354, [Potion] = 0 };
    long Own(uint id) => own.GetValueOrDefault(id);
    bool Stackable(uint id) => Max(id) > 1;
    var into = new HashSet<uint>();
    Check(CheckCostLayout([(Voucher, 2354), (0, 0), (1, 50000), (Potion, 0), (Gear, 7)], Own, Stackable, into, out _) == CostLayoutCheck.Ok
          && into.SetEquals(new[] { Voucher }), "ok: gil/empty/non-stackable ignored, held>0 added");
    into.Clear();
    Check(CheckCostLayout([(Voucher, 2354), (Potion, 4)], Own, Stackable, into, out var mm) == CostLayoutCheck.Mismatch
          && into.Count == 0 && mm == (Potion, 4u, 0L), "one mismatch -> distrust all");
    Check(CheckCostLayout([(0, 0), (1, 9), (Gear, 1)], Own, Stackable, into, out _) == CostLayoutCheck.NoEntries && into.Count == 0, "nothing checkable");
    Check(CheckCostLayout([], Own, Stackable, into, out _) == CostLayoutCheck.NoEntries, "empty");
}

Console.WriteLine($"BARTER_STACK_MERGE_PROBE_OK checks={checks}");
