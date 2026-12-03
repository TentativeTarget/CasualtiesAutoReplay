using System;
using UnityEngine;

namespace Together.Replay
{
    internal static partial class ReplayRecorder
    {
        /// <summary>商人状态（Fx[28]）：好感/敌对 + 商品列表，由 `ReplayTraders` 组包。</summary>
        public static void TraderState(byte[] payload)
        {
            if (_writer == null || payload == null || payload.Length < 3) return;
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>记一条弹道（也走 Fx 记录，首字节 1 表示是线段）。</summary>
        public static void Shot(Vector2 origin, Vector2 dir, int pellets = 1, float spread = 0f)
        {
            if (_writer == null) return;
            var payload = new byte[22];
            payload[0] = 1;
            BitConverter.GetBytes(origin.x).CopyTo(payload, 1);
            BitConverter.GetBytes(origin.y).CopyTo(payload, 5);
            BitConverter.GetBytes(dir.x).CopyTo(payload, 9);
            BitConverter.GetBytes(dir.y).CopyTo(payload, 13);
            payload[17] = (byte)Mathf.Clamp(pellets, 1, 32);     // 一次射击几颗（霰弹）
            BitConverter.GetBytes(spread).CopyTo(payload, 18);   // 散布角度
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条音效事件（名字 + 坐标），回放时重新播放。
        ///
        /// <paramref name="is2D"/> 很重要：成就/UI/剧情这类**全局音效**是 2D 的（spatialBlend=0），
        /// 它们带的坐标多半是 (0,0) 之类的占位值。以前一律当 3D 处理，于是
        /// ①录制时被 120m 距离过滤掐掉；②回放时按 3D 播在 (0,0)，玩家在世界里根本听不见。
        /// 2D 音效单独用 `Fx[18]` 记录，回放时按 2D 播。
        /// </summary>
        public static void SoundEvent(string clip, Vector2 pos,
                                      bool is2D = false, bool noReverb = false, bool ignoreMixer = false,
                                      float volume = 1f, float pitch = 1f, float clipLength = -1f)
        {
            if (_writer == null || string.IsNullOrEmpty(clip)) return;
            var nb = System.Text.Encoding.UTF8.GetBytes(clip);

            // 有 AudioClip 对象时把时长也记下来。
            // 这游戏大量音效是"变体名"（plushie 的叫声就叫 1..10，脚步声同名的更多），
            // 光靠名字回放时会撞上一堆同名 clip；带上时长就能挑出对的那个。
            if (clipLength > 0f)
            {
                var p3 = new byte[nb.Length + 22];
                p3[0] = 22;
                BitConverter.GetBytes(pos.x).CopyTo(p3, 1);
                BitConverter.GetBytes(pos.y).CopyTo(p3, 5);
                byte f3 = 0;
                if (is2D) f3 |= 1;
                if (noReverb) f3 |= 2;
                if (ignoreMixer) f3 |= 4;
                p3[9] = f3;
                BitConverter.GetBytes(volume).CopyTo(p3, 10);
                BitConverter.GetBytes(pitch).CopyTo(p3, 14);
                BitConverter.GetBytes(clipLength).CopyTo(p3, 18);
                Array.Copy(nb, 0, p3, 22, nb.Length);
                WriteToFile(ReplayKind.Fx, 0, p3, p3.Length);
                return;
            }

            bool needsParams = is2D || ignoreMixer || noReverb
                               || Mathf.Abs(volume - 1f) > 0.001f || Mathf.Abs(pitch - 1f) > 0.001f;

            if (needsParams)
            {
                // Fx[21] = [x][y][flags][volume][pitch][名字]
                //   flags bit0=is2D  bit1=ignoreMixer  bit2=noReverb
                //
                // ignoreMixer 必须带上：像 music/thornbackDefeat 这种"成就音效"是故意
                // 绕过混音器播的（Mixer Volume 可能正被压到 -80dB），我们要是按普通音效播，
                // 就会"响一下就被掐掉"。
                var p2 = new byte[nb.Length + 18];
                p2[0] = 21;
                BitConverter.GetBytes(pos.x).CopyTo(p2, 1);
                BitConverter.GetBytes(pos.y).CopyTo(p2, 5);
                byte flags = 0;
                if (is2D) flags |= 1;
                if (noReverb) flags |= 2;      // 与 Sound.Play 参数顺序一致：8=noReverb, 9=ignoreMixer
                if (ignoreMixer) flags |= 4;
                p2[9] = flags;
                BitConverter.GetBytes(volume).CopyTo(p2, 10);
                BitConverter.GetBytes(pitch).CopyTo(p2, 14);
                Array.Copy(nb, 0, p2, 18, nb.Length);
                WriteToFile(ReplayKind.Fx, 0, p2, p2.Length);
                return;
            }

            var payload = new byte[nb.Length + 9];
            payload[0] = 2;                         // 2 = 普通 3D 音效
            Array.Copy(nb, 0, payload, 1, nb.Length);
            BitConverter.GetBytes(pos.x).CopyTo(payload, nb.Length + 1);
            BitConverter.GetBytes(pos.y).CopyTo(payload, nb.Length + 5);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条血迹生成：payload = [8][x][y][预制体名]。
        /// 血迹是独立 Instantiate 出来的贴花，不是粒子，所以单独记。
        /// 空手/近战/枪击/爆炸都能覆盖到。
        /// </summary>
        public static void Blood(Vector2 pos, string prefabName)
        {
            if (_writer == null || string.IsNullOrEmpty(prefabName)) return;
            var nb = System.Text.Encoding.UTF8.GetBytes(prefabName);
            var payload = new byte[nb.Length + 9];
            payload[0] = 8;
            BitConverter.GetBytes(pos.x).CopyTo(payload, 1);
            BitConverter.GetBytes(pos.y).CopyTo(payload, 5);
            Array.Copy(nb, 0, payload, 9, nb.Length);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>本场写进去的台词条数（Stop 时打进日志，用来判断"没台词"是录制端还是回放端的问题）。</summary>
        public static int TalkerLines;

        /// <summary>
        /// 记一条台词：payload = [10][x][y][nameLen u8][rootName][textLen u16][text]。
        /// 模组只在"对象已登记同步"时才转播台词，假客户端不触发登记，所以本地补录。
        ///
        /// 为什么要"攒 0.45 秒再写"：同一个人同一句话会被逐字推过来（实测 043604 里
        /// "…huo" 连来 5 条：-h / -hu / -huo / -huo / -huo），直接写会让回放反复重打字。
        /// 这里把同一句的最长版本攒一下，等不再变长（或换人/停录）再落一条。
        /// </summary>
        struct PendingTalk
        {
            public Vector2 Pos;
            public string Root;
            public string Text;
            public string Player;   // 玩家名（NPC/商人留空）——回放靠它认人，名字比层级名稳
            public float At;
        }

        static PendingTalk? _pendingTalk;
        static int _talkerLineWarns;

        public static void TalkerLine(Vector2 pos, string rootName, string text, string playerName = null)
        {
            if (_writer == null || string.IsNullOrEmpty(text)) return;

            float now = Time.unscaledTime;
            if (_pendingTalk.HasValue)
            {
                var p = _pendingTalk.Value;
                bool sameSentence = p.Root == rootName && p.Player == playerName && now - p.At < 1.2f
                    && (text.StartsWith(p.Text) || p.Text.StartsWith(text));
                if (sameSentence)
                {
                    if (text.Length >= p.Text.Length) { p.Text = text; p.Pos = pos; }
                    p.At = now;
                    _pendingTalk = p;
                    return;
                }
                FlushPendingTalk(true);   // 换人/换句：先把上一条写掉
            }

            _pendingTalk = new PendingTalk { Pos = pos, Root = rootName, Text = text, Player = playerName, At = now };
        }

        /// <summary>每帧由 ReplayRecorder.Tick 调：这一句不再变长就落盘；force=true 立即落盘。</summary>
        public static void FlushPendingTalk(bool force = false)
        {
            if (!_pendingTalk.HasValue) return;
            var p = _pendingTalk.Value;
            if (!force && Time.unscaledTime - p.At < 0.45f) return;
            _pendingTalk = null;
            if (_writer == null) return;

            try
            {
                var nb = System.Text.Encoding.UTF8.GetBytes(p.Root ?? "");
                if (nb.Length > 200) nb = new byte[0];
                var tb = System.Text.Encoding.UTF8.GetBytes(p.Text ?? "");
                if (tb.Length == 0) return;

                // 布局：10 字节头 + 名字 + [文本长度 u16] + 文本。
                // 2026-11-29 修：以前这里少算了那 2 字节长度字段，
                // Array.Copy 每次都越界抛异常，而调用方的 try/catch 把异常吞了 ——
                // 结果所有录像里一条 Fx[10] 都没有（"台词一直没录到"的真正原因）。
                // 末尾追加 [玩家名长度 u8][玩家名]：回放靠它认人。
                // 7.5 的老文件没有这段，读的时候按"剩余字节"判断即可。
                var pb2 = System.Text.Encoding.UTF8.GetBytes(p.Player ?? "");
                if (pb2.Length > 60) pb2 = new byte[0];

                var payload = new byte[10 + nb.Length + 2 + tb.Length + 1 + pb2.Length];
                payload[0] = 10;
                BitConverter.GetBytes(p.Pos.x).CopyTo(payload, 1);
                BitConverter.GetBytes(p.Pos.y).CopyTo(payload, 5);
                payload[9] = (byte)nb.Length;
                Array.Copy(nb, 0, payload, 10, nb.Length);
                int offT = 10 + nb.Length;
                BitConverter.GetBytes((ushort)tb.Length).CopyTo(payload, offT);
                Array.Copy(tb, 0, payload, offT + 2, tb.Length);
                int offP = offT + 2 + tb.Length;
                payload[offP] = (byte)pb2.Length;
                Array.Copy(pb2, 0, payload, offP + 1, pb2.Length);
                WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
                TalkerLines++;      // 真正写成功才计数
            }
            catch (Exception e)
            {
                if (_talkerLineWarns < 5)
                {
                    _talkerLineWarns++;
                    ReplayLog.Warn("recorder: 台词写入失败 " + e.Message);
                }
            }
        }

        /// <summary>布娃娃姿态：payload = [27][nameLen u8][玩家名][count u8] + 每条 [x f32][y f32][rot f32]。</summary>
        public static void RagdollPose(string playerName, Body body)
        {
            if (_writer == null || body == null || string.IsNullOrEmpty(playerName)) return;
            try
            {
                var limbs = body.limbs;
                if (limbs == null || limbs.Length == 0 || limbs.Length > 32) return;

                var nb = System.Text.Encoding.UTF8.GetBytes(playerName);
                if (nb.Length > 60) return;

                int n = limbs.Length;
                var payload = new byte[3 + nb.Length + n * 12];   // [27][len][name][count] + 12*n
                payload[0] = 27;
                payload[1] = (byte)nb.Length;
                Array.Copy(nb, 0, payload, 2, nb.Length);
                int off = 2 + nb.Length;
                payload[off++] = (byte)n;

                for (int i = 0; i < n; i++)
                {
                    var limb = limbs[i];
                    var p = limb != null ? (Vector2)limb.transform.position : Vector2.zero;
                    float rot = limb != null && limb.rb != null ? limb.rb.rotation : 0f;
                    BitConverter.GetBytes(p.x).CopyTo(payload, off + 0);
                    BitConverter.GetBytes(p.y).CopyTo(payload, off + 4);
                    BitConverter.GetBytes(rot).CopyTo(payload, off + 8);
                    off += 12;
                }

                WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
            }
            catch (Exception e)
            {
                if (_ragdollWarns < 3) { _ragdollWarns++; ReplayLog.Warn("ragdoll-rec: 写入失败 " + e.Message); }
            }
        }

        static int _ragdollWarns;

        /// <summary>
        /// 记一条战斗音乐（蜘蛛进入战斗）：位置 + 主题号。
        /// 主题号就是原版写进 PlayerCamera.currentThreatTheme 的那个值；
        /// 只记位置的话回放得先找一个近处的蜘蛛，蜘蛛没同步过来就彻底没声。
        /// </summary>
        public static void ThreatMusic(Vector2 pos, int theme)
        {
            if (_writer == null) return;
            var payload = new byte[13];
            payload[0] = 13;
            BitConverter.GetBytes(pos.x).CopyTo(payload, 1);
            BitConverter.GetBytes(pos.y).CopyTo(payload, 5);
            BitConverter.GetBytes(theme).CopyTo(payload, 9);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条"当前音乐状态"：payload = [15][float 播放位置][float 静默计时][clip 名]。
        ///
        /// 为什么需要：原版只有在 timeSinceFinishedPlaying &gt; trackInterval 时才换下一首，
        /// 所以录像开始/关键帧那一刻"正在放的那首歌"如果不记下来，回放里就要从静默开始等
        /// 完整一个间隔才可能出声——表现出来就是"整段回放一点音乐都没有"。
        /// </summary>
        public static void MusicState()
        {
            if (_writer == null) return;
            string name; float time, sinceFinished;
            if (!ReplayMusic.Capture(out name, out time, out sinceFinished)) return;

            var nb = System.Text.Encoding.UTF8.GetBytes(name ?? "");
            if (nb.Length > 120) return;
            var payload = new byte[9 + nb.Length];
            payload[0] = 15;
            BitConverter.GetBytes(time).CopyTo(payload, 1);
            BitConverter.GetBytes(sinceFinished).CopyTo(payload, 5);
            Array.Copy(nb, 0, payload, 9, nb.Length);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条"威胁音乐状态"：payload = [16][float 倒计时][int 主题号]。
        ///
        /// 为什么要有这条：音乐/无人机（drone）不是"播一下"的输出，而是
        /// MusicManager.Update 每帧按状态算音量。光挂事件永远挂不全——
        /// 守卫开枪会刷 threatMusicTime，蜘蛛咬人会、水晶怪会、地震会……
        /// 与其一个一个补触发点，不如把这个**客户端本地状态**按 5Hz 采样下来，
        /// 回放时照抄。这样"谁开的枪"根本不重要。
        /// </summary>
        public static void ThreatState(float time, int theme)
        {
            if (_writer == null) return;
            var payload = new byte[9];
            payload[0] = 16;
            BitConverter.GetBytes(time).CopyTo(payload, 1);
            BitConverter.GetBytes(theme).CopyTo(payload, 5);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条动画状态播放：payload = [17][x][y][layer][nameLen][state]。
        /// 实体同步只带逻辑状态，动画/死亡/攻击这些"表现层调用"网络里没有，
        /// 所以直接监听 Animator.Play，回放时对最近的那个 Animator 重放同一个状态。
        /// </summary>
        public static void AnimState(Vector2 pos, int layer, string state)
        {
            if (_writer == null || string.IsNullOrEmpty(state)) return;
            var nb = System.Text.Encoding.UTF8.GetBytes(state);
            if (nb.Length > 120) return;
            var payload = new byte[11 + nb.Length];
            payload[0] = 17;
            BitConverter.GetBytes(pos.x).CopyTo(payload, 1);
            BitConverter.GetBytes(pos.y).CopyTo(payload, 5);
            payload[9] = (byte)Mathf.Clamp(layer, 0, 255);
            payload[10] = (byte)nb.Length;
            Array.Copy(nb, 0, payload, 11, nb.Length);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一次 `MusicManager.StopSong()`（payload = [19]）。
        ///
        /// 以前故意不录：录到一次"停"会让回放里音乐永久没了。
        /// 但原版真的有"专门停歌"的场合——比如 `ElderThornbackBehaviour.OnDestroy`：
        ///   StopDrone(15) → Sound.Play("music/thornbackDefeat", 2D, ignoreMixer) → StopSong() → threatMusicTime = 0
        /// 也就是击杀时那声"成就音效"，同时把所有音乐掐掉。不录这一下，回放里战斗音乐就会
        /// 在成就音效上继续放，听起来就是"音乐没停"。
        /// </summary>
        public static void MusicStop()
        {
            if (_writer == null) return;
            try { WriteToFile(ReplayKind.Fx, 0, new byte[] { 19 }, 1); } catch { }
        }

        /// <summary>记一次 `MusicManager.StopDrone(index)`（payload = [20][index]）。</summary>
        public static void DroneStop(int index)
        {
            if (_writer == null) return;
            if (index < 0 || index > 250) return;
            try { WriteToFile(ReplayKind.Fx, 0, new byte[] { 20, (byte)index }, 2); } catch { }
        }

        /// <summary>记一次 `MusicManager.StartDrone(index)`（payload = [25][index]）。
        /// 与 DroneStop 对称：Thornback 转阶段是 StopDrone(10) + StartDrone(15)，只录“停”不录“起”，
        /// 回放里那段战斗/击杀 drone 就永远不出来。</summary>
        public static void DroneStart(int index)
        {
            if (_writer == null) return;
            if (index < 0 || index > 250) return;
            try { WriteToFile(ReplayKind.Fx, 0, new byte[] { 25, (byte)index }, 2); } catch { }
        }

        /// <summary>记一条背景音乐变化：payload = [14][clip 名 或 "stop"]。</summary>
        public static void Music(string what)
        {
            if (_writer == null || string.IsNullOrEmpty(what)) return;
            var b = System.Text.Encoding.UTF8.GetBytes(what);
            if (b.Length > 120) return;
            var payload = new byte[b.Length + 1];
            payload[0] = 14;
            Array.Copy(b, 0, payload, 1, b.Length);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条守卫近战（位置 + 当时的威胁音乐主题号）。
        /// 原版 MeleeAttack 协程里会把 PlayerCamera.threatMusicTime 设成 5，
        /// 回放不跑那个协程，所以主题号一起记下来，回放端自己补音乐。
        /// </summary>
        public static void GuardMelee(Vector2 pos, int theme)
        {
            if (_writer == null) return;
            var payload = new byte[13];
            payload[0] = 11;
            BitConverter.GetBytes(pos.x).CopyTo(payload, 1);
            BitConverter.GetBytes(pos.y).CopyTo(payload, 5);
            BitConverter.GetBytes(theme).CopyTo(payload, 9);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>记一条守卫姿势（payload 已由 ReplayGuardPose 拼好，首字节 7）。</summary>
        public static void GuardPose(byte[] payload)
        {
            if (_writer == null || payload == null || payload.Length == 0) return;
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>
        /// 记一条死亡（泛化版）：payload = 位置 + "类型名|方法名" + 参数个数。
        /// 回放时按类型名找最近的同类对象，反射调同一个方法。
        /// </summary>
        public static void Death(Vector2 pos, string typeName, string methodName, int paramCount, string objName = null)
        {
            if (_writer == null) return;
            string spec = (typeName ?? "") + "|" + (methodName ?? "") + "|" + (objName ?? "");
            var nb = System.Text.Encoding.UTF8.GetBytes(spec);
            var payload = new byte[nb.Length + 10];
            payload[0] = 5;
            BitConverter.GetBytes(pos.x).CopyTo(payload, 1);
            BitConverter.GetBytes(pos.y).CopyTo(payload, 5);
            payload[9] = (byte)Mathf.Clamp(paramCount, 0, 255);
            Array.Copy(nb, 0, payload, 10, nb.Length);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>记一条"姿势意图"：这次攻击游戏想用哪种手臂姿势（gun=true 表示持枪类）。</summary>
        static bool _lastPoseGun;
        static float _lastPoseAngle = 9999f;
        static float _lastPoseAt = -1f;

        public static void Pose(bool gun, float angle, Vector2 pos)
        {
            if (_writer == null) return;

            // Body.Attack 的前缀在按住扳机时会被反复调用，姿势没变化就别重复写
            float nowPose = Time.unscaledTime;
            if (gun == _lastPoseGun && Mathf.Abs(angle - _lastPoseAngle) < 1f && nowPose - _lastPoseAt < 0.1f) return;
            _lastPoseGun = gun;
            _lastPoseAngle = angle;
            _lastPoseAt = nowPose;

            var payload = new byte[14];
            payload[0] = 3;
            payload[1] = (byte)(gun ? 1 : 0);
            BitConverter.GetBytes(angle).CopyTo(payload, 2);
            BitConverter.GetBytes(pos.x).CopyTo(payload, 6);
            BitConverter.GetBytes(pos.y).CopyTo(payload, 10);
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>按“本地玩家”记一条挥爪（枪械每次真实开火调一次）。</summary>
        static float _lastLocalSwing = -1f;

        public static void SwingLocal(string fx = null)
        {
            try
            {
                // 同一发子弹可能触发多次枪口焰，90ms 内只认一次
                float nowS = Time.unscaledTime;
                if (nowS - _lastLocalSwing < 0.09f) return;
                _lastLocalSwing = nowS;
                var lp = ScavPlayer.LocalPlayer;
                if (lp == null) return;

                byte id = 0;
                bool found = false;
                foreach (var kv in ScavPlayer.ClientIdToPlayerDict)
                {
                    if (kv.Value != lp) continue;
                    id = (byte)kv.Key;
                    found = true;
                    break;
                }
                if (!found) return;
                Swing(id, fx);
            }
            catch { }
        }

        /// <summary>
        /// 背景墙装饰批次：payload = [19][count u16][biome u16]，
        /// 随后每个 6 个 float：x y rot pitch parentX parentY。
        /// </summary>
        public static void Wallholes(int biome, System.Collections.Generic.List<ReplayWallholes.Hole> holes)
        {
            if (_writer == null || holes == null || holes.Count == 0) return;
            if (holes.Count > 4000) holes = holes.GetRange(0, 4000);

            var payload = new byte[5 + holes.Count * 24];
            payload[0] = 24;   // 24 = 背景墙装饰（19 是"停歌"，别撞）
            BitConverter.GetBytes((ushort)holes.Count).CopyTo(payload, 1);
            BitConverter.GetBytes((ushort)biome).CopyTo(payload, 3);

            int off = 5;
            for (int i = 0; i < holes.Count; i++)
            {
                var h = holes[i];
                BitConverter.GetBytes(h.Pos.x).CopyTo(payload, off + 0);
                BitConverter.GetBytes(h.Pos.y).CopyTo(payload, off + 4);
                BitConverter.GetBytes(h.Rot).CopyTo(payload, off + 8);
                BitConverter.GetBytes(h.Pitch).CopyTo(payload, off + 12);
                BitConverter.GetBytes(h.Parent.x).CopyTo(payload, off + 16);
                BitConverter.GetBytes(h.Parent.y).CopyTo(payload, off + 20);
                off += 24;
            }

            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>任意 Fx 状态批次（payload 已拼好，首字节=子类型）。</summary>
        public static void FxPayload(byte[] payload)
        {
            if (_writer == null || payload == null || payload.Length < 2) return;
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>灯光状态批次（payload 已拼好，首字节 23）。</summary>
        public static void Lights(byte[] payload)
        {
            if (_writer == null || payload == null || payload.Length < 3) return;
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }

        /// <summary>水晶精灵染色批次（payload 已拼好，首字节 26）。</summary>
        public static void SpriteColors(byte[] payload)
        {
            if (_writer == null || payload == null || payload.Length < 3) return;
            WriteToFile(ReplayKind.Fx, 0, payload, payload.Length);
        }
    }
}
