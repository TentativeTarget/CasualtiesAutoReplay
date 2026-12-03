using System;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Together.Replay
{
    /// <summary>
    /// 卡顿定位用：在 PlayerLoop 里插两个探针，把一帧切成
    ///   pluginUpdate → afterUpdate(所有 Update + 协程) → beforePreLate → lateUpdate(PreLateUpdate/动画)
    /// 哪一段是 130ms 就一目了然。
    /// </summary>
    internal static class ReplayLoopProbe
    {
        static PlayerLoopSystem _orig;
        static bool _hooked;

        struct AfterUpdateMarker { }
        struct AfterBehaviourMarker { }
        struct AfterDelayedMarker { }
        struct AfterTasksMarker { }
        struct BeforePreLateMarker { }

        public static void Install()
        {
            if (_hooked) return;
            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                _orig = loop;
                // Update 阶段内部再切三刀：脚本 Update / 延迟帧率 / 延迟任务（协程）
                loop.subSystemList = InsertAfter(loop.subSystemList, typeof(Update),
                    new PlayerLoopSystem { type = typeof(AfterUpdateMarker), updateDelegate = () => ReplayGapProbe.Mark("afterUpdate") });
                // 子阶段在 Update 系统自己的 subSystemList 里，必须插到嵌套列表
                for (int i = 0; i < loop.subSystemList.Length; i++)
                {
                    if (loop.subSystemList[i].type != typeof(Update)) continue;
                    var sub = loop.subSystemList[i].subSystemList;
                    sub = InsertAfter(sub, typeof(Update.ScriptRunBehaviourUpdate),
                        new PlayerLoopSystem { type = typeof(AfterBehaviourMarker), updateDelegate = () => ReplayGapProbe.Mark("afterBehUpdate") });
                    sub = InsertAfter(sub, typeof(Update.ScriptRunDelayedDynamicFrameRate),
                        new PlayerLoopSystem { type = typeof(AfterDelayedMarker), updateDelegate = () => ReplayGapProbe.Mark("afterDelayedFrameRate") });
                    sub = InsertAfter(sub, typeof(Update.ScriptRunDelayedTasks),
                        new PlayerLoopSystem { type = typeof(AfterTasksMarker), updateDelegate = () => ReplayGapProbe.Mark("afterDelayedTasks") });
                    var sys = loop.subSystemList[i];
                    sys.subSystemList = sub;
                    loop.subSystemList[i] = sys;
                    break;
                }
                loop.subSystemList = InsertBefore(loop.subSystemList, typeof(PreLateUpdate),
                    new PlayerLoopSystem { type = typeof(BeforePreLateMarker), updateDelegate = () => ReplayGapProbe.Mark("beforePreLate") });
                PlayerLoop.SetPlayerLoop(loop);
                _hooked = true;
                ReplayLog.Info("replay: PlayerLoop 探针已安装");
            }
            catch (Exception e) { ReplayLog.Warn("replay: PlayerLoop 探针失败 " + e.Message); }
        }

        public static void Uninstall()
        {
            if (!_hooked) return;
            try { PlayerLoop.SetPlayerLoop(_orig); } catch { }
            _hooked = false;
        }

        static PlayerLoopSystem[] InsertAfter(PlayerLoopSystem[] list, Type type, PlayerLoopSystem add)
        {
            if (list == null) return list;
            int n = list.Length;
            var res = new PlayerLoopSystem[n + 1];
            int j = 0, at = n;
            for (int i = 0; i < n; i++)
            {
                res[j++] = list[i];
                if (list[i].type == type) at = j;
            }
            if (at >= j) at = j;
            for (int i = res.Length - 1; i > at; i--) res[i] = res[i - 1];
            res[at] = add;
            return res;
        }

        static PlayerLoopSystem[] InsertBefore(PlayerLoopSystem[] list, Type type, PlayerLoopSystem add)
        {
            if (list == null) return list;
            int n = list.Length;
            var res = new PlayerLoopSystem[n + 1];
            int j = 0, at = n;
            for (int i = 0; i < n; i++)
            {
                if (list[i].type == type && at == n) at = j;
                res[j++] = list[i];
            }
            for (int i = res.Length - 1; i > at; i--) res[i] = res[i - 1];
            res[at] = add;
            return res;
        }
    }
}
