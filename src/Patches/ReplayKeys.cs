using System;
using System.Collections.Generic;
using CUCoreLib.Helpers;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 热键统一走 CUCoreLib 的 FriendlyKeybind：
    ///   - 默认键用字符串声明（"F5" / "Space" / "Insert" …）
    ///   - 自动出现在「设置 → 输入」页，可改键、即时生效
    ///   - 输入框/聊天框聚焦时自动不触发（disableInInputFields）
    /// 
    /// 以前自己解析 [Keys] 配置 + 反射造 SettingKeybind 的那套已删除。
    /// </summary>
    internal static class ReplayKeys
    {
        public static CUCoreUtils.FriendlyKeybind ToggleRecord;
        public static CUCoreUtils.FriendlyKeybind ClipMark;
        public static CUCoreUtils.FriendlyKeybind RecordPanel;
        public static CUCoreUtils.FriendlyKeybind Lightbox;
        public static CUCoreUtils.FriendlyKeybind Editor;
        public static CUCoreUtils.FriendlyKeybind PlayPause;
        public static CUCoreUtils.FriendlyKeybind Speed;
        public static CUCoreUtils.FriendlyKeybind Back10;
        public static CUCoreUtils.FriendlyKeybind Forward10;
        public static CUCoreUtils.FriendlyKeybind Spectator;
        public static CUCoreUtils.FriendlyKeybind Freecam;
        public static CUCoreUtils.FriendlyKeybind AnimDiag;
        public static CUCoreUtils.FriendlyKeybind ReloadArt;
        public static CUCoreUtils.FriendlyKeybind DumpScene;
        public static CUCoreUtils.FriendlyKeybind DumpResources;
        public static CUCoreUtils.FriendlyKeybind DumpBiomes;

        static readonly List<CUCoreUtils.FriendlyKeybind> _all = new List<CUCoreUtils.FriendlyKeybind>();

        struct Pending
        {
            public string Key;
            public string Label;
        }

        static readonly List<Pending> _pending = new List<Pending>();

        struct RegBind { public string ActionId; public string ZhLabel; }
        static readonly List<RegBind> _registered = new List<RegBind>();
        static bool _settingsRegistered;
        static float _initAt = -1f;

        /// <summary>等 Locale 就绪（或超时 10 秒）后，把热键注册进「设置 → 输入」页。</summary>
        public static void TickRegister()
        {
            if (_settingsRegistered) return;
            if (_initAt < 0f) _initAt = Time.realtimeSinceStartup;

            bool localeReady = false;
            try { localeReady = !string.IsNullOrEmpty(Locale.currentLangName); } catch { }

            if (!localeReady && Time.realtimeSinceStartup - _initAt < 10f) return;

            _settingsRegistered = true;
            foreach (var p in _pending)
            {
                try
                {
                    CUCoreUtils.AllowKeybindRebind(p.Key, ReplayText.T("回放: ") + ReplayText.T(p.Label));
                    var aid = ActionIdOf(CUCoreUtils.GetFriendlyKeyBind(p.Key));
                    if (!string.IsNullOrEmpty(aid)) _registered.Add(new RegBind { ActionId = aid, ZhLabel = p.Label });
                }
                catch (Exception e) { ReplayLog.Warn("keys: 注册 " + p.Key + " 失败 " + e.Message); }
            }
            _pending.Clear();
            ReplayLog.Info("keys: 已注册 " + _all.Count + " 个热键到设置页（语言=" + (ReplayText.IsEnglish ? "en" : "zh") + "）");
        }

        public static void Init()
        {
            Declare("F5", "开始/停止录制（主机）", out ToggleRecord);
            Declare("F8", "光箱（录像列表）", out Lightbox);
            Declare("F9", "剪辑器 / 覆盖层开关", out Editor);
            Declare("None", "播放/暂停（剪辑器打开时；默认无键，用剪辑器按钮）", out PlayPause);
            Declare("None", "倍速切换（默认无键，用剪辑器按钮）", out Speed);
            Declare("None", "后退 10 秒（默认无键，用剪辑器按钮）", out Back10);
            Declare("None", "前进 10 秒（默认无键，用剪辑器按钮）", out Forward10);
            Declare("None", "观战模式（切目标；默认无键，用剪辑器按钮）", out Spectator);
            Declare("None", "自由漫游/相机（默认无键，用剪辑器按钮）", out Freecam);
            Declare("None", "动画诊断（+Shift = 场景诊断；默认无键，诊断用）", out AnimDiag);
            Declare("None", "重载贴图（+Shift = 资源名诊断；默认无键，诊断用）", out ReloadArt);
            Declare("None", "场景对象诊断", out DumpScene, false);
            Declare("None", "资源名诊断", out DumpResources, false);
            Declare("None", "生态区图诊断", out DumpBiomes, false);

            ReplayLog.Info(ReplayText.T("keys: 已注册 ") + _all.Count + ReplayText.T(" 个热键（CUCoreLib FriendlyKeybind）"));
        }

        static void Declare(string key, string label, out CUCoreUtils.FriendlyKeybind kb, bool expose = true)
        {
            kb = null;
            try
            {
                kb = CUCoreUtils.GetFriendlyKeyBind(key);
                if (kb == null) { ReplayLog.Warn(ReplayText.T("keys: 无法解析默认键 ") + key); return; }

                kb.disableInInputFields = true;    // 聊天框/输入框聚焦时不触发
                kb.disableInMainMenu = false;      // 主菜单里也要能用（F8 光箱）
                _all.Add(kb);

                // 不在这里注册到设置页：插件启动时 Locale 可能还没加载，标签会固定成中文。
                // 记录 (key, 中文标签)，等 Locale 就绪后由 TickRegister 统一注册。
                if (expose) _pending.Add(new Pending { Key = key, Label = label });
            }
            catch (Exception e) { ReplayLog.Warn("keys: " + key + ReplayText.T(" 初始化失败 ") + e.Message); }
        }

        /// <summary>这个键是否被按下（输入框聚焦时 IsPressed 会自己返回 false）。</summary>
        public static bool Down(CUCoreUtils.FriendlyKeybind kb) => kb != null && kb.IsPressed();

        public static bool Down(KeyCode k) => k != KeyCode.None && Input.GetKeyDown(k);

        /// <summary>这个键是不是我们的热键（改键后的也算）。</summary>
        public static bool IsOurKey(KeyCode k)
        {
            if (k == KeyCode.None) return false;
            for (int i = 0; i < _all.Count; i++)
            {
                var kb = _all[i];
                if (kb != null && kb.KeyCode == k) return true;
            }
            return false;
        }

        /// <summary>语言切换后刷新热键条目的标签/描述。</summary>
        public static void RefreshLanguage()
        {
            try
            {
                if (_registered.Count == 0) return;
                var regType = System.Type.GetType("CUCoreLib.Registries.ModOptionsRegistry, CUCoreLib");
                var fld = regType?.GetField("RegisteredOptions",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var list = fld?.GetValue(null) as System.Collections.IList;
                if (list == null) return;
                int changed = 0;
                foreach (var rb in _registered)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var o = list[i];
                        if (o == null) continue;
                        var idp = o.GetType().GetProperty("Id");
                        if (idp == null || (idp.GetValue(o) as string) != rb.ActionId) continue;
                        SetBacking(o, "Label", ReplayText.T("回放: ") + ReplayText.T(rb.ZhLabel));
                        SetBacking(o, "Description", ReplayText.T("回放热键（在此修改）"));
                        LocaleRegister("gameset" + rb.ActionId, ReplayText.T("回放: ") + ReplayText.T(rb.ZhLabel));
                        LocaleRegister("gameset" + rb.ActionId + "dsc", ReplayText.T("回放热键（在此修改）"));
                        changed++;
                        break;
                    }
                }
                if (changed > 0) ReplayLog.Info("i18n: 热键文字已刷新 " + changed + " 条");
            }
            catch (System.Exception e) { ReplayLog.Warn("i18n: 刷新热键文字失败 " + e.Message); }
        }

        static void LocaleRegister(string key, string text)
        {
            try
            {
                var t = System.Type.GetType("CUCoreLib.Registries.LocaleRegistry, CUCoreLib");
                var m = t?.GetMethod("Register", new[] { typeof(int), typeof(string), typeof(string) });
                if (m != null) m.Invoke(null, new object[] { 3, key, text ?? "" });
            }
            catch { }
        }

        static void SetBacking(object o, string prop, string value)
        {
            try
            {
                var f = o.GetType().GetField("<" + prop + ">k__BackingField",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (f != null) f.SetValue(o, value);
            }
            catch { }
        }

        /// <summary>反射取 CCL 内部的 ActionId（用于语言切换后刷新标签）。</summary>
        static string ActionIdOf(CUCoreUtils.FriendlyKeybind kb)
        {
            try
            {
                if (kb == null) return null;
                var f = kb.GetType().GetField("entry",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var entry = f != null ? f.GetValue(kb) : null;
                if (entry == null) return null;
                var af = entry.GetType().GetField("ActionId",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic);
                return af != null ? af.GetValue(entry) as string : null;
            }
            catch { return null; }
        }

        public static string Name(KeyCode k) => k.ToString();

        public static string Name(CUCoreUtils.FriendlyKeybind kb) => kb != null ? kb.KeyName : "None";
    }
}
