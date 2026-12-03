using System;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 布娃娃姿态直接补录。
    ///
    /// 为什么不用模组的 SyncGroup3：那条通道要求观察者是真正的 ScavPlayer、且
    /// `ServerPlayerState.is_loaded_in == true`（只在对端发过同步包后才置真）。
    /// 我们的幽灵是个假 NetPlayer，两个条件都满足不了，所以布娃娃姿态**从来没被下发过**。
    /// 这里干脆在主机侧直接读每个玩家身体的 15 根肢体（位置/旋转），按 30Hz 写成 Fx[27]，
    /// 回放端直接写回肢体 transform —— 不依赖模组的同步组。
    ///
    /// payload = [27][nameLen u8][playerName][count u8]，随后每条 [x f32][y f32][rot f32]。
    /// </summary>
    internal static class ReplayRagdollRecord
    {
        static float _next;

        public static void Tick()
        {
            if (!ReplayRecorder.IsRecording) return;

            float now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 1f / 30f;   // 30Hz，和 tickrate 对齐

            try
            {
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var body = kv.Key;
                    var plr = kv.Value;
                    if (body == null || plr == null) continue;
                    if (!body.alive || body.standing) continue;        // 只有"倒下来"的身体才需要录
                    if (body.limbs == null || body.limbs.Length == 0) continue;
                    if (string.IsNullOrEmpty(plr.playerName)) continue;

                    ReplayRecorder.RagdollPose(plr.playerName, body);
                }
            }
            catch (Exception e) { ReplayLog.Warn("ragdoll-rec: 采集失败 " + e.Message); }
        }
    }
}