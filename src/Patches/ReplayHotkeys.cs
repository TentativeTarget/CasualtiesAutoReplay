using System;
using System.IO;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 自带的极简 UI / 热键，不依赖游戏菜单，方便先验证链路。
    /// F5 录/停   F8 录像列表   F9 剪辑器（其余操作用面板/剪辑器按钮）
    /// </summary>
    internal sealed class ReplayHotkeys : MonoBehaviour
    {
        bool _showList;
        string[] _files = Array.Empty<string>();
        Vector2 _scroll;
        string _status = "";

        void Update()
        {
            try
            {
                // 改键由 CUCoreLib 的 Keybind 选项回调即时生效，不需要再轮询
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

                if (ReplayKeys.Down(ReplayKeys.ClipMark)) { ReplayRecorder.OnClipKey(); _status = "片段打点"; }
                if (ReplayKeys.Down(ReplayKeys.ToggleRecord)) ToggleRecord();
                if (ReplayKeys.Down(ReplayKeys.RecordPanel)) ReplayRecordUi.Toggle();
                if (ReplayKeys.Down(ReplayKeys.Lightbox)) ReplayLightboxUi.Toggle();
                if (ReplayKeys.Down(ReplayKeys.Editor)) ReplayEditorUi.Toggle();
                if (ReplayKeys.Down(ReplayKeys.PlayPause)) { if (ReplayEditorUi.Visible && ReplayPump.IsActive) ReplayPump.TogglePause(); }
                if (ReplayKeys.Down(ReplayKeys.Speed)) CycleSpeed();

                bool back = ReplayKeys.Down(ReplayKeys.Back10);
                bool fwd = ReplayKeys.Down(ReplayKeys.Forward10);
                if (ReplayPump.IsActive && (back || fwd))
                {
                    long target = (long)ReplayPump.PositionMs + (fwd ? 10000 : -10000);
                    if (target < 0) target = 0;
                    ReplayPump.Seek((uint)target);
                }

                if (ReplayKeys.Down(ReplayKeys.ReloadArt))
                {
                    if (shift && ReplayPlugin.Diagnostics) ReplayDiag.DumpResourceNames();
                    else { ReplayUiAssets.Reload(); ReplayRecordUi.SetStatus("贴图已重载"); }
                }
                // 诊断 dump 只在 [Debug] Diagnostics=true 时可用：会写文件到插件目录，
                // 正式版不该被误触发。
                if (ReplayPlugin.Diagnostics)
                {
                    if (ReplayKeys.Down(ReplayKeys.DumpScene)) { ReplayDiag.DumpSceneUi(); _status = "场景对象诊断"; }
                    if (ReplayKeys.Down(ReplayKeys.DumpResources)) { ReplayDiag.DumpResourceNames(); _status = "资源诊断"; }
                    if (ReplayKeys.Down(ReplayKeys.DumpBiomes)) { ReplayDiag.DumpBiomeSprites(); _status = "生态区图诊断"; }
                    if (ReplayKeys.Down(ReplayKeys.AnimDiag))
                    {
                        if (shift) ReplayDiag.DumpSceneUi();
                        else { ReplayMode.DumpAnimState(); _status = "动画诊断"; }
                    }
                }
                if (ReplayKeys.Down(ReplayKeys.Spectator))
                {
                    ReplaySpectator.Next();
                    _status = ReplaySpectator.TargetSummary();
                }
                // F4 = 跟随 ↔ 自由漫游（假身交给游戏 noclip 操控）；Shift+F4 = 旧自由相机（留作应急）
                if (ReplayKeys.Down(ReplayKeys.Freecam))
                {
                    if (shift) { ReplaySpectator.ToggleFreecam(); _status = "自由相机（Shift+F4）"; }
                    else { ReplayMode.ToggleFreeWalk(); _status = ReplayMode.FreeWalk ? "自由漫游" : ReplaySpectator.TargetSummary(); }
                }
                
            }
            catch (Exception e) { _status = e.Message; }
        }

        void ToggleRecord()
        {
            if (ReplayRecorder.IsRecording)
            {
                ReplayRecorder.Stop();
                _status = "录制已停止";
            }
            else if (ReplayRecorder.Start())
            {
                _status = "录制中 -> " + ReplayRecorder.CurrentPath;
            }
            else
            {
                _status = "录制启动失败（看 BepInEx 日志）";
            }
        }

        void CycleSpeed()
        {
            if (!ReplayPump.IsActive) return;
            float s = ReplayPump.Speed;
            float next = s >= 8f ? 0.25f : s * 2f;
            ReplayPump.SetSpeed(next);
            _status = "速度 " + next + "x";
        }

        void Refresh()
        {
            try { _files = ReplayPaths.List(); Array.Sort(_files); Array.Reverse(_files); }
            catch (Exception e) { _status = e.Message; }
        }

        static string Fmt(uint ms) => (ms / 60000) + ":" + ((ms / 1000) % 60).ToString("00");

        void OnGUI()
        {
            ReplayGapProbe.Mark("onGUI");
            try { OnGuiBody(); } finally { ReplayGapProbe.Mark("onGuiEnd"); }
        }

        void OnGuiBody()
        {
            // 绑定选择框必须在设置页也能用：放到 overlay 开关之前画。
            DrawPadPicker();

            if (!ReplayPlugin.ShowOverlay) return;

            // 光箱打开时只画光箱：录制槽位/剪辑器会被透过面板看到，看成"残留的线"
            if (ReplayLightboxUi.Visible)
            {
                ReplayLightboxUi.Draw();
                return;
            }

            ReplayRecordUi.Draw();
            ReplayEditorUi.Draw();
        }

        /// <summary>点手柄标注框后弹出的动作选择列表。</summary>
        static void DrawPadPicker()
        {
            int sel = ReplayPadBind.Selecting;
            if (sel < 0) return;
            try
            {
                float sc = Mathf.Max(1f, Screen.height / 1080f);
                var acts = ReplayPadBind.Actions;
                float w = 360f * sc, rowH = 34f * sc;
                float h = (acts.Length + 2) * rowH + 46f * sc;
                var box = new Rect((Screen.width - w) / 2f, (Screen.height - h) / 2f, w, h);

                try { UIBullshit._GUI_9SlicePanel(box, 0.28f, 0.97f, false, UIBullshit.unscaled_uiBlockSmall); }
                catch { GUI.Box(box, GUIContent.none); }

                var st = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(16 * sc) };
                if (ReplayUiAssets.GameFont != null) st.font = ReplayUiAssets.GameFont;
                st.normal.textColor = Color.white;
                GUI.Label(new Rect(box.x + 12 * sc, box.y + 8 * sc, box.width - 24 * sc, 24 * sc),
                    ReplayText.T("选择要绑定的动作") + "  #" + sel, st);

                float y = box.y + 40 * sc;
                for (int i = 0; i < acts.Length; i++)
                {
                    var r = new Rect(box.x + 10 * sc, y, box.width - 20 * sc, rowH - 4 * sc);
                    // 用 ZhOf 而不是 .Zh：切英文时这里也要跟着翻译（NKL 2026-12-04）
                    if (GUI.Button(r, ReplayPadBind.ZhOf(acts[i].Id), st))
                    {
                        ReplayLog.Info("pad bind: #" + sel + " → " + (string.IsNullOrEmpty(acts[i].Id) ? "（空）" : acts[i].Id));
                        ReplayPadBind.Set(sel, acts[i].Id);
                        ReplayPadBind.Selecting = -1;
                        break;
                    }
                    y += rowH;
                }

                var cancel = new Rect(box.x + 10 * sc, box.y + h - 42 * sc, box.width - 20 * sc, 32 * sc);
                if (GUI.Button(cancel, ReplayText.T("取消"), st)) ReplayPadBind.Selecting = -1;
            }
            catch { }
        }
    }
}
