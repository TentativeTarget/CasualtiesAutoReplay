using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 界面字体缩放：所有字号都走这里，倍率来自 `[UI] FontScale`（默认 1.0）。
    /// 只缩放字号，不改布局比例；各样式按"建样式时的倍率"缓存，倍率变了就重建。
    /// </summary>
    internal static class ReplayUiScale
    {
        public static float Factor
        {
            get { try { return ReplayPlugin.UiFontScale <= 0f ? 1f : ReplayPlugin.UiFontScale; } catch { return 1f; } }
        }

        /// <summary>基准字号 → 实际字号（最小 6，避免缩到看不见）。</summary>
        public static int Px(int basePx) => Mathf.Max(6, Mathf.RoundToInt(basePx * Factor));

        public static int Px(float basePx) => Mathf.Max(6, Mathf.RoundToInt(basePx * Factor));
    }
}
