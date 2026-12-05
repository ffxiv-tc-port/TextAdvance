using Dalamud.Game.Command;
using Dalamud.Game.Gui.Toast;
using ECommons.Automation;
using ECommons.Automation.LegacyTaskManager;
using ECommons.ChatMethods;
using ECommons.Configuration;
using ECommons.Events;
using ECommons.EzEventManager;
using ECommons.EzIpcManager;
using ECommons.SimpleGui;
using ECommons.Singletons;
using ECommons.SplatoonAPI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using TextAdvance.Executors;
using TextAdvance.Helpers;
using TextAdvance.Navmesh;
using TextAdvance.Services;

namespace TextAdvance;

public unsafe class TextAdvance : IDalamudPlugin
{
    public static Config C => P.Config;

    internal bool InCutscene = false;
    internal bool WasInCutscene = false;
    internal bool Enabled = false;
    /// <summary>
    /// <c>IsEnabled(pure: true)</c> 的每幀快照,由 <see cref="Tick"/>(framework 執行緒)寫入,
    /// 供 IPC 端點 <c>IsEnabled</c> 在<b>呼叫端的執行緒</b>上讀取。
    /// <br/><br/>
    /// 🔴 存在的理由:<see cref="IsEnabled"/> 會走到 <see cref="IsEnableButtonHeld"/>,那裡讀
    /// <c>ImGui.GetIO()</c> 與 <c>CSFramework.Instance()-&gt;WindowInactive</c>,兩者都不能從
    /// 別的執行緒碰。<c>volatile</c> 保證讀到的是最近一次寫入的值(bool 的讀寫本身就是原子的),不需要鎖。
    /// </summary>
    internal volatile bool IsEnabledPureSnapshot = false;
    /// <summary>
    /// IPC 端點 <c>TextAdvance.IsBusy</c> 的每幀快照,由 <see cref="Tick"/>(framework 執行緒)寫入,
    /// 供該端點在<b>呼叫端的執行緒</b>上讀取。
    /// <br/><br/>
    /// 🔴 存在的理由:<c>S.EntityOverlay.TaskManager.IsBusy</c> 問的是 ECommons
    /// <c>TaskManager</c> 的兩個裸 <c>List&lt;T&gt;</c>,framework 執行緒每幀在增刪它們。
    /// <c>volatile</c> 只是保證讀到的是最近一次寫入的值(bool 的讀寫本身就是原子的),不需要鎖。
    /// </summary>
    internal volatile bool IsBusySnapshot = false;
    private bool CanPressEsc = false;
    //static string[] HandOverStr = { "Hand Over" };
    private Config Config;
    private bool LoggedIn = false;
    internal static TextAdvance P;
    internal Dictionary<uint, string> TerritoryNames = [];

    internal const string BlockListNamespace = "TextAdvance.StopRequests";
    internal HashSet<string> BlockList;
    internal TaskManager TaskManager;
    internal SplatoonHandler SplatoonHandler;
    public NavmeshManager NavmeshManager;
    public Queue<Element> QueuedSplatoonElements = [];

    public string Name => "TextAdvance";

    public void Dispose()
    {
        Svc.Commands.RemoveHandler("/at");
        Safe(ExecSkipTalk.Shutdown);
        Safe(ExecPickReward.Shutdown);
        Safe(ExecUseEventItem.Shutdown);
        Safe(AddonPressGuard.ForceTeardown);
        Safe(EzIpcFailureLog.Disable);
        Safe(this.StopOwnMoveOnUnload);
        ECommonsMain.Dispose();
        P = null;
    }

    // 卸載時只停自己的移動（UNLOAD-OWNMOVE）：佇列忙＝路徑是自己送的（MoveManager.OwnsPath 的契約），
    // 佇列空就不碰 vnavmesh、不停別人的路徑。必須在 ECommonsMain.Dispose 收掉 EzIPC 之前。
    private void StopOwnMoveOnUnload()
    {
        if (this.NavmeshManager == null || S.EntityOverlay?.TaskManager == null || S.MoveManager == null) return;
        if (!S.MoveManager.OwnsPath()) return;
        S.EntityOverlay.TaskManager.Abort();
        this.NavmeshManager.Stop();
        PluginLog.Information("[TextAdvance] 卸載時自己的移動還在進行，已停下自己送出的 vnavmesh 路徑");
    }

    public TextAdvance(IDalamudPluginInterface pluginInterface)
    {
        P = this;
        ECommonsMain.Init(pluginInterface, this, Module.SplatoonAPI);
        // 讓「呼叫了對方沒有的 IPC 方法」不再完全靜默。
        // ⚠️ 必須走 Svc.Log（EzIpcFailureLog）：InternalLog 只進 ECommons 的 1000 筆環形緩衝區，
        //    不會進記錄檔，只有開 ECommons 的除錯分頁才看得到。
        EzIpcFailureLog.Enable();
        Localization.Init(pluginInterface.UiLanguage is "tw" or "zh" or "zh-Hant" or "zh-Hans"
            ? "ChineseTraditional"
            : "English");
        new TickScheduler(delegate
        {
            EzConfig.Migrate<Config>();
            this.Config = EzConfig.Init<Config>();
            new EzFrameworkUpdate(this.Tick);
            new EzLogout(this.Logout);
            ProperOnLogin.RegisterAvailable(this.Login);
            this.SplatoonHandler = new();
            Svc.Commands.AddHandler("/at", new CommandInfo(this.HandleCommand)
            {
                ShowInHelp = true,
                // 原始字串不處理跳脫序列:第一行結尾要用真正的換行,寫字面的反斜線 n 會原樣印出來。
                HelpMessage = """
                toggles TextAdvance plugin.
                /at y|yes|e|enable - turns on TextAdvance.
                /at n|no|d|disable - turns off TextAdvance.
                /at c|config|s|settings - opens TextAdvance settings.
                /at g - toggles visual quest target markers
                /at mtq - move to the first available quest location, if present (requires navmesh integration to be enabled)
                /at mtqstop - cancel all pending movement tasks
                /at mtf - move to flag
                """.Loc()
            });
            if (Svc.ClientState.IsLoggedIn)
            {
                this.LoggedIn = true;
            }

            this.TerritoryNames = Svc.Data.GetExcelSheet<TerritoryType>().Where(x => x.PlaceName.ValueNullable?.Name.ToString().Length > 0)
            .ToDictionary(
                x => x.RowId,
                x => $"{x.RowId} | {x.PlaceName.ValueNullable?.Name}{(x.ContentFinderCondition.ValueNullable?.Name.ToString().Length > 0 ? $" ({x.ContentFinderCondition.ValueNullable?.Name})" : string.Empty)}");
            this.BlockList = Svc.PluginInterface.GetOrCreateData<HashSet<string>>(BlockListNamespace, () => []);
            this.BlockList.Clear();
            AutoCutsceneSkipper.Init(this.CutsceneSkipHandler);
            this.TaskManager = new()
            {
                AbortOnTimeout = true,
            };
            new EzTerritoryChanged(this.ClientState_TerritoryChanged);
            ExecSkipTalk.Init();
            ExecPickReward.Init();
            ExecUseEventItem.Init();
            this.NavmeshManager = new();
            SingletonServiceManager.Initialize(typeof(ServiceManager));
        });
    }

    private void ClientState_TerritoryChanged(ushort obj)
    {
        this.SplatoonHandler.Reset();
        ExecAutoInteract.InteractedObjects.Clear();
    }

    private bool CutsceneSkipHandler(nint ptr)
    {
        if (Svc.ClientState.TerritoryType.EqualsAny<ushort>(670))
        {
            if (TryGetAddonByName<AtkUnitBase>("FadeMiddle", out var addon) && addon->IsVisible) return false;
        }
        return !P.Locked && (!P.IsDisableButtonHeld() || !P.IsEnabled()) && P.IsEnabled() && C.GetEnableCutsceneEsc();
    }

    private void Logout()
    {
        this.SplatoonHandler.Reset();
        if (!this.Config.DontAutoDisable)
        {
            this.Enabled = false;
        }
    }

    private void Login()
    {
        this.SplatoonHandler.Reset();
        this.LoggedIn = true;
    }

    private void HandleCommand(string command, string arguments)
    {
        if (arguments == "test")
        {
            try
            {
                //getRefValue((int)VirtualKey.ESCAPE) = 3;
            }
            catch (Exception e)
            {
                PluginLog.Error($"{e.Message}\n{e.StackTrace ?? ""}");
            }
            return;
        }
        else if (arguments.EqualsIgnoreCaseAny("s", "settings", "c", "config"))
        {
            EzConfigGui.Open();
        }
        else if (arguments.EqualsIgnoreCaseAny("g", "gui"))
        {
            this.Config.QTIEnabled = !this.Config.QTIEnabled;
            if (this.Config.QTIEnabled)
            {
                Notify.Info($"Quest target indicators enabled");
            }
            else
            {
                Notify.Info($"Quest target indicators disabled");
            }
        }
        else if (arguments.EqualsIgnoreCaseAny("mtq"))
        {
            S.MoveManager.MoveToQuest();
        }
        else if (arguments.EqualsIgnoreCaseAny("mtf"))
        {
            S.MoveManager.MoveToFlag();
        }
        else if (arguments.EqualsIgnoreCaseAny("mtqstop"))
        {
            S.MoveManager.StopOwnMove();
        }
        else if (arguments.EqualsIgnoreCase("desc"))
        {
            // 除錯用（複製目標描述）。刻意不叫 "d"：那是說明文字寫的停用縮寫。
            if (Svc.Targets.Target != null) Copy(new ObjectDescriptor(Svc.Targets.Target, true).AsCtorString());
        }
        else
        {
            this.Enabled = arguments.EqualsIgnoreCaseAny("enable", "e", "yes", "y") || (!arguments.EqualsIgnoreCaseAny("disable", "d", "no", "n") && !this.Enabled);
            if (!C.NotifyDisableManualState)
            {
                Svc.Toasts.ShowQuest("Auto advance " + (this.Enabled ? "globally enabled" : "disabled (except custom territories)"),
                    new QuestToastOptions() { PlaySound = true, DisplayCheckmark = true });
            }
        }
    }

    internal bool Locked => this.BlockList.Count != 0;

    internal bool IsEnabled(bool pure = false)
    {
        return (this.Enabled || S.IPCProvider.IsInExternalControl() || this.IsTerritoryEnabled() || this.IsEnableButtonHeld()) && (!this.Locked || pure);
    }

    internal bool IsTerritoryEnabled()
    {
        if (S.IPCProvider.IsInExternalControl())
        {
            return false;
        }
        return C.TerritoryConditions.TryGetValue(Svc.ClientState.TerritoryType, out var cfg) && cfg.IsEnabled();
    }

    private void Tick()
    {
        try
        {
            // 按壓守衛的輪詢解除點:放最前面、不受任何開關限制(理由見 AddonPressGuard.Tick)。
            AddonPressGuard.Tick();
            // 從別的執行緒打進來的 IPC 端點工作,照先進先出在這裡排乾(見 IPCProvider.RunOnFramework)。
            // 放在 Stage 判斷之前:同一格排進來的 Stop / EnqueueMove* 才會在這一格就生效。
            IPCProvider.DrainPendingWork();
            // IPC 端點 IsEnabled 讀的每幀快照。單獨包 try 的理由:這裡是每幀無條件呼叫(Locked 時也會走到 IsEnabled),
            // 不能讓它變成一條「Tick 整個中斷」的路徑 —— 快照拿不到就維持上一幀的值,其餘邏輯照跑。
            try
            {
                this.IsEnabledPureSnapshot = this.IsEnabled(true);
            }
            catch (Exception e)
            {
                PluginLog.Debug($"IsEnabled 快照更新失敗,沿用上一幀的值:{e.Message}");
            }
            // IPC 端點 IsBusy 讀的每幀快照。放在 DrainPendingWork 之後:同一格排進來的
            // Stop / EnqueueMove* 已經生效,快照反映的是這一格結束時的佇列狀態。
            this.IsBusySnapshot = IPCProvider.IsBusyCore();
            while (QueuedSplatoonElements.TryDequeue(out var element))
            {
                if (Splatoon.IsConnected() && element.IsValid())
                {
                    Splatoon.DisplayOnce(element);
                }
            }
            ExecSkipTalk.IsEnabled = false;
            ExecPickReward.IsEnabled = false;
            ExecAutoSnipe.IsEnabled = false;
            if (this.LoggedIn && Svc.Objects.LocalPlayer != null)
            {
                this.LoggedIn = false;
                if (this.Config.AutoEnableNames.Contains(Svc.Objects.LocalPlayer.Name.ToString() + "@" + Svc.Objects.LocalPlayer.HomeWorld.ValueNullable?.Name.ToString()))
                {
                    this.Enabled = true;
                    if (!C.NotifyDisableOnLogin)
                    {
                        Notify.Success("Auto text advance has been automatically enabled on this character");
                    }
                }
            }
            this.InCutscene = Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent]
                || Svc.Condition[ConditionFlag.WatchingCutscene78];
            // 不綁主開關；Locked 與按住暫時停用鍵在裡面判。
            ExecBarterStackMerge.Tick();
            // Request 收掉的重置不受下面的閘門影響，暫停或停用期間收掉的窗也會歸零。
            if (!TryGetAddonByName<AtkUnitBase>("Request", out var request) || !IsAddonReady(request))
            {
                ExecRequestFill.ResetWindow();
                ExecRequestComplete.ResetWindow();
            }
            if (!this.Locked)
            {
                if (!this.IsDisableButtonHeld() || !this.IsEnabled())
                {
                    if (this.IsEnabled())
                    {
                        if (this.Config.GetEnableCutsceneSkipConfirm() && this.InCutscene)
                        {
                            ExecConfirmCutsceneSkip.Tick();
                        }
                        if (this.Config.GetEnableAutoInteract()) ExecAutoInteract.Tick();
                    }
                    if (this.IsEnabled() &&
                        (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] ||
                        Svc.Condition[ConditionFlag.Occupied33] ||
                        Svc.Condition[ConditionFlag.OccupiedInEvent] ||
                        Svc.Condition[ConditionFlag.Occupied30] ||
                        Svc.Condition[ConditionFlag.Occupied38] ||
                        Svc.Condition[ConditionFlag.Occupied39] ||
                        Svc.Condition[ConditionFlag.OccupiedSummoningBell] ||
                        Svc.Condition[ConditionFlag.WatchingCutscene] ||
                        Svc.Condition[ConditionFlag.Mounting71] ||
                        Svc.Condition[ConditionFlag.CarryingObject] ||
                        Svc.Condition[ConditionFlag.CarryingItem] ||
                        this.InCutscene))
                    {
                        if (this.Config.GetEnableTalkSkip()) ExecSkipTalk.IsEnabled = true;
                        if (this.Config.GetEnableQuestComplete()) ExecQuestComplete.Tick();
                        if (this.Config.GetEnableQuestAccept()) ExecQuestAccept.Tick();
                        if (this.Config.GetEnableRequestHandin()) ExecRequestComplete.Tick();
                        if (this.Config.GetEnableRequestFill()) ExecRequestFill.Tick();
                        if (this.Config.GetEnableRewardPick()) ExecPickReward.IsEnabled = true;
                    }
                }
            }
            this.WasInCutscene = this.InCutscene;
        }
        catch (NullReferenceException e)
        {
            // 照上游：NullReferenceException 不上聊天欄（登入、轉區途中常見）。
            this.ReportTickException(e, toChat: false);
        }
        catch (Exception e)
        {
            this.ReportTickException(e, toChat: true);
        }
    }

    private readonly Dictionary<string, long> TickExceptionLoggedAt = [];
    private readonly HashSet<string> TickExceptionChatted = [];

    /// <summary>
    /// Tick 的例外每幀都可能重複：同一處（型別＋擲出的方法）10 秒寫一行 Information，聊天欄每處只提示一次。
    /// 鍵只含型別與方法名，不含訊息，字典大小以程式碼位置為上限。
    /// </summary>
    private void ReportTickException(Exception e, bool toChat)
    {
        var key = $"{e.GetType().FullName}@{e.TargetSite?.DeclaringType?.FullName}.{e.TargetSite?.Name}";
        var now = Environment.TickCount64;
        if (!this.TickExceptionLoggedAt.TryGetValue(key, out var last) || now - last >= 10_000)
        {
            this.TickExceptionLoggedAt[key] = now;
            PluginLog.Information($"[TextAdvance] Tick 擲例外（同一處 10 秒只記一行）：{e}");
        }
        if (toChat && this.TickExceptionChatted.Add(key))
        {
            ChatPrinter.Orange($"[TextAdvance] {"An error occurred (??); details were written to the log. This error will not be shown in chat again.".Loc(e.GetType().Name)}");
        }
    }

    internal bool IsDisableButtonHeld()
    {
        if (this.Config.TempDisableButton == Button.ALT && ImGui.GetIO().KeyAlt) return !CSFramework.Instance()->WindowInactive;
        if (this.Config.TempDisableButton == Button.CTRL && ImGui.GetIO().KeyCtrl) return !CSFramework.Instance()->WindowInactive;
        if (this.Config.TempDisableButton == Button.SHIFT && ImGui.GetIO().KeyShift) return !CSFramework.Instance()->WindowInactive;
        return false;
    }

    private bool IsEnableButtonHeld()
    {
        if (this.Config.TempEnableButton == Button.ALT && ImGui.GetIO().KeyAlt) return !CSFramework.Instance()->WindowInactive;
        if (this.Config.TempEnableButton == Button.CTRL && ImGui.GetIO().KeyCtrl) return !CSFramework.Instance()->WindowInactive;
        if (this.Config.TempEnableButton == Button.SHIFT && ImGui.GetIO().KeyShift) return !CSFramework.Instance()->WindowInactive;
        return false;
    }
}
