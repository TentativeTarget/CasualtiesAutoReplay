using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 无 HUD 观战：只接管相机，不碰玩家数据、不画任何界面。
    /// 目标列表排除回放自建的空壳（spc）和尸体。
    /// </summary>
    internal static class ReplaySpectator
    {
        public static bool Active { get; private set; }


        public static Body Current { get; private set; }
        public static string CurrentName { get; private set; } = "";
        public static ScavPlayer CurrentPlayer { get; private set; }

        static int _index;
        static float _nextScan = 0f;
        static readonly List<Body> _targets = new List<Body>(8);

        public static string TargetSummary()
        {
            if (!Active) return "观战关";
            if (CurrentName == null || CurrentName.Length == 0) return "观战 " + (_index + 1) + "/" + _targets.Count;
            return "观战 " + CurrentName + " " + (_index + 1) + "/" + _targets.Count;
        }

        public static void Enable()
        {
            Active = true;
            _index = 0;
            _nextScan = 0f;
            ReplayLog.Info("spectator: 开启无 HUD 观战（跟随模式）");
            try { Spectator.SetCameraFollow(null); } catch { }   // 相机交给原版：跟 PlayerCamera.body（假身）
            RefreshAndBind();
        }

        public static void Disable()
        {
            Active = false;
            Current = null;
            CurrentName = "";
            try { Spectator.SetCameraFollow(null); } catch { }
            ReplayLog.Info("spectator: 关闭观战");
        }

        public static void Toggle()
        {
            if (Active) Disable(); else Enable();
        }


        /// <summary>
        /// 开播 / 跳转时把相机从自由相机状态拉回来：freecamPos 还留在上一个世界的位置，
        /// 不重置的话重载后相机会从新世界一路飞回去（表现为"跳转后镜头乱飘"）。
        /// </summary>
        public static void ResetCamera()
        {
            try
            {
                var cam = PlayerCamera.main;
                if (cam == null) return;
                if (cam.isFreecam) { cam.isFreecam = false; ReplayLog.Info("spectator: 开播/跳转，自由相机已关"); }
                // 同样不碰 cam.body：见 ToggleFreecam 的注释（会被误判成本地玩家）
            }
            catch { }
        }

        /// <summary>切换下一个目标。</summary>
        public static void Next(int dir = 1)
        {
            if (ReplayMode.FreeWalk) ReplayMode.ToggleFreeWalk();   // 切目标 = 回到跟随
            if (!Active) { Enable(); return; }
            RefreshTargets();
            if (_targets.Count == 0) { ReplayLog.Warn("spectator: 没有可观战目标"); return; }
            _index = ((_index + dir) % _targets.Count + _targets.Count) % _targets.Count;
            BindCurrent();
        }

        // 打开自由相机后 1.5 秒打一次相机位置：用来判断"相机有没有被拽走"。
        // 有它就不用靠肉眼：开完若 相机 ≈ freecamPos，说明锚点没问题。
        static float _freecamCheckAt;
        static Vector2 _freecamAnchor;

        /// <summary>自由相机是否开着（输入屏蔽要为方向键放行）。</summary>
        public static bool FreecamOn
        {
            get { try { return PlayerCamera.main != null && PlayerCamera.main.isFreecam; } catch { return false; } }
        }

        /// <summary>
        /// 自由相机（方向键移动），与观战互斥。
        ///
        /// 两个坑都在 PlayerCamera.HandleCameraPosition 的 IL 里（照原版命令补齐）：
        ///   ① 「自由相机分支只认 ConsoleScript.freecamPos」：每帧
        ///      transform.position = Lerp(当前位置, freecamPos + shaker, speed * dt)，
        ///      根本不用 body。原版 freecam 命令（ConsoleScript.b__51_40）在打开时会把
        ///      freecamPos 设成相机当前位置；我们直接翻 isFreecam 漏了这一步，
        ///      freecamPos 还是上一次的值（没开过时是 0,0）→ 相机被一路拽向那个旧位置。
        ///      实测日志：锚点换对了，相机却从目标身边漂到 400 格外，就是这个原因。
        ///   ② 非自由相机分支的锚点是 PlayerCamera.body，回放里那是「本地假身」；
        ///      打开前换成当前观战目标，关闭时再还回假身。
        /// </summary>
        public static void ToggleFreecam()
        {
            try
            {
                var cam = PlayerCamera.main;
                if (cam == null) return;

                bool on = !cam.isFreecam;

                // 原版 HandleCameraPosition 在自由相机分支里直接读 ConsoleScript.instance.freecamPos，
                // 没有判空；拿不到 ConsoleScript 就打开自由相机，游戏会每帧 NRE。所以先确认它在。
                ConsoleScript cs = null;
                try { cs = ConsoleScript.instance; } catch { }
                if (on && cs == null)
                {
                    ReplayLog.Warn("spectator: 没有 ConsoleScript（不在世界里？），自由相机先不开");
                    return;
                }

                if (on)
                {
                    Body anchor = Current;
                    if (anchor == null) anchor = ReplayMode.ShellBody != null ? ReplayMode.ShellBody : cam.body;

                    var p = anchor != null ? (Vector2)anchor.transform.position : (Vector2)cam.transform.position;

                    // 只挪相机，**绝不改 PlayerCamera.body**。
                    // Together 的「本地玩家」判定就是 `Util.IsBodyLocal(b) => PlayerCamera.main.body == b`；
                    // 把 body 指到录像里的角色身上，模组会把它当成"我"，于是不再应用服务器同步的
                    // 位置/布娃娃姿态（NetBody 里大量 `if (IsBodyLocal()) skip`）—— 表现就是角色定住。
                    // 实测：自由相机开着时 Together 日志 `[ragdoll] … local=1`，一关就回 `local=0`。
                    cam.transform.position = new Vector3(p.x, p.y, cam.transform.position.z);

                    // 照抄原版 freecam 命令：打开时把 freecamPos 放在相机当前位置
                    try { cs.freecamPos = p; }
                    catch (Exception ex) { ReplayLog.Warn("spectator: 写 freecamPos 失败 " + ex.Message); }

                    _freecamAnchor = p;
                    _freecamCheckAt = Time.unscaledTime + 1.5f;

                    ReplayLog.Info("spectator: 自由相机 开（方向键移动），锚点=" + (anchor != null ? anchor.name : "-")
                        + " freecamPos=" + p.ToString("0.0"));
                }
                else
                {
                    // 全程没动过 cam.body，这里也不需要还原；相机自己会回到观战目标（customLookPos）
                    ReplayLog.Info("spectator: 自由相机 关");
                }

                cam.isFreecam = on;

            }
            catch (Exception e) { ReplayLog.Warn("spectator: 自由相机切换失败 " + e.Message); }
        }

        /// <summary>每帧调用：目标消失/死亡时自动换一个。</summary>
        public static void Tick()
        {
            TickFreecamCheck();
            if (!Active) return;
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 1f;

            RefreshTargets();
            if (_targets.Count == 0) { Current = null; CurrentName = ""; return; }

            bool currentValid = Current != null && Current.alive && _targets.Contains(Current);
            if (currentValid)
            {
                // 目标还在，保持跟随（相机可能被别处改掉）
                // 相机不用管：假身每帧贴到目标（ReplayMode.TickShellAnchor），原版相机自己跟
                return;
            }

            _index = 0;
            BindCurrent();
        }

        static void TickFreecamCheck()
        {
            if (_freecamCheckAt <= 0f) return;
            if (Time.unscaledTime < _freecamCheckAt) return;
            _freecamCheckAt = 0f;
            try
            {
                var cam = PlayerCamera.main;
                if (cam == null) return;
                var cpos = (Vector2)cam.transform.position;
                ReplayLog.Info("spectator: 自由相机 1.5s 后 相机=" + cpos.ToString("0.0")
                    + " freecamPos=" + _freecamAnchor.ToString("0.0")
                    + " 偏移=" + Vector2.Distance(cpos, _freecamAnchor).ToString("0.0"));
            }
            catch { }
        }

        static void RefreshAndBind()
        {
            RefreshTargets();
            if (_targets.Count == 0) { ReplayLog.Warn("spectator: 没有可观战目标"); return; }
            _index = 0;
            BindCurrent();
        }

        static void BindCurrent()
        {
            if (_index < 0 || _index >= _targets.Count) return;
            Current = _targets[_index];
            if (Current == null) return;

            string n = "";
            try
            {
                ScavPlayer p;
                if (ScavPlayer.BodyToPlayerDict.TryGetValue(Current, out p) && p != null) n = p.playerName;
            }
            catch { }
            if (n == "spc") n = "";

            CurrentName = n;
            try { ScavPlayer p2; CurrentPlayer = ScavPlayer.BodyToPlayerDict.TryGetValue(Current, out p2) ? p2 : null; } catch { }
            // 不设 customLookPos：相机由原版 HandleCameraPosition 跟随 PlayerCamera.body（假身），
            // 假身的位置由 ReplayMode.TickShellAnchor 每帧搬到当前目标上。
            try { Spectator.SetCameraFollow(null); } catch { }
            ReplayLog.Info("spectator: 跟随 " + (n.Length > 0 ? n : Current.name)
                + " (" + (_index + 1) + "/" + _targets.Count + ")");
        }

        static void RefreshTargets()
        {
            _targets.Clear();
            try
            {
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var b = kv.Key;
                    if (b == null || !b.alive) continue;
                    var n = kv.Value != null ? kv.Value.playerName : null;
                    if (n == "spc" || b.name == "spc") continue;   // 回放自建的空壳
                    _targets.Add(b);
                }
                _targets.Sort((a, b) => string.CompareOrdinal(a.name, b.name));   // 顺序稳定
            }
            catch { }
        }
    }
}
