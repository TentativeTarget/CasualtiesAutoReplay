using System.Reflection;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 台词本地补录。
    ///
    /// 模组转播台词要求 NetObjectRegistry.TryGetSyncInfo(trader) 成功，
    /// 而这个登记只发生在"有真实客户端"的路径上（和守卫姿势同一个坑），
    /// 所以主机单人局里 CLIENT_force_talker_say 根本不会发出来。
    ///
    /// 这里在主机侧抓 Talker.Talk 之后的 currentString，回放时直接调用模组的
    /// ForceNoSpeechImpairment(talker, text, true)——也就是客户端收到网络消息后走的那条显示路径。
    /// </summary>
    internal static class ReplayTalker
    {
        static MethodInfo _force;
        static int _hitLogs;
        static int _missLogs;

        /// <summary>最近一次回放的台词对象/时间（屏幕上那句台词要用它当数据源）。</summary>
        public static Talker LastTalker { get; private set; }
        public static float LastAt { get; private set; }

        public static void Show(string rootName, Vector2 pos, string text, string playerName = null)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return;

                Talker best = null;

                // ① 玩家名优先：root 名在不同客户端会多一层 "(Clone)"（实测录 `Milky(Clone)`、
                //    回放里是 `Milky(Clone)(Clone)`），位置也可能差几米，名字才是稳定的。
                if (!string.IsNullOrEmpty(playerName))
                {
                    try
                    {
                        foreach (var kv in ScavPlayer.BodyToPlayerDict)
                        {
                            var b = kv.Key;
                            var p = kv.Value;
                            if (b == null || p == null || p.playerName != playerName) continue;
                            var tk = b.GetComponent<Talker>();
                            if (tk != null) { best = tk; break; }
                        }
                    }
                    catch { }
                }

                // ② root 名精确匹配（NPC / 商人走这条）
                if (best == null && !string.IsNullOrEmpty(rootName))
                {
                    foreach (var t in Resources.FindObjectsOfTypeAll<Talker>())
                    {
                        if (t == null || t.gameObject == null || !t.gameObject.scene.IsValid()) continue;
                    // 相机云台假身不参与台词匹配，否则录像里的台词会跑到它头上
                    try { if (ReplayMode.IsShellBody(t.body)) continue; } catch { }
                        string rn = t.transform.root != null ? t.transform.root.name : t.gameObject.name;
                        if (rn == rootName) { best = t; break; }
                    }
                }

                // ③ 最后才按位置就近（5m）
                if (best == null)
                {
                    float bestD = 5f;
                    foreach (var t in Resources.FindObjectsOfTypeAll<Talker>())
                    {
                        if (t == null || t.gameObject == null || !t.gameObject.scene.IsValid()) continue;
                    // 相机云台假身不参与台词匹配，否则录像里的台词会跑到它头上
                    try { if (ReplayMode.IsShellBody(t.body)) continue; } catch { }
                        float d = Vector2.Distance((Vector2)t.transform.position, pos);
                        if (d < bestD) { bestD = d; best = t; }
                    }
                }
                if (best == null)
                {
                    if (_missLogs < 8)
                    {
                        _missLogs++;
                        ReplayLog.Warn("replay: 台词找不到 talker（root=" + rootName + " pos=" + pos + "，5m 内没有匹配）");
                    }
                    return;
                }

                if (_force == null)
                {
                    var t2 = FindType("Talker_Talk_MultiplayerPatch");
                    _force = t2?.GetMethod("ForceNoSpeechImpairment",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                if (_force == null) { ReplayLog.Warn("replay: 找不到 ForceNoSpeechImpairment"); return; }

                // <limb> 要等找到具体 talker 再替换（旧录像里存的是原始标签）
                if (text.IndexOf("<limb>", System.StringComparison.Ordinal) >= 0)
                {
                    try { text = ReplayTalkerRecord.FixLimbTag(text, best); } catch { }
                }

                _force.Invoke(null, new object[] { best, text, true });
                LastTalker = best;
                LastAt = Time.unscaledTime;

                if (_hitLogs < 8)
                {
                    _hitLogs++;
                    string rn = best.transform.root != null ? best.transform.root.name : best.gameObject.name;
                    ReplayLog.Info("replay: 台词 -> " + rn + " : " + text);
                }
            }
            catch (System.Exception e) { ReplayLog.Warn("replay: 台词回放失败 " + e.Message); }
        }

        static System.Type FindType(string name)
        {
            foreach (var a in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = a.GetType("Together." + name) ?? a.GetType(name);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }
    }
}
