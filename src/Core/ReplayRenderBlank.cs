using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>实验：回放时把所有场景 SpriteRenderer 关掉，验证卡顿是否来自渲染负载。</summary>
    internal static class ReplayRenderBlank
    {
        static readonly List<SpriteRenderer> _off = new List<SpriteRenderer>();

        public static void Apply()
        {
            try
            {
                if (_off.Count > 0) return;
                var all = Resources.FindObjectsOfTypeAll<SpriteRenderer>();
                foreach (var sr in all)
                {
                    if (sr == null || sr.gameObject == null || !sr.gameObject.scene.IsValid()) continue;
                    if (!sr.enabled) continue;
                    sr.enabled = false;
                    _off.Add(sr);
                }
                ReplayLog.Info("exp: 已关闭 " + _off.Count + " 个 SpriteRenderer（黑屏测试）");
            }
            catch (Exception e) { ReplayLog.Warn("exp: 关渲染失败 " + e.Message); }
        }

        public static void Restore()
        {
            try
            {
                foreach (var sr in _off) if (sr != null) sr.enabled = true;
                if (_off.Count > 0) ReplayLog.Info("exp: 已恢复 " + _off.Count + " 个 SpriteRenderer");
                _off.Clear();
            }
            catch { }
        }
    }
}
