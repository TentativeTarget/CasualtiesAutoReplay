using System;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 录制相关的三项设置（按钮位置 X/Y、尺寸）。
    ///
    /// 走 CUCoreLib 的官方入口 `ModOptionsRegistry`：注册进去之后，设置页右侧那条
    /// "mod 设置栏"（原版就有的滚动区，第三方插件都排在那边）会自动多一栏。
    /// 以前我们误以为那里显示有问题，改成了往「多人游戏」页塞行（包 bugreportFunctionCreator），
    /// 那条路又脆又污染原版页面，这里改回官方通道；CCL 不在时才退回旧做法。
    /// </summary>
    internal static class ReplaySettingsPage
    {
        const string Category = "Casualties: Replay";

        static bool _tried;
        struct Row { public string Id, ZhLabel, ZhDesc; }
        static readonly System.Collections.Generic.List<Row> _rows = new System.Collections.Generic.List<Row>();
        static string _langKey;
        static bool _wrapped;
        static MethodInfo _floatM, _regM;

        /// <summary>把三项设置注册到 CCL（只做一次）。</summary>
        static bool _regDone;
        static float _regAt = -1f;

        /// <summary>等 Locale 就绪后再注册设置项，否则标签会被固定成启动时的语言（英文界面下设置页仍是中文）。</summary>
        public static void TickRegister()
        {
            if (_regDone) return;
            if (_regAt < 0f) _regAt = Time.realtimeSinceStartup;

            bool ready = false;
            try { ready = !string.IsNullOrEmpty(Locale.currentLangName); } catch { }
            if (!ready && Time.realtimeSinceStartup - _regAt < 15f) return;

            _regDone = true;
            EnsureRegistered();
        }


        /// <summary>语言切换后刷新已注册设置项的文字（CCL 的 Label/Description 是私有 setter，用反射写 backing field）。</summary>
        public static void RefreshLanguage()
        {
            try
            {
                var regType = Type.GetType("CUCoreLib.Registries.ModOptionsRegistry, CUCoreLib");
                var fld = regType?.GetField("RegisteredOptions",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var list = fld?.GetValue(null) as System.Collections.IList;
                if (list == null) return;
                int changed = 0;
                foreach (var row in _rows)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var o = list[i];
                        if (o == null) continue;
                        var idp = o.GetType().GetProperty("Id");
                        if (idp == null || (idp.GetValue(o) as string) != row.Id) continue;
                        SetBacking(o, "Label", ReplayText.T(row.ZhLabel));
                        SetBacking(o, "Description", ReplayText.T(row.ZhDesc));
                        // 真正显示的是 Locale.GetOther("gameset"+id)，必须把注册表里的文本一起换掉
                        LocaleRegister("gameset" + row.Id, ReplayText.T(row.ZhLabel));
                        LocaleRegister("gameset" + row.Id + "dsc", ReplayText.T(row.ZhDesc));
                        changed++;
                        break;
                    }
                }
                if (changed > 0)
                {
                    ReplayLog.Info("i18n: 设置项文字已刷新 " + changed + " 条");
                    RebuildSettingsPageIfOpen();
                }
            }
            catch (Exception e) { ReplayLog.Warn("i18n: 刷新设置文字失败 " + e.Message); }
        }


        /// <summary>设置页开着的时候重建当前标签页，让新文字立刻显示（CCL 在 SelectTab 时读定义）。</summary>
        static void RebuildSettingsPageIfOpen()
        {
            try
            {
                if (ReplayPatches.CurrentCategory == null) return;
                var inst = SettingsMenu.instance;
                if (inst == null || inst.content == null || !inst.content.gameObject.activeInHierarchy) return;
                inst.SelectTab(ReplayPatches.CurrentCategory.Value);
                ReplayLog.Info("i18n: 已重建设置页当前标签（文字立即生效）");
            }
            catch (Exception e) { ReplayLog.Warn("i18n: 重建设置页失败 " + e.Message); }
        }


        /// <summary>改 CCL 的 LocaleRegistry（Other 分类=3），设置页文字就是从这里取的。</summary>
        static void LocaleRegister(string key, string text)
        {
            try
            {
                var t = Type.GetType("CUCoreLib.Registries.LocaleRegistry, CUCoreLib");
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

        public static void EnsureRegistered()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                var defType = Type.GetType("CUCoreLib.Data.ModOptionDefinition, CUCoreLib");
                var regType = Type.GetType("CUCoreLib.Registries.ModOptionsRegistry, CUCoreLib");
                if (defType == null || regType == null)
                {
                    ReplayLog.Info(ReplayText.T("ui: CCL 没有 ModOptions API，设置退回「多人游戏」页内插入"));
                    return;
                }

                _floatM = defType.GetMethod("Float", new[]
                {
                    typeof(string), typeof(string), typeof(string), typeof(string),
                    typeof(float), typeof(float), typeof(float),
                    typeof(Action<float>), typeof(Func<float, string>)
                });
                _regM = regType.GetMethod("Register", new[] { defType });

                if (_floatM == null || _regM == null)
                {
                    ReplayLog.Info(ReplayText.T("ui: CCL ModOptions 签名不匹配，退回插入式设置"));
                    return;
                }

                AddFloat("casualtiesreplay.slotX", "录制按钮位置 X", "0 = 最左，1 = 最右",
                         0f, 1f, ReplayPlugin.SlotPosX, v =>
                         {
                             ReplayPlugin.SlotPosX = v;
                             if (ReplayPlugin.SlotPosXCfg != null) ReplayPlugin.SlotPosXCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.slotY", "录制按钮位置 Y", "0 = 最下，1 = 最上",
                         0f, 1f, ReplayPlugin.SlotPosY, v =>
                         {
                             ReplayPlugin.SlotPosY = v;
                             if (ReplayPlugin.SlotPosYCfg != null) ReplayPlugin.SlotPosYCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.slotScale", "录制按钮尺寸", "按钮大小倍率",
                         0.4f, 3f, ReplayPlugin.SlotScale, v =>
                         {
                             ReplayPlugin.SlotScale = v;
                             if (ReplayPlugin.SlotScaleCfg != null) ReplayPlugin.SlotScaleCfg.Value = v;
                         });

                AddFloat("casualtiesreplay.fontScale", "界面字体缩放", "0.5 ~ 2.5，所有字号等比缩放",
                         0.5f, 2.5f, ReplayPlugin.UiFontScale, v =>
                         {
                             ReplayPlugin.UiFontScale = v;
                             if (ReplayPlugin.UiFontScaleCfg != null) ReplayPlugin.UiFontScaleCfg.Value = v;
                         });

                AddFloat("casualtiesreplay.freewalkSpeed", "漫游最高速度", "自由漫游时左摇杆推到底的移动速度（格/秒）",
                         5f, 80f, ReplayPlugin.FreeWalkSpeed, v =>
                         {
                             ReplayPlugin.FreeWalkSpeed = v;
                             if (ReplayPlugin.FreeWalkSpeedCfg != null) ReplayPlugin.FreeWalkSpeedCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.zoomMin", "缩放上限（拉近）", "最小倍率：0.1 = 拉到很近，1 = 不拉近",
                         0.1f, 1f, ReplayPlugin.ZoomMin, v =>
                         {
                             ReplayPlugin.ZoomMin = v;
                             if (ReplayPlugin.ZoomMinCfg != null) ReplayPlugin.ZoomMinCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.zoomMax", "缩放下限（拉远）", "最大倍率：1 = 不拉远，5 = 看整张图",
                         1f, 5f, ReplayPlugin.ZoomMax, v =>
                         {
                             ReplayPlugin.ZoomMax = v;
                             if (ReplayPlugin.ZoomMaxCfg != null) ReplayPlugin.ZoomMaxCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.zoomRate", "缩放速度（扳机）", "扳机按到底时每秒的缩放倍率",
                         1.2f, 6f, ReplayPlugin.ZoomTriggerRate, v =>
                         {
                             ReplayPlugin.ZoomTriggerRate = v;
                             if (ReplayPlugin.ZoomTriggerRateCfg != null) ReplayPlugin.ZoomTriggerRateCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.zoomCurve", "缩放曲线（扳机）", "正切曲线：0.8 接近线性，1.35 轻按细、按到底猛",
                         0.6f, 1.55f, ReplayPlugin.ZoomTriggerCurve, v =>
                         {
                             ReplayPlugin.ZoomTriggerCurve = v;
                             if (ReplayPlugin.ZoomTriggerCurveCfg != null) ReplayPlugin.ZoomTriggerCurveCfg.Value = v;
                         });
                AddFloat("casualtiesreplay.freewalkCurve", "漫游速度曲线", "正切曲线：0.8 接近线性，1.35 轻推细、推到底猛，1.5 更极端",
                         0.6f, 1.55f, ReplayPlugin.FreeWalkCurve, v =>
                         {
                             ReplayPlugin.FreeWalkCurve = v;
                             if (ReplayPlugin.FreeWalkCurveCfg != null) ReplayPlugin.FreeWalkCurveCfg.Value = v;
                         });
                ReplayLog.Info(ReplayText.T("ui: 录制设置已注册到 CCL（设置页右侧 mod 栏）"));
            }
            catch (Exception e) { ReplayLog.Warn(ReplayText.T("ui: 注册 CCL 设置失败 ") + e.Message); }
        }

        static void AddFloat(string id, string zhLabel, string zhDesc, float min, float max,
                             float value, Action<float> apply)
        {
            try
            {
                _rows.Add(new Row { Id = id, ZhLabel = zhLabel, ZhDesc = zhDesc });
                string label = ReplayText.T(zhLabel), desc = ReplayText.T(zhDesc);
                var def = _floatM.Invoke(null, new object[]
                {
                    id, label, desc, Category, value, min, max, apply,
                    (Func<float, string>)(v => v.ToString("0.#"))
                });
                if (def != null) _regM.Invoke(null, new[] { def });
            }
            catch (Exception e) { ReplayLog.Warn(ReplayText.T("ui: 注册设置项 ") + id + ReplayText.T(" 失败 ") + e.Message); }
        }

        static bool Registered => !_tried || _floatM != null;

        // ---- 以下为 CCL 不可用时的退路：往「多人游戏」页的"反馈"段前插三行 ----

        /// <summary>把 rec 设置插到「多人游戏」页的"反馈/报告"之前（只在 CCL 注册失败时使用）。</summary>
        public static void WrapFeedbackDelegate()
        {
            if (_wrapped) return;
            if (_floatM != null) return;   // 已经走 CCL，别再插一遍
            try
            {
                var t = AccessTools.TypeByName("Together.SettingsMenu_Start_MultiplayerPatch");
                var f = t?.GetField("bugreportFunctionCreator", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) return;

                var original = f.GetValue(null);
                if (original == null) return;   // 由 mod 之后设置，下次再包

                var delType = original.GetType();
                var mi = typeof(ReplaySettingsPage).GetMethod(nameof(OnBeforeFeedback), BindingFlags.Static | BindingFlags.NonPublic);
                var ours = Delegate.CreateDelegate(delType, mi);
                f.SetValue(null, Delegate.Combine(ours, (Delegate)original));
                _wrapped = true;
                ReplayLog.Info(ReplayText.T("ui: 已把 rec 设置插到反馈栏之前（CCL 回退路径）"));
            }
            catch (Exception e) { ReplayLog.Warn(ReplayText.T("ui: 包装反馈委托失败 ") + e.Message); }
        }

        static void OnBeforeFeedback() { AddRows(); }

        static void AddRows()
        {
            try
            {
                var content = SettingsMenu_Start_MultiplayerPatch.content;
                if (content == null) return;

                AddSectionHeader(content, ReplayText.T("录制"));
                AddFloatRow(content, ReplayText.T("录制按钮位置 X"), ReplayText.T("0 = 最左，1 = 最右"), 0f, 1f, ReplayPlugin.SlotPosX, v =>
                {
                    ReplayPlugin.SlotPosX = v;
                    if (ReplayPlugin.SlotPosXCfg != null) ReplayPlugin.SlotPosXCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("录制按钮位置 Y"), ReplayText.T("0 = 最下，1 = 最上"), 0f, 1f, ReplayPlugin.SlotPosY, v =>
                {
                    ReplayPlugin.SlotPosY = v;
                    if (ReplayPlugin.SlotPosYCfg != null) ReplayPlugin.SlotPosYCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("录制按钮尺寸"), ReplayText.T("按钮大小倍率"), 0.4f, 3f, ReplayPlugin.SlotScale, v =>
                {
                    ReplayPlugin.SlotScale = v;
                    if (ReplayPlugin.SlotScaleCfg != null) ReplayPlugin.SlotScaleCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("界面字体缩放"), ReplayText.T("0.5 ~ 2.5，所有字号等比缩放"), 0.5f, 2.5f, ReplayPlugin.UiFontScale, v =>
                {
                    ReplayPlugin.UiFontScale = v;
                    if (ReplayPlugin.UiFontScaleCfg != null) ReplayPlugin.UiFontScaleCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("漫游最高速度"), ReplayText.T("自由漫游时左摇杆推到底的移动速度（格/秒）"), 5f, 80f, ReplayPlugin.FreeWalkSpeed, v =>
                {
                    ReplayPlugin.FreeWalkSpeed = v;
                    if (ReplayPlugin.FreeWalkSpeedCfg != null) ReplayPlugin.FreeWalkSpeedCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("缩放上限（拉近）"), ReplayText.T("最小倍率：0.1 = 很近，1 = 不拉近"), 0.1f, 1f, ReplayPlugin.ZoomMin, v =>
                {
                    ReplayPlugin.ZoomMin = v;
                    if (ReplayPlugin.ZoomMinCfg != null) ReplayPlugin.ZoomMinCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("缩放下限（拉远）"), ReplayText.T("最大倍率：1 = 不拉远，5 = 看整张图"), 1f, 5f, ReplayPlugin.ZoomMax, v =>
                {
                    ReplayPlugin.ZoomMax = v;
                    if (ReplayPlugin.ZoomMaxCfg != null) ReplayPlugin.ZoomMaxCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("缩放速度（扳机）"), ReplayText.T("扳机按到底时每秒的缩放倍率"), 1.2f, 6f, ReplayPlugin.ZoomTriggerRate, v =>
                {
                    ReplayPlugin.ZoomTriggerRate = v;
                    if (ReplayPlugin.ZoomTriggerRateCfg != null) ReplayPlugin.ZoomTriggerRateCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("缩放曲线（扳机）"), ReplayText.T("正切曲线：0.8 接近线性，1.35 轻按细"), 0.6f, 1.55f, ReplayPlugin.ZoomTriggerCurve, v =>
                {
                    ReplayPlugin.ZoomTriggerCurve = v;
                    if (ReplayPlugin.ZoomTriggerCurveCfg != null) ReplayPlugin.ZoomTriggerCurveCfg.Value = v;
                });
                AddFloatRow(content, ReplayText.T("漫游速度曲线"), ReplayText.T("正切曲线：0.8 接近线性，1.35 轻推细、推到底猛"), 0.6f, 1.55f, ReplayPlugin.FreeWalkCurve, v =>
                {
                    ReplayPlugin.FreeWalkCurve = v;
                    if (ReplayPlugin.FreeWalkCurveCfg != null) ReplayPlugin.FreeWalkCurveCfg.Value = v;
                });
                ReplayLog.Info(ReplayText.T("ui: rec 三行设置已插入（反馈栏之前）"));
            }
            catch (Exception e) { ReplayLog.Warn(ReplayText.T("ui: 插入设置失败 ") + e); }
        }

        static void AddSectionHeader(RectTransform content, string title)
        {
            try
            {
                GameObject g;
                UnityEngine.UI.Button button;
                TextMeshProUGUI text;
                SettingsMenu_Start_MultiplayerPatch.CreateSettingButton("     " + title,
                    ref SettingsMenu_Start_MultiplayerPatch.contentHeight, out g, out button, out text);

                if (text != null)
                {
                    text.fontSize += 10;
                    text.horizontalAlignment = HorizontalAlignmentOptions.Left;
                    text.color = Color.cyan;
                }
                if (button != null)
                {
                    var img = button.GetComponent<UnityEngine.UI.Image>();
                    if (img != null) img.color = Color.cyan;
                    UnityEngine.Object.Destroy(button);
                }
                if (g != null) g.name = "replay_section_" + title;
            }
            catch (Exception e) { ReplayLog.Warn(ReplayText.T("ui: 加标题失败 ") + e.Message); }
        }

        static void AddFloatRow(RectTransform content, string name, string desc,
                                float min, float max, float value, Action<float> onChange)
        {
            GameObject g = null;
            try { g = Utils.Create("Special/GameSettingFloat", content); }
            catch (Exception e) { ReplayLog.Warn(ReplayText.T("ui: 创建设置行失败 ") + e.Message); return; }
            if (g == null) return;

            var slider = g.transform.GetChild(1).GetComponent<UnityEngine.UI.Slider>();
            if (slider != null)
            {
                slider.minValue = min;
                slider.maxValue = max;
                slider.SetValueWithoutNotify(value);
                var label = g.transform.GetChild(2).GetComponent<TextMeshProUGUI>();
                if (label != null) label.text = value.ToString("0.#");
                slider.onValueChanged.AddListener(v =>
                {
                    onChange?.Invoke(v);
                    if (label != null) label.text = v.ToString("0.#");
                });
            }

            SettingsMenu_Start_MultiplayerPatch.SetupSetting(g, name, desc,
                ref SettingsMenu_Start_MultiplayerPatch.contentHeight);
            g.name = "replay_setting_" + name;
        }
    }
}
