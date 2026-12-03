using System;
using System.Diagnostics;

namespace Together.Replay
{
    /// <summary>
    /// 间隙探针：在几个关键钩子上打时间戳，记录"最长的一段没有任何钩子执行"发生在哪两段之间。
    /// 用来定位"计时器都是 0 但帧率掉一半"这种情况。
    /// </summary>
    internal static class ReplayGapProbe
    {
        static readonly Stopwatch Sw = Stopwatch.StartNew();
        static string _lastName = "start";
        static double _lastMs;
        static double _maxGapMs;
        static string _maxGapFrom = "", _maxGapTo = "";
        static int _marks;

        // 单帧时间线：按固定槽位记录，卡顿帧把整帧各段耗时打出来
        static readonly string[] SlotNames = { "pluginUpdate", "pluginEnd", "afterBehUpdate", "lateUpdate", "onGUI", "onGuiEnd", "frameEnd" };
        static readonly double[] SlotAt = new double[SlotNames.Length];

        public static void Mark(string name)
        {
            double now = Sw.Elapsed.TotalMilliseconds;
            double gap = now - _lastMs;
            if (gap > _maxGapMs)
            {
                _maxGapMs = gap;
                _maxGapFrom = _lastName;
                _maxGapTo = name;
            }
            _lastMs = now;
            _lastName = name;
            _marks++;

            // 新的一帧从 pluginUpdate 开始：先清空槽位，保证 FrameTimeline 是同一帧的
            if (name == "pluginUpdate")
                for (int i = 0; i < SlotAt.Length; i++) SlotAt[i] = 0;
            for (int i = 0; i < SlotNames.Length; i++)
                if (SlotNames[i] == name) { SlotAt[i] = now; break; }
        }

        /// <summary>返回整帧各段耗时的可读串（只在卡顿帧调用）。</summary>
        public static string FrameTimeline()
        {
            var sb = new System.Text.StringBuilder();
            double prev = 0;
            bool started = false;
            for (int i = 0; i < SlotNames.Length; i++)
            {
                if (SlotAt[i] <= 0) continue;
                if (!started) { sb.Append(SlotNames[i]).Append("=" ).Append(SlotAt[i].ToString("0") + "(abs)"); prev = SlotAt[i]; started = true; continue; }
                sb.Append(' ').Append(SlotNames[i]).Append('=').Append((SlotAt[i] - prev).ToString("0.0"));
                prev = SlotAt[i];
            }
            for (int i = 0; i < SlotAt.Length; i++) SlotAt[i] = 0;
            return sb.ToString();
        }

        public static string Report()
        {
            string s = "gapMax=" + _maxGapMs.ToString("0.0") + "ms " + _maxGapFrom + "->" + _maxGapTo + " marks=" + _marks;
            _maxGapMs = 0; _maxGapFrom = ""; _maxGapTo = ""; _marks = 0;
            return s;
        }
    }
}
