namespace TextAdvance.Navmesh;

/// <summary>
/// <c>MoveManager.WaitUntilArrival</c> 的卡住判斷純規則：不碰遊戲與 IPC，離線探針驗。
/// 契約：在算路不算卡住；在走但角色 500 ms 沒動＝卡住；沒在走也沒在算、角色 3 秒沒動＝閒置卡住
///（閒置時角色在動＝使用者手動在走，讓位、等他停手再接）。
/// 重排共用 Unstucks 的時間戳：在走卡住數最近 10 秒、閒置卡住數最近 60 秒，滿 5 次就放棄。
/// </summary>
internal static class ArrivalStuckRules
{
    public enum Phase { Running, Computing, Idle }

    public enum Verdict { Wait, Requeue, GiveUp }

    public const long RunningStuckMs = 500;
    public const long IdleStuckMs = 3000;
    public const long RunningRetryWindowMs = 10_000;
    // 閒置重排之間至少隔 3 秒，10 秒窗口永遠數不到 5 次；窗口拉長才會真的放棄。
    public const long IdleRetryWindowMs = 60_000;
    public const int MaxRetries = 5;
    public const float MovedThreshold = 0.5f;

    public static Phase Classify(bool running, bool computing)
        => running ? Phase.Running : computing ? Phase.Computing : Phase.Idle;

    /// <summary>這一幀要不要把「最後有進展」刷新成現在：在算路一律刷新，其餘只有角色真的動了才刷新。</summary>
    public static bool RefreshProgress(Phase phase, bool moved) => phase == Phase.Computing || moved;

    public static Verdict Decide(Phase phase, long now, long lastProgressAt, IEnumerable<long> retryTimes, out int recentRetries)
    {
        recentRetries = 0;
        if (phase == Phase.Computing) return Verdict.Wait;
        var stuckAfter = phase == Phase.Idle ? IdleStuckMs : RunningStuckMs;
        if (now - lastProgressAt <= stuckAfter) return Verdict.Wait;
        var window = phase == Phase.Idle ? IdleRetryWindowMs : RunningRetryWindowMs;
        recentRetries = retryTimes.Count(x => now - x < window);
        return recentRetries < MaxRetries ? Verdict.Requeue : Verdict.GiveUp;
    }
}
