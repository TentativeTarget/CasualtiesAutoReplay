using System;
using System.Collections.Generic;
using BepInEx.Configuration;

namespace Together.Replay
{
    /// <summary>
    /// 手柄按键 ↔ 插件动作 的绑定表（每个物理键一个动作，可空、可重复）。
    /// 存储走配置文件 [Pad] b<按键序号>=动作id。
    /// </summary>
    internal static class ReplayPadBind
    {
        public struct ActionDef
        {
            public string Id;
            public string Zh;
            public string En;   // 英文名（ReplayText.IsEnglish 为真时用）
            public Action Run;
        }

        public static readonly ActionDef[] Actions =
        {
            new ActionDef { Id = "",          Zh = "（空）", En = "(empty)" },
            new ActionDef { Id = "record",    Zh = "录制面板", En = "Record panel",       Run = () => ReplayRecordUi.Toggle() },
            new ActionDef { Id = "lightbox",  Zh = "光箱（录像列表）", En = "Lightbox (recordings)", Run = () => ReplayLightboxUi.Toggle() },
            new ActionDef { Id = "editor",    Zh = "剪辑器/覆盖层", En = "Editor / overlay",   Run = () => ReplayEditorUi.Toggle() },
            new ActionDef { Id = "playpause", Zh = "播放/暂停", En = "Play / pause",       Run = () => ReplayPump.TogglePause() },
            new ActionDef { Id = "speed",     Zh = "倍速切换", En = "Speed cycle",         Run = () => { float sp = ReplayPump.Speed; ReplayPump.SetSpeed(sp < 0.75f ? 1f : (sp < 1.5f ? 2f : 0.5f)); } },
            new ActionDef { Id = "speed1x",   Zh = "一倍速", En = "Speed 1x",            Run = () => ReplayPump.SetSpeed(1f) },
            new ActionDef { Id = "health",    Zh = "健康面板", En = "Health panel",       Run = () => ReplayView.ToggleHealthPanel() },
            new ActionDef { Id = "back10",    Zh = "后退 10 秒", En = "Back 10 s",       Run = () => ReplayPump.Seek((uint)Math.Max(0.0, ReplayPump.PositionMs - 10000.0)) },
            new ActionDef { Id = "forward10", Zh = "前进 10 秒", En = "Forward 10 s",       Run = () => ReplayPump.Seek((uint)Math.Min(4294967295.0, ReplayPump.PositionMs + 10000.0)) },
            new ActionDef { Id = "spectate",  Zh = "观战切目标", En = "Spectate: next",       Run = () => ReplaySpectator.Toggle() },
            new ActionDef { Id = "freewalk",  Zh = "自由漫游", En = "Free roam",         Run = () => ReplayMode.ToggleFreeWalk() },
            new ActionDef { Id = "resetzoom", Zh = "缩放归位", En = "Reset zoom",         Run = () => ReplayView.ResetZoom() },
            new ActionDef { Id = "zoomin",    Zh = "步进缩放 拉近", En = "Zoom in (step)",   Run = () => ReplayView.Nudge(0.9f) },
            new ActionDef { Id = "zoomout",   Zh = "步进缩放 拉远", En = "Zoom out (step)",   Run = () => ReplayView.Nudge(1.1f) },
            // 扳机专用：按压力度连续缩放（Run 为空——由 ReplayView.TriggerZoom 读压力驱动）
            new ActionDef { Id = "zoomin_analog",  Zh = "线性放大（扳机压力）", En = "Analog zoom in (trigger)" },
            new ActionDef { Id = "zoomout_analog", Zh = "线性缩小（扳机压力）", En = "Analog zoom out (trigger)" },
        };

        public static string[] Bound = new string[20];   // 索引见 pad_map 编号（1..18）
        public static ConfigFile Cfg;

        public static void Load(ConfigFile cfg)
        {
            Cfg = cfg;
            for (int i = 0; i < Bound.Length; i++)
            {
                try
                {
                    Bound[i] = cfg.Bind("Pad", "b" + i, DefaultFor(i), "手柄按键 " + i + " 绑定的动作（空=不绑定）").Value;
                }
                catch { Bound[i] = DefaultFor(i); }
            }
        }

        static string DefaultFor(int i)
        {
            // 默认键位（NKL 2026-12-04 定稿，按当时实机绑定固化）
            switch (i)
            {
                case 5: return "record";           // △ 录制面板
                case 6: return "playpause";        // ○ 播放/暂停
                case 7: return "editor";           // × 剪辑器
                case 8: return "health";           // □ 健康面板
                case 10: return "resetzoom";       // 右摇杆按下 → 缩放归位
                case 11: return "playpause";       // 触摸板左 → 播放/暂停
                case 12: return "speed";           // 触摸板右 → 倍速切换
                case 15: return "spectate";        // L1 → 观战切目标
                case 16: return "freewalk";        // R1 → 自由漫游
                case 17: return "zoomout_analog";  // LT：线性缩小
                case 18: return "zoomin_analog";   // RT：线性放大
                default: return "";
            }
        }

        public static string Get(int idx)
        {
            if (idx < 0 || idx >= Bound.Length) return "";
            return Bound[idx] ?? "";
        }

        public static void Set(int idx, string actionId)
        {
            if (idx < 0 || idx >= Bound.Length) return;
            Bound[idx] = actionId ?? "";
            try
            {
                var e = Cfg != null ? Cfg.Bind("Pad", "b" + idx, DefaultFor(idx), "手柄按键 " + idx + " 绑定的动作（空=不绑定）") : null;
                if (e != null) { e.Value = Bound[idx]; Cfg.Save(); ReplayLog.Info("pad bind: b" + idx + " = " + (string.IsNullOrEmpty(Bound[idx]) ? "（空）" : Bound[idx]) + "（已写 cfg）"); }
                else ReplayLog.Warn("pad bind: Cfg 为空，b" + idx + " 没写成");
            }
            catch { }
        }

        public static void RunAction(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            for (int i = 0; i < Actions.Length; i++)
                if (Actions[i].Id == id) { try { Actions[i].Run?.Invoke(); } catch { } return; }
        }

        /// <summary>动作显示名：按当前界面语言实时取（切语言后由标注每帧刷新自动跟上）。</summary>
        public static string ZhOf(string id)
        {
            for (int i = 0; i < Actions.Length; i++)
            {
                if (Actions[i].Id != (id ?? "")) continue;
                if (ReplayText.IsEnglish && !string.IsNullOrEmpty(Actions[i].En)) return Actions[i].En;
                return Actions[i].Zh;
            }
            return ReplayText.IsEnglish ? "(empty)" : "（空）";
        }

        /// <summary>正在等待选择动作的按键序号；&lt;0 表示没有。</summary>
        public static int Selecting = -1;
    }
}
