namespace TextAdvance.Executors;

/// <summary>
/// 自動填充請求在道具選單（ContextIconMenu）挑哪一項的純規則：不碰遊戲記憶體，離線探針驗。
/// 契約：選單是一疊一項、順序不保證 HQ 在前；不指定品質或只有一項＝第 0 項（照舊）；
/// 指定 NQ／HQ＝第一個品質相符的項，都不相符＝第 0 項；有任何一項讀不出品質＝不選（回 null），
/// 交出不可逆，寧可留給使用者自己選。
/// </summary>
internal static class RequestFillRules
{
    /// <param name="wantHq">null＝不指定品質。</param>
    /// <param name="entryCount">選單項數。</param>
    /// <param name="isHqAt">第 i 項是不是 HQ；null＝讀不出來。只在需要時才呼叫。</param>
    public static int? PickEntry(bool? wantHq, int entryCount, Func<int, bool?> isHqAt)
    {
        if (wantHq == null || entryCount <= 1) return 0;
        int? match = null;
        for (var i = 0; i < entryCount; i++)
        {
            var hq = isHqAt(i);
            if (hq == null) return null;
            if (match == null && hq == wantHq) match = i;
        }
        return match ?? 0;
    }

    /// <summary>選單第 i 項打包的 (背包種類&lt;&lt;16)|格 拆開。</summary>
    public static (int Container, int Slot) Unpack(uint packed) => ((int)(packed >> 16), (int)(packed & 0xFFFF));

    /// <summary>只認背包 1～4 與兵裝庫；其他種類不去讀（沒有實機樣本）。</summary>
    public static bool IsReadableContainer(int container)
        => container is >= 0 and <= 3 or >= 3200 and <= 3209 or 3300 or 3400 or 3500;
}
