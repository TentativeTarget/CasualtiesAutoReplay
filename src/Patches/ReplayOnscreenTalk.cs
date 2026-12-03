using System;
using System.Collections.Generic;
using UnityEngine;
using HarmonyLib;

namespace Together.Replay
{
    /// <summary>
    /// 回放里把屏幕下方那句台词换成"画面上正在说话的那个人"。
    ///
    /// 原版 PlayerCamera.HandleOnscreenCharacterTalkText 的数据源是
    /// PlayerCamera.body.talker.text —— 也就是**本地玩家自己**的台词框。
    /// 回放里 PlayerCamera.body 是我们造的假身（永远不说话），所以这个框一直是空的；
    /// 以前 F4 出 bug 把 body 换成录像玩家时能看到台词，正是因为它读的就是那个 body。
    ///
    /// 注意：**绝不能**再把 body 换过去 —— Together 用 `Util.IsBodyLocal(b) =>
    /// PlayerCamera.main.body == b` 判本地玩家，换过去会让模组停止同步那个身体（角色定住）。
    /// 这里只改框里的文字/颜色，不动 body。
    ///
    /// 选谁（和视角模式无关，一律按**相机**算，F3/F4/POV 都成立）：
    ///   · 相机 20m 内、正在说话的 Talker；
    ///   · 多人同时说话 → **最新开的那句**优先；同一时刻开说 → 离相机近的优先；
    ///   · 排除假身（spc）；
    ///   · 假身自己真有台词时（正常不会）让原版逻辑显示它。
    /// </summary>
    [HarmonyPatch(typeof(PlayerCamera), "HandleOnscreenCharacterTalkText")]
    internal static class ReplayOnscreenTalkPatch
    {
        const float Range = 20f;

        struct Seen
        {
            public string Text;
            public float Started;   // 这句是"什么时候开始说的"（越大越新）
        }

        static readonly Dictionary<int, Seen> _seen = new Dictionary<int, Seen>();
        static readonly List<Talker> _cand = new List<Talker>(64);
        static float _nextScan;
        static Talker _pick;
        static int _logs;
        static Talker _lastShown;
        static string _lastText;

        static void Postfix(PlayerCamera __instance)
        {
            try
            {
                if (!ReplayPump.IsActive || __instance == null) return;
                var box = __instance.charTalkText;
                if (box == null) return;

                // 假身自己有台词（理论上不会）→ 交给原版显示
                var shellTalker = __instance.body != null ? __instance.body.talker : null;
                if (shellTalker != null && shellTalker.text != null
                    && !string.IsNullOrEmpty(shellTalker.text.text)) return;

                var tk = Pick();
                if (tk == null || tk.text == null) return;

                string text = tk.text.text;
                if (string.IsNullOrEmpty(text)) return;

                box.text = text;
                box.color = tk.text.color;

                if (tk != _lastShown || text != _lastText)
                {
                    _lastShown = tk;
                    _lastText = text;
                    if (_logs < 8)
                    {
                        _logs++;
                        string who = tk.transform.root != null ? tk.transform.root.name : tk.gameObject.name;
                        ReplayLog.Info("replay: 屏幕台词 <- " + who + " : " + text);
                    }
                }
            }
            catch { }
        }

        static Talker Pick()
        {
            float now = Time.unscaledTime;
            if (now >= _nextScan)
            {
                _nextScan = now + 0.2f;
                _pick = Scan(now);
            }
            if (_pick != null && (_pick.text == null || string.IsNullOrEmpty(_pick.text.text))) _pick = null;
            return _pick;
        }

        static Talker Scan(float now)
        {
            var cam = PlayerCamera.main;
            if (cam == null) return null;
            Vector2 cpos = cam.transform.position;

            _cand.Clear();
            Talker[] all;
            try { all = Resources.FindObjectsOfTypeAll<Talker>(); }
            catch { return null; }

            float r2 = Range * Range;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null || t.text == null) continue;
                if (t.gameObject == null || !t.gameObject.scene.IsValid()) continue;
                if (IsShell(t)) continue;

                string s = t.text.text;
                int id = t.GetInstanceID();
                if (string.IsNullOrEmpty(s)) { _seen.Remove(id); continue; }

                // 先更新"这句是什么时候开说的"（不论远近，这样走进 20m 时不会被当成新句）：
                // 打字机效果让 text 越来越长；变短（或清空后重新出现）才算新的一句。
                if (_seen.TryGetValue(id, out var prev) && s.Length >= prev.Text.Length)
                {
                    prev.Text = s;
                    _seen[id] = prev;
                }
                else
                {
                    _seen[id] = new Seen { Text = s, Started = now };
                }

                float d = ((Vector2)t.transform.position - cpos).sqrMagnitude;
                if (d > r2) continue;
                _cand.Add(t);
            }

            // 清理 30 秒没动过的记录（被销毁的 talker 等）
            if (_seen.Count > 256)
            {
                var drop = new List<int>();
                foreach (var kv in _seen) if (now - kv.Value.Started > 30f) drop.Add(kv.Key);
                foreach (var k in drop) _seen.Remove(k);
            }

            Talker best = null;
            float bestStarted = float.MinValue;
            float bestD = float.MaxValue;
            for (int i = 0; i < _cand.Count; i++)
            {
                var t = _cand[i];
                float d = ((Vector2)t.transform.position - cpos).sqrMagnitude;
                if (d > r2) continue;

                float started = _seen.TryGetValue(t.GetInstanceID(), out var sv) ? sv.Started : 0f;
                // 新的优先；同一时刻（0.25s 内）开说的，离相机近的优先
                if (best == null || started > bestStarted + 0.25f
                    || (Mathf.Abs(started - bestStarted) <= 0.25f && d < bestD))
                {
                    best = t;
                    bestStarted = started;
                    bestD = d;
                }
            }
            return best;
        }

        static bool IsShell(Talker tk)
        {
            try
            {
                if (tk == null) return true;
                var shell = ReplayMode.ShellBody;
                if (shell != null && tk.GetComponent<Body>() == shell) return true;
                var root = tk.transform.root;
                return root != null && root.name == "spc";
            }
            catch { return false; }
        }
    }
}