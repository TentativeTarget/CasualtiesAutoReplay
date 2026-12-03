using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 台词本地补录。
    ///
    /// 挂点选在模组的 ForceNoSpeechImpairment(Talker, string, bool)——
    /// 聊天头顶字、商人转播、强制台词最后都会落到它上面，
    /// 比挂 Talk() 或轮询 currentString 可靠。
    ///
    /// 聊天本身已经走网络录制（CLIENT_ChatMessage），所以这里要跳过
    /// 刚被 Chat.LogMessage 显示过的文本，避免头顶叠两层。
    /// </summary>
    internal static class ReplayTalkerRecord
    {
        static float _lastAt = -1f;
        static string _lastText;

        /// <summary>说话者如果是真人玩家，记下玩家名（回放靠它认人）。</summary>
        internal static string PlayerNameOf(Talker talker)
        {
            try
            {
                var body = talker != null ? talker.body : null;
                if (body == null) return null;
                ScavPlayer plr;
                if (ScavPlayer.BodyToPlayerDict.TryGetValue(body, out plr) && plr != null)
                    return plr.playerName;
            }
            catch { }
            return null;
        }

        /// <summary>把台词里的 &lt;limb&gt; 替换成实际部位名（游戏只在服务端 Talk 里替换，
        /// 模组的 ForceNoSpeechImpairment 直接把原始串写上屏幕，TMP 会把它当标签吃掉，
        /// 玩家看到的就是 "&lt;/limb&gt;" 之类的残片）。取当前伤得最重的部位作为近似。</summary>
        // 最近一次 Talk(lines, limb) 的 limb：台词里的 <limb> 指的就是它
        static readonly Dictionary<Talker, Limb> _limbHint = new Dictionary<Talker, Limb>();
        static readonly Dictionary<Talker, float> _limbHintAt = new Dictionary<Talker, float>();

        internal static void RememberLimb(Talker talker, Limb limb)
        {
            try
            {
                if (talker == null || limb == null) return;
                _limbHint[talker] = limb;
                _limbHintAt[talker] = Time.unscaledTime;
            }
            catch { }
        }

        internal static string FixLimbTag(string text, Talker talker)
        {
            try
            {
                if (string.IsNullOrEmpty(text) || text.IndexOf("<limb>", System.StringComparison.Ordinal) < 0) return text;
                string name = null;
                var b = talker != null ? talker.body : null;

                // ① 优先用游戏真的传进 Talk 的那个 limb（感染/残废台词都是特定部位）
                if (talker != null)
                {
                    float at;
                    Limb hinted;
                    if (_limbHint.TryGetValue(talker, out hinted) && hinted != null
                        && _limbHintAt.TryGetValue(talker, out at) && Time.unscaledTime - at < 3f)
                        name = hinted.shortName;
                }

                // ② 没有提示才猜：感染最重的 → 最难用的（肌肉最少）→ 综合伤最重的
                if (string.IsNullOrEmpty(name) && b != null && b.limbs != null)
                {
                    Limb infected = null, unusable = null, worst = null;
                    foreach (var l in b.limbs)
                    {
                        if (l == null) continue;
                        if (l.infectionAmount > 0.5f && (infected == null || l.infectionAmount > infected.infectionAmount)) infected = l;
                        if (unusable == null || l.muscleHealth < unusable.muscleHealth) unusable = l;
                        float h = Mathf.Min(l.skinHealth, l.muscleHealth);
                        if (worst == null || h < Mathf.Min(worst.skinHealth, worst.muscleHealth)) worst = l;
                    }
                    var pick = infected != null && infected.infectionAmount > 25f ? infected : (unusable != null ? unusable : worst);
                    if (pick != null) name = pick.shortName;
                }

                if (string.IsNullOrEmpty(name)) name = "limb";
                return text.Replace("<limb>", name.ToLower());
            }
            catch { return text; }
        }

        internal static void Note(Talker talker, string text)
        {
            try
            {
                if (!ReplayRecorder.IsRecording || talker == null || string.IsNullOrEmpty(text)) return;
                if (!Net.IsServer) return;
                if (ReplayChatLogFilter.IsRecent(text)) return;   // 这条是聊天，交给网络录制

                text = FixLimbTag(text, talker);

                float now = Time.unscaledTime;
                if (text == _lastText && now - _lastAt < 0.3f) return;
                _lastText = text;
                _lastAt = now;

                var root = talker.transform.root;
                ReplayRecorder.TalkerLine((Vector2)talker.transform.position,
                    root != null ? root.name : talker.gameObject.name, text, PlayerNameOf(talker));
            }
            catch { }
        }
    }

    /// <summary>记下最近显示过的聊天文本（主机侧），供台词补录过滤。</summary>
    internal static class ReplayChatLogFilter
    {
        static readonly Dictionary<string, float> _recent = new Dictionary<string, float>();

        public static void Note(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            _recent[text] = Time.unscaledTime;
            if (_recent.Count > 64)
            {
                var drop = new List<string>();
                foreach (var kv in _recent) if (Time.unscaledTime - kv.Value > 10f) drop.Add(kv.Key);
                foreach (var k in drop) _recent.Remove(k);
            }
        }

        public static bool IsRecent(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return _recent.TryGetValue(text, out float t) && Time.unscaledTime - t < 3f;
        }
    }

    [HarmonyPatch]
    internal static class TalkerForcePatch
    {
        static MethodBase TargetMethod()
        {
            var t = FindType("Talker_Talk_MultiplayerPatch");
            return t == null ? null : AccessTools.Method(t, "ForceNoSpeechImpairment");
        }

        static bool Prepare() => TargetMethod() != null;

        static void Postfix(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length < 2) return;
                var talker = __args[0] as Talker;
                var text = __args[1] as string;
                ReplayTalkerRecord.Note(talker, text);
            }
            catch { }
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

    /// <summary>
    /// 台词的真正入口：Talker.Talk(string, Limb, bool, bool) / Talk(List&lt;string&gt;, Limb, bool, bool)。
    /// 主机本地 NPC 说话不走模组的 ForceNoSpeechImpairment（那是客户端补丁），
    /// 所以必须挂在这里，否则回放里一句台词都没有。
    /// </summary>
    [HarmonyPatch]
    internal static class TalkerTalkRecord
    {
        static int _logs;

        static IEnumerable<MethodBase> TargetMethods()
        {
            var t = typeof(Talker);
            var m1 = AccessTools.Method(t, "Talk",
                new[] { typeof(string), typeof(Limb), typeof(bool), typeof(bool) });
            var m2 = AccessTools.Method(t, "Talk",
                new[] { typeof(System.Collections.Generic.List<string>), typeof(Limb), typeof(bool), typeof(bool) });
            if (m1 != null) yield return m1;
            if (m2 != null) yield return m2;
        }

        static void Postfix(Talker __instance, object[] __args)
        {
            if (!ReplayRecorder.IsRecording || __instance == null) return;
            try
            {
                string text = null;
                if (__args != null && __args.Length > 0)
                {
                    text = __args[0] as string;
                    if (string.IsNullOrEmpty(text))
                    {
                        var list = __args[0] as System.Collections.Generic.List<string>;
                        if (list != null && list.Count > 0) text = list[0];
                    }
                }
                if (string.IsNullOrEmpty(text)) return;

                var root = __instance.transform.root;
                string rn = root != null ? root.name : __instance.gameObject.name;
                ReplayRecorder.TalkerLine((Vector2)__instance.transform.position, rn, text, ReplayTalkerRecord.PlayerNameOf(__instance));

                if (_logs < 5) { _logs++; ReplayLog.Info("talker-rec: " + text); }
            }
            catch { }
        }
    }

    [HarmonyPatch]
    internal static class ChatLogFilterPatch
    {
        static MethodBase TargetMethod()
        {
            try { return AccessTools.Method(typeof(Chat), "LogMessage"); }
            catch { return null; }
        }

        static bool Prepare() => TargetMethod() != null;

        // 注意：5.5.2 里 LogMessage(string, string, ref bool) 的第三个参数是 byref，
        // Harmony 用 object[] __args 接这种签名会 IL 编译失败，所以按位置声明参数，
        // 并且完全不去碰那个 ref bool。
        static void Postfix(string __0, string __1)
        {
            try
            {
                if (!ReplayRecorder.IsRecording) return;
                if (string.IsNullOrEmpty(__1)) return;
                ReplayChatLogFilter.Note(__1);
            }
            catch { }
        }
    }
}
