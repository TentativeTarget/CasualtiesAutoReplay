using System;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace Together.Replay
{
    /// <summary>回放端：把灯泡/水晶/玩家光效的颜色、强度、开关按位置写回去。</summary>
    internal static class ReplayLightsApply
    {
        static bool _logged;
        static int _diag;
        static int _sceneDiagCount;
        static float _sceneDiagAt;

        /// <summary>回放开始后打一次场景灯光盘点：有没有全局光、开着没、强度多少、多少点光源。</summary>
        public static void DiagScene()
        {
            // 第一次立刻打；之后 20 秒再打一次（世界生成完，灯才会齐）
            if (_sceneDiagCount > 0 && Time.unscaledTime < _sceneDiagAt) return;
            if (_sceneDiagCount == 0) _sceneDiagAt = Time.unscaledTime + 20f;
            else if (_sceneDiagCount >= 2) return;
            try
            {
                int total = 0, glob = 0, point = 0, pointOn = 0;
                var gsb = new System.Text.StringBuilder();
                foreach (var l in Resources.FindObjectsOfTypeAll<Light2D>())
                {
                    if (l == null || l.gameObject == null || !l.gameObject.scene.IsValid()) continue;
                    total++;
                    if (l.lightType == Light2D.LightType.Global)
                    {
                        glob++;
                        // 每一盏全局光都列出来：名字/开关/强度/颜色（环境光黑不黑就看它们）
                        gsb.Append(l.name).Append("[").Append(l.enabled ? "开" : "关").Append("]")
                           .Append(" 强度=").Append(l.intensity.ToString("0.00"))
                           .Append(" 色=(").Append(l.color.r.ToString("0.00")).Append(",")
                           .Append(l.color.g.ToString("0.00")).Append(",")
                           .Append(l.color.b.ToString("0.00")).Append(")  ");
                    }
                    else
                    {
                        point++;
                        if (l.enabled && l.intensity > 0.001f) pointOn++;
                    }
                }
                if (total == 0) return;

                // 场景里的灯泡/灯具（LightItem）：它们才是"场景光源"。只有角色光说明这些没生成或全被关了。
                int lamps = 0, lampsOn = 0;
                var lsb = new System.Text.StringBuilder();
                try
                {
                    foreach (var li in Resources.FindObjectsOfTypeAll<LightItem>())
                    {
                        if (li == null || li.gameObject == null || !li.gameObject.scene.IsValid()) continue;
                        lamps++;
                        var l2 = li.light;
                        bool on = l2 != null && l2.enabled && l2.intensity > 0.001f;
                        if (on) lampsOn++;
                        if (lsb.Length < 260)
                        {
                            lsb.Append(li.gameObject.name).Append(on ? "[亮](" : "[灭](")
                               .Append(l2 != null ? l2.intensity.ToString("0.00") : "-").Append(",should=")
                               .Append(li.shouldEnable ? 1 : 0).Append(",cont=").Append(li.inContainer ? 1 : 0)
                               .Append(") ");
                        }
                    }
                }
                catch { }

                // 点光源示例（名字 + 强度），看它们是角色光还是场景灯
                var psb = new System.Text.StringBuilder();
                int pshown = 0;
                foreach (var l in Resources.FindObjectsOfTypeAll<Light2D>())
                {
                    if (l == null || l.gameObject == null || !l.gameObject.scene.IsValid()) continue;
                    if (l.lightType == Light2D.LightType.Global) continue;
                    if (pshown++ >= 8) break;
                    psb.Append(l.gameObject.name).Append(l.enabled ? "" : "(off)").Append("=")
                       .Append(l.intensity.ToString("0.00")).Append(" ");
                }

                ReplayLog.Info("replay: 灯光盘点 #" + (_sceneDiagCount + 1) + " 总=" + total + " 全局=" + glob
                    + " 点=" + point + "（亮着=" + pointOn + "） 灯物件=" + lamps + "（亮着=" + lampsOn + "）"
                    + " | 全局: " + gsb.ToString().Trim());
                ReplayLog.Info("replay: 灯光盘点 #" + (_sceneDiagCount + 1) + " 点光源示例: " + psb.ToString().Trim());
                ReplayLog.Info("replay: 灯光盘点 #" + (_sceneDiagCount + 1) + " 灯物件示例: " + lsb.ToString().Trim());
                _sceneDiagCount++;
            }
            catch { }
        }
        public static void Apply(byte[] data)
        {
            if (!ReplayPlugin.ApplyLights) return;
            try
            {
                int count = BitConverter.ToUInt16(data, 1);
                int off = 3;
                int hit = 0;
                for (int i = 0; i < count && off + 16 <= data.Length; i++)
                {
                    var pos = new Vector2(BitConverter.ToSingle(data, off), BitConverter.ToSingle(data, off + 4));
                    var col = new Color(data[off + 8] / 255f, data[off + 9] / 255f, data[off + 10] / 255f, 1f);
                    float inten = BitConverter.ToSingle(data, off + 11);
                    bool en = data[off + 15] != 0;
                    off += 16;

                    // 强度 0 的条目直接跳过：旧录像里很多是"灯被游戏关掉时的状态"，
                    // 照抄过去就是把灯永久压黑（实测 Cargo 灯被写成 强度=0.00）。
                    if (inten <= 0.001f) continue;

                    var light = Nearest(pos, 3f);
                    if (light == null) continue;

                    if (_diag < 12)
                    {
                        _diag++;
                        ReplayLog.Info("replay: 灯光 apply -> " + light.lightType + " @(" + pos.ToString("0.0")
                            + ") 强度=" + inten.ToString("0.00") + " 开=" + en + " 名字=" + light.name);
                    }

                    light.color = col;
                    light.intensity = inten;
                    // **只开不关**：录制端会在灯被剔除/远离时记到 enabled=false，照抄进回放会
                    // 把一整层的灯永久关掉（现象就是"只有少数灯亮、其余全黑"）。
                    if (en) light.enabled = true;
                    hit++;
                }
                if (hit == 0 && count > 0) ReplayLog.Warn("replay: 灯光状态 " + count + " 条都没匹配上");
                else if (hit > 0 && !_logged) { _logged = true; ReplayLog.Info("replay: 灯光状态已应用 " + hit + "/" + count + " 条"); }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 灯光状态失败 " + e.Message); }
        }

        static Light2D[] _lights;
        static float _lightsAt;

        /// <summary>缓存场景里的 Light2D：FindObjectsOfTypeAll 每次都新分配一个数组，回放里成百次调用就是 GC 压力源。</summary>
        static Light2D[] Lights()
        {
            if (_lights != null && Time.unscaledTime < _lightsAt) return _lights;
            _lightsAt = Time.unscaledTime + 5f;
            try
            {
                var all = Resources.FindObjectsOfTypeAll<Light2D>();
                var list = new System.Collections.Generic.List<Light2D>(all.Length);
                foreach (var l in all)
                {
                    if (l == null || l.gameObject == null || !l.gameObject.scene.IsValid()) continue;
                    list.Add(l);
                }
                _lights = list.ToArray();
            }
            catch { _lights = new Light2D[0]; }
            return _lights;
        }

        static Light2D Nearest(Vector2 pos, float maxD)
        {
            Light2D best = null;
            float bestD = maxD * maxD;
            foreach (var l in Lights())
            {
                if (l == null || l.gameObject == null || !l.gameObject.scene.IsValid()) continue;

                // **全局光绝对不能碰**：它决定整层的环境光，场景里只有一盏（URP 的 Global Light 2D）。
                // 录下来的都是灯泡/水晶/玩家光效，按 3m 就近匹配时很容易正好落到它身上 ——
                // 一旦把某盏"关着的灯"状态写上去，整层就只剩点光源 = "只有灯附近亮、其余全黑"。
                if (l.lightType == Light2D.LightType.Global) continue;

                float d = ((Vector2)l.transform.position - pos).sqrMagnitude;
                if (d < bestD) { bestD = d; best = l; }
            }
            return best;
        }
    }
}
