using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 插件 UI 的极简本地化：源码里仍写中文，英文模式按字典替换（查不到就原样返回）。
    /// 语言来源：配置 [UI] Language = auto/zh/en；auto 看游戏的 Locale.currentLangName。
    /// </summary>
    internal static class ReplayText
    {
        public static string Mode = "auto";   // auto / zh / en

        static readonly Dictionary<string, string> En = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "回放: ", "AutoReplay: " },
            { "回放热键（在此修改）", "AutoReplay hotkey" },
            { "手柄键位", "Gamepad layout" },
            { "选择要绑定的动作", "Choose action" },
            { "取消", "Cancel" },
            { "漫游最高速度", "Free-roam max speed" },
            { "自由漫游时左摇杆推到底的移动速度（格/秒）", "Speed with the left stick fully pushed while free-roaming (tiles/s)" },
            { "缩放上限（拉近）", "Zoom-in limit" },
            { "最小倍率：0.1 = 拉到很近，1 = 不拉近", "Min zoom factor: 0.1 = very close, 1 = no zoom-in" },
            { "最小倍率：0.1 = 很近，1 = 不拉近", "Min zoom factor: 0.1 = close, 1 = no zoom-in" },
            { "缩放下限（拉远）", "Zoom-out limit" },
            { "最大倍率：1 = 不拉远，5 = 看整张图", "Max zoom factor: 1 = no zoom-out, 5 = whole map" },
            { "缩放速度（扳机）", "Zoom speed (trigger)" },
            { "扳机按到底时每秒的缩放倍率", "Zoom factor per second with the trigger fully pressed" },
            { "缩放曲线（扳机）", "Zoom curve (trigger)" },
            { "正切曲线：0.8 接近线性，1.35 轻按细、按到底猛", "Tangent curve: 0.8 ≈ linear; 1.35 = fine at light press, fast at full press" },
            { "正切曲线：0.8 接近线性，1.35 轻按细", "Tangent curve: 0.8 ≈ linear; 1.35 = fine at light press" },
            { "漫游速度曲线", "Free-roam speed curve" },
            { "正切曲线：0.8 接近线性，1.35 轻推细、推到底猛，1.5 更极端", "Tangent curve: 0.8 ≈ linear; 1.35 = fine at light push, fast at full push; 1.5 = more extreme" },
            { "正切曲线：0.8 接近线性，1.35 轻推细、推到底猛", "Tangent curve: 0.8 ≈ linear; 1.35 = fine at light push, fast at full push" },
            { "开始/停止录制（主机）", "Start/stop recording (host)" },
            { "片段打点（第二次按导出）", "Clip mark (second press exports)" },
            { "录制面板", "Record panel" },
            { "光箱（录像列表）", "Lightbox (Filme)" },
            { "剪辑器 / 覆盖层开关", "Editor overlay toggle" },
            { "播放/暂停（剪辑器打开时；默认无键，用剪辑器按钮）", "Play/pause (editor; unbound, use buttons)" },
            { "倍速切换（默认无键，用剪辑器按钮）", "Cycle speed (unbound, use buttons)" },
            { "后退 10 秒（默认无键，用剪辑器按钮）", "Back 10s (unbound, use buttons)" },
            { "前进 10 秒（默认无键，用剪辑器按钮）", "Forward 10s (unbound, use buttons)" },
            { "观战模式（切目标；默认无键，用剪辑器按钮）", "Spectate (cycle target; unbound)" },
            { "自由漫游/相机（默认无键，用剪辑器按钮）", "Free roam / camera (unbound)" },
            { "动画诊断（+Shift = 场景诊断；默认无键，诊断用）", "Animation diag (+Shift = scene diag)" },
            { "重载贴图（+Shift = 资源名诊断；默认无键，诊断用）", "Reload art (+Shift = resource names)" },
            { "场景对象诊断", "Scene object dump" },
            { "资源名诊断", "Resource name dump" },
            { "生态区图诊断", "Biome art dump" },
            { "   · 入点已标记", "   · In point marked" },
            { " 条", " rec" },
            { "⚠ 版本不一致：", "⚠ Version mismatch: " },
            { "世界内", "In world" },
            { "主菜单", "Main menu" },
            { "停止录制", "Stop recording" },
            { "入点", "In point" },
            { "出点（导出）", "Out point (export)" },
            { "删除", "Delete" },
            { "导出中…", "Exporting…" },
            { "已导出", "Exported" },
            { "开始录制", "Start recording" },
            { "引导包：已缓存", "Bootstrap: cached" },
            { "引导包：无（片段无法独立回放）", "Bootstrap: none (clip can't play standalone)" },
            { "录制", "Recording" },
            { "录制中  ", "Recording  " },
            { "点「入点」开始录制片段", "Click the In-point button to start a clip" },
            { "播放", "Play" },
            { "最近片段", "Recent clips" },
            { "空闲", "Idle" },
            { " 个录像", " Filme" },
            { " 人", " players" },
            { ")    F8 关闭", ")    F8 to close" },
            { "地图种子", "Map seed" },
            { "完整", "Complete" },
            { "层", "Layer" },
            { "引导数据包", "Bootstrap" },
            { "录像光箱   (", "Filme lightbox   (" },
            { "文件名", "File" },
            { "文件版本", "Format" },
            { "时长", "Duration" },
            { "玩家", "Players" },
            { "缺失（无法独立回放）", "Missing (can't play standalone)" },
            { "载入回放", "Load Filme" },
            { "随机种子", "RNG seed" },
            { "（未记录）", "(not recorded)" },
            { "（还没有录像）", "(no Filme yet)" },
            { "下一关键帧", "Next keyframe" },
            { "停止", "Stop" },
            { "回放剪辑器", "Playback editor" },
            { "打标记 (右键)", "Add marker" },
            { "整", "snap" },
            { "暂停", "Pause" },
            { "清空标记", "Clear markers" },
            { "继续", "Resume" },
            { "自由漫游 ✓", "Free roam ✓" },
            { "自由漫游", "Free roam" },
            { "观战", "Spectate" },
            { "0 = 最下，1 = 最上", "0 = bottom, 1 = top" },
            { "0 = 最左，1 = 最右", "0 = left, 1 = right" },
            { "0.5 ~ 2.5，所有字号等比缩放", "0.5 ~ 2.5, scales all font sizes" },
            { "录制按钮位置 X", "Record button X" },
            { "录制按钮位置 Y", "Record button Y" },
            { "录制按钮尺寸", "Record button size" },
            { "按钮大小倍率", "Button scale multiplier" },
            { "界面字体缩放", "UI font scale" },
        };

        static int _missingLogs;

        public static bool IsEnglish
        {
            get
            {
                if (string.Equals(Mode, "en", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(Mode, "zh", StringComparison.OrdinalIgnoreCase)) return false;

                // auto：看游戏当前语言名；除中文外一律回退英文（俄/西/繁中等都走英文）
                try
                {
                    var n = Locale.currentLangName ?? "";
                    if (!string.IsNullOrEmpty(n))
                    {
                        if (n.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                            || n.IndexOf("chinese", StringComparison.OrdinalIgnoreCase) >= 0
                            || n.IndexOf("中文", StringComparison.Ordinal) >= 0
                            || n.IndexOf("简体", StringComparison.Ordinal) >= 0
                            || n.IndexOf("繁體", StringComparison.Ordinal) >= 0
                            || n.IndexOf("繁体", StringComparison.Ordinal) >= 0) return false;
                        return true;   // 其它语言：退化语言 = 英文
                    }
                }
                catch { }

                // 语言名还没就绪时，才退回系统语言判断
                try
                {
                    var sl = Application.systemLanguage;
                    return sl != SystemLanguage.Chinese && sl != SystemLanguage.ChineseSimplified
                        && sl != SystemLanguage.ChineseTraditional;
                }
                catch { return true; }
            }
        }

        public static string T(string zh)
        {
            if (string.IsNullOrEmpty(zh)) return zh;
            if (!IsEnglish) return zh;
            if (En.TryGetValue(zh, out var en)) return en;
            if (_missingLogs++ < 20) ReplayLog.Info("i18n: 缺英文 " + zh);
            return zh;
        }
    }
}
