using ECommons.SplatoonAPI;

namespace TextAdvance
{
    public unsafe class SplatoonHandler
    {
        public static class Markers
        {
            public static readonly uint[] MSQ = [71201, 71202, 71203, 71204, 71205, 70983];
            public static readonly uint[] ImportantSideProgress = [71343, 71344, 71345];
            public static readonly uint[] ImportantSideInitiate = [71341, 71342];
            public static readonly uint[] SideProgress = [71223, 71225, 71224];
            public static readonly uint[] SideInitiate = [];
            // 「指定地点」是簡中用字;台服(TC)的 EObjName 是「指定地點」(点/點)。少了這個字,
            // ExecAutoInteract/EntityOverlay/Utils 在 DataId 不中時的後備判定在台服恆為 false。
            public static readonly string[] EventObjNameWhitelist = ["Destination", "指定地点", "指定地點", "Zielort"];
            public static readonly uint[] EventObjWhitelist = [2010816, 2011073, 2011072, 2011071];

            public static class Map
            {
                public static readonly uint[] MSQ = [71001, 71002, 71003, 71005, 70961, 70963];
                public static readonly uint[] MSQXZ = [60490, 60494];
                public static readonly uint[] ImportantSideProgress = [70995, 71025, 71143, 71145];
            }
        }

        // 池子：第 i 個排進來的座標每幀都用 Elements[i]，大小＝同一幀最多畫幾個。
        // Applied[i]＝上次寫進 Elements[i] 的座標與設定版本，值沒變就不再走反射寫入。
        internal List<Element> Elements = [];
        private readonly List<(Vector3 Pos, int SettingsVersion)> Applied = [];
        private readonly Queue<Vector3> Queued = new();
        private (float Thicc, uint Color, bool Tether) Settings;
        private int SettingsVersion;

        internal SplatoonHandler()
        {
            Splatoon.SetOnConnect(this.OnConnect);
        }

        private void OnConnect() => this.Reset();

        internal void Reset()
        {
            this.Elements.Clear();
            this.Applied.Clear();
        }

        /// <summary>Draw 端排入這一幀要畫連線的座標；實際寫入元素在 <see cref="DisplayQueued"/>。</summary>
        public void Enqueue(Vector3 pos) => this.Queued.Enqueue(pos);

        /// <summary>每幀在 Framework.Update 呼叫一次：排乾佇列，用池子裡的元素交給 Splatoon 顯示這一幀。</summary>
        /// <remarks>
        /// 寫入與 InjectElement 都在 Update 做，不在 Draw：Splatoon 在它自己的 Update 讀完就清，
        /// 不論兩個 Update 誰先跑，下一次改寫同一個元素都在 Splatoon 讀完之後。
        /// 沒排進來的元素不會交出去，Splatoon 也就不會畫（DisplayOnce 只顯示一幀）。
        /// </remarks>
        internal void DisplayQueued()
        {
            if (!Splatoon.IsConnected())
            {
                this.Queued.Clear();
                return;
            }
            if (this.Queued.Count == 0) return;
            this.RefreshSettings();
            var used = 0;
            while (this.Queued.TryDequeue(out var pos))
            {
                Splatoon.DisplayOnce(this.GetFreeElement(used++, pos));
            }
        }

        private Element GetFreeElement(int index, Vector3 pos)
        {
            // 失效（Splatoon 重載後沒收到 OnConnect）的元素就地換新，否則那一格會永遠畫不出來。
            if (index == this.Elements.Count || !this.Elements[index].IsValid())
            {
                var created = new Element(ElementType.CircleAtFixedCoordinates)
                {
                    radius = 0,
                };
                var fresh = (new Vector3(float.NaN), -1);
                if (index == this.Elements.Count)
                {
                    this.Elements.Add(created);
                    this.Applied.Add(fresh);
                }
                else
                {
                    this.Elements[index] = created;
                    this.Applied[index] = fresh;
                }
            }
            var ret = this.Elements[index];
            var applied = this.Applied[index];
            if (applied.SettingsVersion != this.SettingsVersion)
            {
                this.ApplySettings(ret);
                applied.SettingsVersion = this.SettingsVersion;
            }
            if (applied.Pos != pos)
            {
                ret.SetRefCoord(pos);
                applied.Pos = pos;
            }
            this.Applied[index] = applied;
            return ret;
        }

        // 每幀讀一次設定，變了才換版本：重用的元素在下一次用到時重寫，改設定立即生效。
        private void RefreshSettings()
        {
            var now = (C.GetQTAQuestThickness(), C.GetQTAQuestColor().ToUint(), C.GetQTAQuestTether());
            if (now != this.Settings)
            {
                this.Settings = now;
                this.SettingsVersion++;
            }
        }

        private void ApplySettings(Element e)
        {
            e.thicc = this.Settings.Thicc;
            e.color = this.Settings.Color;
            e.tether = this.Settings.Tether;
        }

    }
}
