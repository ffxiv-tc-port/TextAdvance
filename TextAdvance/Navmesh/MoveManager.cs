using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.Automation;
using ECommons.ChatMethods;
using ECommons.CircularBuffers;
using ECommons.GameFunctions;
using ECommons.GameHelpers;
using ECommons.MathHelpers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using System.Linq;
using UIColor = ECommons.ChatMethods.UIColor;

namespace TextAdvance.Navmesh;
public unsafe class MoveManager
{
    private MoveManager() { }

    private void Log(string message)
    {
        PluginLog.Debug($"[MoveManager] {message}");
        if (C.NavStatusChat)
        {
            ChatPrinter.PrintColored(UIColor.WarmSeaBlue, $"[TextAdvance] {message}");
        }
    }

    public void MoveToFlag()
    {
        if (!Player.Available) return;

        // AgentMap.Instance() 是 CS 的 [Agent] 產生器版本,UIModule 尚未建立、代理人尚未配置時合法回 null;
        // 解參考 null 是攔不到的 AccessViolation。Player.Available 只證明本地玩家物件在,不保證代理人模組已經建好。
        // 取一次本地指標、判空後在同一次呼叫內重用,不跨幀保存。
        var agentMap = AgentMap.Instance();
        if (agentMap == null)
        {
            DuoLog.Warning($"Flag is not set");
            return;
        }
        if (agentMap->FlagMarkerCount == 0)
        {
            DuoLog.Warning($"Flag is not set");
            return;
        }
        if (agentMap->FlagMapMarkers[0].TerritoryId != Svc.ClientState.TerritoryType)
        {
            DuoLog.Warning($"Flag is in different zone than current");
            return;
        }
        // 網格沒好時下面的查詢全回 null，會白打滿 8,000 次 IPC 才失敗；先問一次。
        if (!P.NavmeshManager.IsReady())
        {
            DuoLog.Error("Cannot move to the flag: vnavmesh is not loaded or its navmesh is not ready yet.".Loc());
            return;
        }
        var m = agentMap->FlagMapMarkers[0];
        var pos = P.NavmeshManager.PointOnFloor(new(m.XFloat, 1024, m.YFloat), false, 5);
        var iterations = 0;
        if (pos == null)
        {
            for (var extent = 0; extent < 100; extent += 5)
            {
                for (var i = 0; i < 1000; i += 5)
                {
                    iterations++;
                    pos ??= P.NavmeshManager.NearestPoint(new(m.XFloat, Player.Object.Position.Y + i, m.YFloat), extent, 5);
                    pos ??= P.NavmeshManager.NearestPoint(new(m.XFloat, Player.Object.Position.Y - i, m.YFloat), extent, 5);
                    if (pos != null) break;
                }
            }
        }
        if (pos == null)
        {
            DuoLog.Error($"Failed to move to flag");
            return;
        }
        this.EnqueueMoveAndInteract(new(pos.Value, 0, true), 3f);
        this.Log($"Nav to flag {pos.Value:F1}, {iterations} corrections");
    }

    public void MoveTo2DPoint(MoveData data, float distance)
    {
        if (!P.NavmeshManager.IsReady())
        {
            DuoLog.Error("Cannot move to the requested point: vnavmesh is not loaded or its navmesh is not ready yet.".Loc());
            return;
        }
        var pos = P.NavmeshManager.PointOnFloor(new(data.Position.X, 1024, data.Position.Z), false, 5);
        var iterations = 0;
        if (pos == null)
        {
            for (var extent = 0; extent < 100; extent += 5)
            {
                for (var i = 0; i < 1000; i += 5)
                {
                    iterations++;
                    pos ??= P.NavmeshManager.NearestPoint(new(data.Position.X, Player.Object.Position.Y + i, data.Position.Z), extent, 5);
                    pos ??= P.NavmeshManager.NearestPoint(new(data.Position.X, Player.Object.Position.Y - i, data.Position.Z), extent, 5);
                    if (pos != null) break;
                }
            }
        }
        if (pos == null)
        {
            DuoLog.Error($"Failed to move to 2d point");
            return;
        }
        data.Position = pos.Value;
        this.EnqueueMoveAndInteract(data, distance);
        this.Log($"Nav to 2d point {pos.Value:F1}, {iterations} corrections, distance={distance:F1}");
    }
    public void MoveTo3DPoint(MoveData data, float distance)
    {
        this.EnqueueMoveAndInteract(data, distance);
        this.Log($"Nav to 3d point {data.Position:F1}, distance={distance:F1}");
    }

    public void MoveToQuest()
    {
        if (!Player.Available) return;
        //S.EntityOverlay.AutoFrame = CSFramework.Instance()->FrameCounter + 1;
        if (EzThrottler.Throttle("WarnMTQ", int.MaxValue))
        {
            //ChatPrinter.Red($"[TextAdvance] MoveToQuest function may not work correctly until complete Dalamud update");
        }
        var obj = this.GetNearestMTQObject();
        if (obj != null)
        {
            this.EnqueueMoveAndInteract(new(obj.Position, obj.BaseId, false), 3f);
            this.Log($"Precise nav: {obj.Name}/{obj.BaseId:X8}");
        }
        else
        {
            Utils.GetEligibleMapMarkerLocationsAsync(Callback);
            void Callback(List<Vector3> markers)
            {
                if (!Player.Available) return;
                if (markers.Count > 0)
                {
                    var marker = markers.OrderBy(x => Vector3.Distance(x, Player.Object.Position)).First();
                    this.EnqueueMoveAndInteract(new(marker, 0, false), 3f);
                    this.Log($"Non-precise nav: {marker:F1}");
                }
            }
        }
    }

    private IGameObject GetNearestMTQObject(Vector3? reference = null, float? maxDistance = null)
    {
        if (!Player.Available) return null;
        if (!(C.Navmesh && P.NavmeshManager.IsReady())) return null;
        reference ??= Player.Object.Position;
        foreach (var x in Svc.Objects.OrderBy(z => Vector3.Distance(reference.Value, z.Position)))
        {
            if (maxDistance != null && Vector3.Distance(reference.Value, x.Position) > maxDistance) continue;
            if (x.IsMTQ()) return x;
        }
        return null;
    }

    /// <summary>自己的移動一律排在 EntityOverlay.TaskManager 裡：佇列忙＝目前的 vnavmesh 路徑是自己發起的。只能在框架執行緒呼叫。</summary>
    internal bool OwnsPath() => S.EntityOverlay.TaskManager.IsBusy;

    /// <summary>
    /// 停止入口（<c>/at mtqstop</c>、進度條右鍵、IPC <c>Stop</c>）共用：清佇列前先記下路徑是不是自己的，是才停 vnavmesh。
    /// 刻意不看 <c>C.Navmesh</c>：移動入口也不看它，看了會讓沒勾導航時送出的路徑停不下來。只能在框架執行緒呼叫。
    /// </summary>
    internal void StopOwnMove()
    {
        var owns = this.OwnsPath();
        S.EntityOverlay.TaskManager.Abort();
        if (owns) P.NavmeshManager.Stop();
    }

    public void EnqueueMoveAndInteract(MoveData data, float distance)
    {
        this.SpecialAdjust(data);
        P.NavmeshManager.Stop();
        S.EntityOverlay.TaskManager.Abort();
        /*if (Svc.Condition[ConditionFlag.InFlight])
        {
            Svc.Toasts.ShowError("[TextAdvance] Flying pathfinding is not supported");
            return;
        }*/
        if (data.Mount ?? Vector3.Distance(data.Position, Player.Object.Position) > 20f)
        {
            S.EntityOverlay.TaskManager.Enqueue(this.MountIfCan);
        }
        if (data.Fly != false) S.EntityOverlay.TaskManager.Enqueue(this.FlyIfCan);
        S.EntityOverlay.TaskManager.Enqueue(() => this.MoveToPosition(data, distance));
        S.EntityOverlay.TaskManager.Enqueue(() => this.WaitUntilArrival(data, distance), 10 * 60 * 1000);
        S.EntityOverlay.TaskManager.Enqueue(P.NavmeshManager.Stop);
        if (C.NavmeshAutoInteract && !data.NoInteract)
        {
            S.EntityOverlay.TaskManager.Enqueue(() =>
            {
                var obj = data.GetIGameObject();
                if (obj != null)
                {
                    S.EntityOverlay.TaskManager.Insert(() => this.InteractWithDataID(obj.BaseId));
                }
            });
        }
    }

    public bool? FlyIfCan()
    {
        if (Utils.CanFly())
        {
            if (Svc.Condition[ConditionFlag.InFlight])
            {
                return true;
            }
            else
            {
                if (Svc.Condition[ConditionFlag.Jumping])
                {
                    // 起飛的動作是「跳躍中再按一次跳躍」:Jumping 時只重設節流、不送指令的話,等於把起飛的那一按吃掉。
                    // GeneralAction #2 台服=「跳躍」,名稱從表讀,不是寫死的字串;
                    // rethrottle 已把 500ms 窗重設,所以下面那個 Throttle 這幀必為 false,不會連送兩次。
                    EzThrottler.Throttle("Jump", 500, true);
                    Chat.Instance.ExecuteCommand($"/generalaction \"{Utils.GetGeneralActionName(2)}\"");
                }
                if (EzThrottler.Throttle("Jump"))
                {
                    Chat.Instance.ExecuteCommand($"/generalaction \"{Utils.GetGeneralActionName(2)}\"");
                }
            }
        }
        else
        {
            return true;
        }
        return false;
    }

    public bool? MountIfCan()
    {
        if (Svc.Condition[ConditionFlag.Mounted])
        {
            return true;
        }
        if (C.Mount == -1) return true;
        if (Svc.Condition[ConditionFlag.MountOrOrnamentTransition] || Svc.Condition[ConditionFlag.Casting])
        {
            EzThrottler.Throttle("CheckMount", 2000, true);
        }
        if (!EzThrottler.Check("CheckMount")) return false;
        if (ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, 9) == 0)
        {
            var mount = C.Mount;
            // C.Mount 是設定檔回讀的值，可能是負數或表外的 id。IsMountUnlocked 是原生呼叫，
            // 對表外 id 的行為沒有驗證過（解鎖旗標是位元陣列，越界就是越界讀取），
            // 所以先用 Mount 表把 id 驗過再送進去：查不到的一律當成「沒解鎖」，
            // 直接走底下「隨機挑一隻已解鎖的」分支。原生面對的永遠是表內 id。
            if (mount <= 0 || !Svc.Data.GetExcelSheet<Mount>().TryGetRow((uint)mount, out _) || !PlayerState.Instance()->IsMountUnlocked((uint)mount))
            {
                var mounts = Svc.Data.GetExcelSheet<Mount>().Where(x => x.Singular != "" && PlayerState.Instance()->IsMountUnlocked(x.RowId));
                if (mounts.Any())
                {
                    var newMount = (int)mounts.GetRandom().RowId;
                    PluginLog.Warning($"Mount {Utils.GetMountName(mount)} is not unlocked. Randomly selecting {Utils.GetMountName(newMount)}.");
                    mount = newMount;
                }
                else
                {
                    PluginLog.Warning("No unlocked mounts found");
                    return true;
                }
            }
            if (!Player.IsAnimationLocked && EzThrottler.Throttle("SummonMount"))
            {
                Chat.Instance.ExecuteCommand($"/mount \"{Utils.GetMountName(mount)}\"");
            }
        }
        else
        {
            return true;
        }
        return false;
    }

    public void MoveToPosition(MoveData data, float distance)
    {
        var pos = data.Position;
        if (Vector3.Distance(Player.Object.Position, pos) > distance)
        {
            this.LastPositionUpdate = Environment.TickCount64;
            this.LastPosition = Player.Position;
            P.NavmeshManager.PathfindAndMoveTo(pos, Svc.Condition[ConditionFlag.InFlight]);
        }
    }

    internal Vector3 LastPosition = Vector3.Zero;
    internal long LastPositionUpdate = 0;
    internal CircularBuffer<long> Unstucks = new(5);

    public bool? WaitUntilArrival(MoveData data, float distance)
    {
        if (!Player.Available) return null;
        var running = P.NavmeshManager.IsRunning();
        var phase = ArrivalStuckRules.Classify(running, !running && P.NavmeshManager.PathfindInProgress());
        if (ArrivalStuckRules.RefreshProgress(phase, Vector3.Distance(this.LastPosition, Player.Position) > ArrivalStuckRules.MovedThreshold))
        {
            this.LastPositionUpdate = Environment.TickCount64;
            if (phase != ArrivalStuckRules.Phase.Computing) this.LastPosition = Player.Position;
        }
        if (data.Mount != false && C.Mount != -1 && Vector3.Distance(data.Position, Player.Object.Position) > 20f && !Svc.Condition[ConditionFlag.Mounted] && ActionManager.Instance()->GetActionStatus(ActionType.GeneralAction, 9) == 0)
        {
            this.EnqueueMoveAndInteract(data, distance);
            return false;
        }
        if (!data.NoInteract)
        {
            if (data.DataID == 0)
            {
                var obj = this.GetNearestMTQObject();
                if (obj != null)
                {
                    data.Position = obj.Position;
                    data.DataID = obj.BaseId;
                    this.Log($"Correction to MTQ object: {obj.Name}/{obj.BaseId:X8}");
                    this.MoveToPosition(data, distance);
                }
                else
                {
                    if (Vector3.Distance(data.Position, Player.Object.Position) < 30f)
                    {
                        foreach (var x in Svc.Objects.OrderBy(z => Vector3.Distance(data.Position, z.Position)))
                        {
                            // 位元或 EventNpc(3)|EventObj(7)＝EventObj：只認 EventObj 是既有行為，刻意照原式保留、不改成 or。
                            if (Vector3.Distance(data.Position, x.Position) < 100f && x.ObjectKind == (ObjectKind.EventNpc | ObjectKind.EventObj) && x.IsTargetable)
                            {
                                data.Position = x.Position;
                                data.DataID = x.BaseId;
                                this.Log($"Correction to non-MTQ object: {x.Name}/{x.BaseId:X8}");
                                this.MoveToPosition(data, distance);
                                break;
                            }
                        }
                    }
                }
            }
        }
        var pos = data.Position;
        // 已在範圍內時 MoveToPosition 不會送路，重排沒有意義；這一幀底下就會回 true。
        var cnt = 0;
        var verdict = Vector3.Distance(Player.Object.Position, pos) <= distance
            ? ArrivalStuckRules.Verdict.Wait
            : ArrivalStuckRules.Decide(phase, Environment.TickCount64, this.LastPositionUpdate, this.Unstucks, out cnt);
        if (verdict != ArrivalStuckRules.Verdict.Wait && EzThrottler.Throttle("RequeueMoveTo", 1000))
        {
            var idle = phase == ArrivalStuckRules.Phase.Idle;
            if (verdict == ArrivalStuckRules.Verdict.Requeue)
            {
                if (idle) PluginLog.Information($"[TextAdvance] 導航：vnavmesh 沒有在走也沒有在算路，重送路徑（{cnt + 1}/{ArrivalStuckRules.MaxRetries}）");
                else this.Log($"Stuck, rebuilding path ({cnt + 1}/{ArrivalStuckRules.MaxRetries})");
                this.MoveToPosition(data, distance);
                this.Unstucks.PushFront(Environment.TickCount64);
            }
            else if (idle)
            {
                // 沒有路徑在跑，不呼叫 Stop（那會停到別人剛送的路徑）。
                PluginLog.Information($"[TextAdvance] 導航：重送 {cnt} 次後 vnavmesh 仍沒有在走也沒有在算路，放棄這次移動");
                ChatPrinter.Orange($"[TextAdvance] {"Navigation never started moving after ?? attempts (vnavmesh is neither following a path nor calculating one); this move was cancelled. Please move there yourself.".Loc(cnt)}");
                return null;
            }
            else
            {
                DuoLog.Error($"Stuck, move manually");
                P.NavmeshManager.Stop();
                return null;
            }
        }
        if (Vector3.Distance(Player.Object.Position, pos) > 12f && !Svc.Condition[ConditionFlag.Mounted] && !Svc.Condition[ConditionFlag.InCombat] && !Player.IsAnimationLocked && C.UseSprintPeloton)
        {
            if (ActionManager.Instance()->GetActionStatus(ActionType.Action, 3) == 0 && !Player.Object.StatusList.Any(z => z.StatusId == 50))
            {
                if (EzThrottler.Throttle("CastSprintPeloton", 2000))
                {
                    Chat.Instance.ExecuteCommand($"/action \"{Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRow(3).Name.ExtractText()}\"");
                }
            }
            else if (ActionManager.Instance()->GetActionStatus(ActionType.Action, 7557) == 0 && !Player.Object.StatusList.Any(z => z.StatusId is 1199 or 50))
            {
                if (EzThrottler.Throttle("CastSprintPeloton", 2000))
                {
                    Chat.Instance.ExecuteCommand($"/action \"{Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRow(7557).Name.ExtractText()}\"");
                }
            }
        }
        if (data.NoInteract)
        {
            if (Vector2.Distance(Player.Object.Position.ToVector2(), pos.ToVector2()) < distance)
            {
                this.Log("Stopped by 2D distance");
                return true;
            }
        }
        return Vector3.Distance(Player.Object.Position, pos) < distance;
    }

    public bool? InteractWithDataID(uint dataID)
    {
        if (!Player.Interactable) return false;
        if (dataID == 0) return true;
        if (Svc.Targets.Target != null)
        {
            var t = Svc.Targets.Target;
            if (t.IsTargetable && t.BaseId == dataID && Vector3.Distance(Player.Object.Position, t.Position) < 10f && !IsOccupied() && !Player.IsAnimationLocked && Utils.ThrottleAutoInteract())
            {
                TargetSystem.Instance()->InteractWithObject(Svc.Targets.Target.Struct(), false);
                return true;
            }
        }
        else
        {
            foreach (var t in Svc.Objects)
            {
                if (t.IsTargetable && t.BaseId == dataID && Vector3.Distance(Player.Object.Position, t.Position) < 10f && !IsOccupied() && EzThrottler.Throttle("SetTarget"))
                {
                    Svc.Targets.Target = t;
                    return false;
                }
            }
        }
        return false;
    }

    public void SpecialAdjust(MoveData data)
    {
        if (Player.Territory == 212) //adjust for walking sands
        {
            if (Player.Position.X < 24.5f && data.Position.X > 24.5f)
            {
                this.Log("Special adjustment: Entrance to the Solar at The Waking Sands");
                //new(2001715, 212, ObjectKind.EventObj, new(23.2f, 2.1f, -0.0f)), //Entrance to the Solar at The Waking Sands
                data.DataID = 2001715;
                data.Position = new(23.2f, 2.1f, -0.0f);
            }
            else if (Player.Position.X > 24.5f && data.Position.X < 24.5f)
            {
                this.Log("Special adjustment: Exit to the Waking Sands at The Waking Sands");
                //new(2001717, 212, ObjectKind.EventObj, new(25.5f, 2.1f, -0.0f)), //Exit to the Waking Sands at The Waking Sands
                data.DataID = 2001717;
                data.Position = new(25.5f, 2.1f, -0.0f);
            }
        }
        else if (Player.Territory == 351) //rising stones
        {
            if (Player.Position.Z < -28.0f && data.Position.Z > -28.0f)
            {
                this.Log("Special adjustment: Exit to the Rising Stones at The Rising Stones");
                //new(2002880, 351, ObjectKind.EventObj, new(-0.0f, -1.0f, -29.3f)), //Exit to the Rising Stones at The Rising Stones
                data.DataID = 2002880;
                data.Position = new(-0.0f, -1.0f, -29.3f);
            }
            else if (Player.Position.Z > -28.0f && data.Position.Z < -28.0f)
            {
                this.Log("Special adjustment: Entrance to the Solar at The Rising Stones");
                //new(2002878, 351, ObjectKind.EventObj, new(-0.0f, -1.0f, -26.8f)), //Entrance to the Solar at The Rising Stones
                data.DataID = 2002878;
                data.Position = new(-0.0f, -1.0f, -26.8f);
            }
        }
    }
}
