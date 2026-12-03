using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 回放的"看片"输入：视角缩放（滚轮 / 手柄肩键）和手柄按键映射。
    ///
    /// 缩放为什么不直接改 Camera.orthographicSize 就走人：游戏自己每帧会按速度/瞄准改它，
    /// 所以我们挂在 Camera.onPreCull（所有脚本都跑完、真正渲染前）用"基准值 × 倍率"覆盖一次；
    /// 退出回放时把基准值写回去。
    /// </summary>
    internal static class ReplayView
    {
        public static float Scale = 1f;          // 实际写进相机的值（平滑跟随 target）
        static float _target = 1f;               // 输入改的是它
        public static float Target { get { return _target; } }

        /// <summary>输入侧统一入口：只改目标值，真正的缩放由 SmoothZoom 每帧逼近。</summary>
        public static void Nudge(float factor)
        {
            _target = Mathf.Clamp(_target * factor, ReplayPlugin.ZoomMin, ReplayPlugin.ZoomMax);
        }

        public static void ResetZoom()
        {
            _target = 1f;
        }

        /// <summary>每帧把 Scale 平滑逼近 target（帧率无关的指数逼近）。</summary>
        static void SmoothZoom()
        {
            float rate = Mathf.Max(0.5f, ReplayPlugin.ZoomSmoothRate);
            if (Mathf.Abs(Scale - _target) < 0.0005f) { Scale = _target; return; }
            Scale = Mathf.Lerp(Scale, _target, 1f - Mathf.Exp(-rate * Time.unscaledDeltaTime));
            if (Mathf.Abs(Scale - _target) < 0.002f) Scale = _target;
        }
        static float _baseOrtho = -1f;
        static Camera _cam;
        static bool _hooked;
        static bool _padLogged;
        static readonly HashSet<KeyCode> _padDown = new HashSet<KeyCode>();
        static int _padProbe;
        static int _scrollProbe;

        /// <summary>我们自己在读手柄按键时置真——补丁据此放行，别把插件自己的读取挡掉。</summary>
        public static bool Reading;

        /// <summary>缩放时暂停模组的区块休眠（否则远处地块的 tilemap 渲染器是关的，拉远就一片空）。</summary>
        public static bool SuppressChunkSleep => ReplayPump.IsActive && ReplayPlugin.ZoomEnabled && Scale > 1.02f;
        static bool _suppressWas;

        /// <summary>进入"拉远"状态时把已经睡着的 tilemap 渲染器都叫醒（ChunkSleep 只管地块和物件，灯光实体不受影响）。</summary>
        static float _nextChunkRefresh;

        /// <summary>拉远时视野内的 chunk 没人去刷 → 网格是空的（表现为直边缺口）。
        /// 每秒对视野覆盖到的区块补一次 WorldGeneration.UpdateChunk。</summary>
        static void RefreshVisibleChunks()
        {
            if (!ReplayPump.IsActive) return;
            if (Mathf.Approximately(Scale, 1f)) return;
            if (Time.unscaledTime < _nextChunkRefresh) return;
            _nextChunkRefresh = Time.unscaledTime + 1f;
            try
            {
                var cam = _cam != null ? _cam : Camera.main;
                var w = WorldGeneration.world;
                if (cam == null || w == null || !w.worldExists || w.generatingWorld) return;

                int cs = WorldGeneration.CHUNKSIZE;
                float halfH = cam.orthographicSize;
                float halfW = halfH * cam.aspect;
                Vector3 c = cam.transform.position;
                int x0 = Mathf.FloorToInt((c.x - halfW) / cs) - 1;
                int x1 = Mathf.FloorToInt((c.x + halfW) / cs) + 1;
                int y0 = Mathf.FloorToInt((c.y - halfH) / cs) - 1;
                int y1 = Mathf.FloorToInt((c.y + halfH) / cs) + 1;
                int n = 0;
                for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                {
                    if (n >= 400) break;
                    try { w.UpdateChunk(new Vector2Int(x, y)); n++; } catch { }
                }
                if (_chunkRefreshLogs++ < 6)
                    ReplayLog.Info("replay: 拉远补刷区块 " + n + " 个（" + x0 + "," + y0 + " → " + x1 + "," + y1 + "）");
            }
            catch { }
        }

        static int _chunkRefreshLogs;

        // ---- 视野遮罩（PlayerCamera.HandleLineOfSight → VisionMask.UpdateMask）----
        // 它按射线算出的视线多边形遮住墙背后的区域；拉远看全局时这些遮挡没意义，直接关掉。
        static UnityEngine.Renderer _visionMaskR;
        static float _nextMaskLook;

        static bool _matDumped;

        // [Debug] ScreenOverride 解析结果：参数名 → 值
        static string _ovRaw;
        static readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, float>> _ov =
            new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, float>>();

        /// <summary>按配置把屏幕材质参数强写一遍（在 HandleScreenShaders 之后调用）。</summary>
        public static void ApplyScreenOverrides(PlayerCamera pc)
        {
            try
            {
                string raw = ReplayPlugin.ScreenOverride ?? "";
                if (raw.Length == 0) return;
                if (raw != _ovRaw)
                {
                    _ovRaw = raw;
                    _ov.Clear();
                    foreach (var part in raw.Split(';'))
                    {
                        var kv = part.Split('=');
                        if (kv.Length != 2) continue;
                        float f;
                        if (float.TryParse(kv[1], System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out f))
                            _ov.Add(new System.Collections.Generic.KeyValuePair<string, float>(kv[0].Trim(), f));
                    }
                    ReplayLog.Info("replay: 屏幕参数强写 " + _ov.Count + " 项");
                }
                if (_ov.Count == 0) return;
                var fi = typeof(PlayerCamera).GetField("mainScreenPass",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var mat = fi != null ? fi.GetValue(pc) as Material : null;
                if (mat == null) return;
                for (int i = 0; i < _ov.Count; i++)
                {
                    var k = _ov[i];
                    if (!mat.HasProperty(k.Key)) continue;
                    try { mat.SetFloat(k.Key, k.Value); } catch { }
                }
            }
            catch { }
        }

        /// <summary>把 PlayerCamera.mainScreenPass 这个屏幕材质的参数全 dump 一次（查黑暗遮罩用）。</summary>
        static void DumpScreenMaterial()
        {
            if (_matDumped || !ReplayPump.IsActive) return;
            _matDumped = true;
            try
            {
                var pc = PlayerCamera.main;
                if (pc == null) { _matDumped = false; return; }
                // 先把 PlayerCamera 上所有 Material 字段列出来，看哪个真的带 _PlayerPos（屏幕 pass）
                var bfs = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                Material mat = null;
                foreach (var f2 in typeof(PlayerCamera).GetFields(bfs))
                {
                    if (f2.FieldType != typeof(Material)) continue;
                    var mm = f2.GetValue(pc) as Material;
                    if (mm == null) { ReplayLog.Info("replay: 材质字段 " + f2.Name + " = null"); continue; }
                    var s2 = mm.shader;
                    int cnt = s2 != null ? s2.GetPropertyCount() : -1;
                    ReplayLog.Info("replay: 材质字段 " + f2.Name + " → " + (s2 != null ? s2.name : "?")
                        + " props=" + cnt
                        + " _Pain=" + mm.HasProperty("_Pain")
                        + " _BrightMult=" + mm.HasProperty("_BrightMult")
                        + " _PlayerPos=" + mm.HasProperty("_PlayerPos"));
                    if (mat == null && mm.HasProperty("_PlayerPos")) mat = mm;
                    if (mat == null && f2.Name == "mainScreenPass") mat = mm;
                }
                if (mat == null) { ReplayLog.Warn("replay: 没找到屏幕材质"); return; }
                var sh = mat.shader;
                ReplayLog.Info("replay: 屏幕着色器 " + (sh != null ? sh.name : "?") + "，参数（按 HandleScreenShaders 里出现的名字逐个读）：");
                // ShaderGraph 的 GetPropertyCount 返回 0，只能按名字读
                var names = new string[] {
                    "_Pain", "_LowOxyAmt", "_BloodAmount", "_Stamina", "_Consciousness", "_FrostAmount",
                    "_OverheatAmount", "_BadFocusAmount", "_InsanityFX", "_BrightMult", "_PlayerPos",
                    "_Dirtyness", "_SaturationMult", "_Brightness", "_PosterizeSteps", "_NightVisAmount",
                    "_BlurIntensity", "_HungerIntensity", "_DropletAmount", "_SicknessAmount", "_Insanity",
                    "_Intensity", "_Distort", "_FlipScreen", "_EyeDamage", "_BrainDamage", "_Bloodloss",
                    "_Pos", "_DirectionMult", "_RadAmount", "_Darkness", "_LightRadius", "_VisionRadius",
                };
                for (int i = 0; i < names.Length; i++)
                {
                    string pn = names[i];
                    if (!mat.HasProperty(pn)) continue;
                    string val = "";
                    try { val = mat.GetFloat(pn).ToString("0.000"); } catch { }
                    if (string.IsNullOrEmpty(val)) { try { val = mat.GetVector(pn).ToString("0.00"); } catch { } }
                    ReplayLog.Info("  " + pn + " = " + val);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: dump 屏幕材质失败 " + e.Message); }
        }

        static bool _darkUiDone;

        /// <summary>实验：关掉全屏暗色 UI（GlobalDark 的黑图 / 昏迷暗角），判断黑区是不是 UI 遮罩。</summary>
        static void ApplyDarkUiTest()
        {
            if (!ReplayPlugin.HideDarkUi || !ReplayPump.IsActive) return;
            try
            {
                int n = 0;
                var bfs = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var gd = UnityEngine.Object.FindObjectOfType<GlobalDark>();
                if (gd != null)
                {
                    var fi = typeof(GlobalDark).GetField("image", bfs);
                    var img = fi != null ? fi.GetValue(gd) as UnityEngine.UI.Image : null;
                    if (img != null && img.enabled) { img.enabled = false; n++; }
                }
                var pc = PlayerCamera.main;
                if (pc != null)
                {
                    var f2 = typeof(PlayerCamera).GetField("consciousnessVignette", bfs);
                    var img2 = f2 != null ? f2.GetValue(pc) as UnityEngine.UI.Image : null;
                    if (img2 != null && img2.enabled) { img2.enabled = false; n++; }
                }
                if (n > 0 && !_darkUiDone) { _darkUiDone = true; ReplayLog.Info("replay: 已关掉 " + n + " 个全屏暗色 UI（实验）"); }
            }
            catch { }
        }

        static float _nextKillUi;
        static int _killUiCount;

        /// <summary>实验：回放时把所有 Canvas 关掉（含未激活对象），判断黑区是不是 UI 图层。</summary>
        static void KillAllUi()
        {
            if (!ReplayPlugin.KillAllUi || !ReplayPump.IsActive) return;
            if (Time.unscaledTime < _nextKillUi) return;
            _nextKillUi = Time.unscaledTime + 0.5f;
            int n = 0;
            try
            {
                foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
                {
                    if (c == null || c.gameObject == null) continue;
                    if (!c.gameObject.scene.IsValid()) continue;
                    if (!c.enabled) continue;
                    c.enabled = false;
                    n++;
                }
            }
            catch { }
            if (n > 0) { _killUiCount += n; ReplayLog.Info("replay: 关掉 " + n + " 个 Canvas（累计 " + _killUiCount + "，实验）"); }
        }

        static float _nextZoomDiag;
        static int _zoomRectLogs;

        /// <summary>拉远时每 2 秒采样一次：视野矩形内 worldBlocks 有多少非空、地块渲染器开关数量。</summary>
        static bool _allChunksUpdated;

        /// <summary>实验：拉远时把整张图 16×16 个区块各 UpdateChunk 一次，看黑区是否被填上。</summary>
        static void ForceUpdateAllChunksOnce()
        {
            if (!ReplayPlugin.ForceUpdateAllChunks || _allChunksUpdated || !ReplayPump.IsActive) return;
            if (Mathf.Approximately(Scale, 1f)) return;
            _allChunksUpdated = true;
            int n = 0;
            float t0 = Time.realtimeSinceStartup;
            try
            {
                var w = WorldGeneration.world;
                if (w == null) { _allChunksUpdated = false; return; }
                int dim = (int)(w.width / WorldGeneration.CHUNKSIZE);
                for (int x = 0; x < dim; x++)
                for (int y = 0; y < dim; y++)
                {
                    try { w.UpdateChunk(new Vector2Int(x, y)); n++; } catch { }
                }
            }
            catch { }
            ReplayLog.Info("replay: 全图强制 UpdateChunk " + n + " 个，耗时 " + ((Time.realtimeSinceStartup - t0) * 1000f).ToString("0") + "ms");
        }

        static void ZoomDiag()
        {
            if (!ReplayPump.IsActive) return;
            if (Mathf.Approximately(Scale, 1f)) return;
            if (Time.unscaledTime < _nextZoomDiag) return;
            _nextZoomDiag = Time.unscaledTime + 2f;
            try
            {
                var cam = _cam != null ? _cam : Camera.main;
                var w = WorldGeneration.world;
                if (cam == null || w == null) return;
                // 取证：视口/世界尺寸/视线开关。黑框到底是"视口被裁"、"视野超出世界"还是"视线网格"，
                // 这一行就能分出来（rect=(0,0,1,1) 且 半宽<world/2 就都不是）。
                if (_zoomRectLogs++ < 20)
                    ReplayLog.Info("replay: 视野 rect=" + cam.rect.ToString("0.000")
                        + " pixelRect=" + cam.pixelRect
                        + " ortho=" + cam.orthographicSize.ToString("0.0")
                        + " aspect=" + cam.aspect.ToString("0.00")
                        + " 半宽=" + (cam.orthographicSize * cam.aspect).ToString("0.0")
                        + " 半高=" + cam.orthographicSize.ToString("0.0")
                        + " world=" + w.width + "x" + w.height
                        + " 视线=" + WorldGeneration.lineOfSightEnabled
                        + " scale=" + Scale.ToString("0.00"));
                var tiles = Together.WorldChunkSync.worldBlocks;
                if (tiles == null) return;

                float halfH = cam.orthographicSize;
                float halfW = halfH * cam.aspect;
                Vector3 c = cam.transform.position;
                Vector2Int b0 = w.WorldToBlockPos(new Vector2(c.x - halfW, c.y - halfH));
                Vector2Int b1 = w.WorldToBlockPos(new Vector2(c.x + halfW, c.y + halfH));

                int wx = tiles.GetLength(0), wy = tiles.GetLength(1);
                int nz = 0, tot = 0;
                System.Text.StringBuilder ids = new System.Text.StringBuilder();
                var hist = new System.Collections.Generic.Dictionary<int, int>();
                for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                {
                    int x = Mathf.Clamp(b0.x + (b1.x - b0.x) * i / 8, 0, wx - 1);
                    int y = Mathf.Clamp(b0.y + (b1.y - b0.y) * j / 8, 0, wy - 1);
                    int v = tiles[x, y];
                    tot++;
                    if (v != 0) nz++;
                    int k2;
                    hist.TryGetValue(v, out k2);
                    hist[v] = k2 + 1;
                }
                foreach (var kv in hist) ids.Append(kv.Key).Append("×").Append(kv.Value).Append(' ');

                int on = 0, off = 0;
                foreach (var tr in UnityEngine.Object.FindObjectsOfType<UnityEngine.Tilemaps.TilemapRenderer>())
                {
                    if (tr == null) continue;
                    if (tr.enabled) on++; else off++;
                }

                // 地块网格：tilemap 里到底有没有瓦片（worldBlocks 有数据不代表 tilemap 建了网格）
                int tms = 0, tmEmpty = 0, tileSum = 0;
                try
                {
                    foreach (var tmr in UnityEngine.Object.FindObjectsOfType<UnityEngine.Tilemaps.TilemapRenderer>())
                    {
                        if (tmr == null) continue;
                        tms++;
                        var tm = tmr.GetComponent<UnityEngine.Tilemaps.Tilemap>();
                        if (tm == null) { tmEmpty++; continue; }
                        int tc = 0;
                        try { tc = tm.GetUsedTilesCount(); } catch { }
                        if (tc == 0) tmEmpty++; else tileSum += tc;
                    }
                }
                catch { }

                // 真正有用的指标：每个 chunk 的 tilemap 渲染包围盒是不是 0（0 = 网格里没东西）
                int zeroBox = 0, bigBox = 0;
                try
                {
                    foreach (var tmr in UnityEngine.Object.FindObjectsOfType<UnityEngine.Tilemaps.TilemapRenderer>())
                    {
                        if (tmr == null) continue;
                        var b = tmr.bounds;
                        if (b.size.x * b.size.y < 0.01f) zeroBox++;
                        else bigBox++;
                    }
                }
                catch { }
                ReplayLog.Info("replay: 地块包围盒 空=" + zeroBox + " 有内容=" + bigBox);

                int back = 0, backOn = 0;
                try
                {
                    foreach (var sr in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
                    {
                        if (sr == null || sr.gameObject == null) continue;
                        if (sr.gameObject.name.IndexOf("ChunkBack", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        back++;
                        if (sr.enabled) backOn++;
                    }
                }
                catch { }

                ReplayLog.Info("replay: 地块网格 tilemap=" + tms + " 空的=" + tmEmpty + " 瓦片总数=" + tileSum
                    + " | 背景墙 ChunkBack=" + back + "（开=" + backOn + "）");

                ReplayLog.Info("replay: 拉远采样 视野块=(" + b0.x + "," + b0.y + ")-(" + b1.x + "," + b1.y + ")"
                    + " 非空=" + nz + "/" + tot + " 瓦片值=" + ids.ToString().Trim()
                    + " 地块渲染器 开=" + on + " 关=" + off);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 拉远采样失败 " + e.Message); }
        }

        // ---- 自由漫游：左摇杆直接推 noClipPos ----
        // 游戏的 noclip 读的是键盘 WASD（不是 Input.GetAxis），注入轴没用；
        // 但它每帧会把假身摆到 ConsoleScript.noClipPos，所以我们改这个坐标就行。
        static int _fwLogs;

        static void FreeWalkStick()
        {
            if (!ReplayPump.IsActive || !ReplayMode.FreeWalk) return;
            try
            {
                float x, y;
                if (!ReplayPadHid.TryStick(out x, out y)) return;
                if (x == 0f && y == 0f) return;
                var cs = ConsoleScript.instance;
                if (cs == null || !cs.noClip) return;
                // 正切曲线：轻推细调、推到底快，中间连续无台阶。
                //   f(m) = tan(m·a) / tan(a)，m = 摇杆偏离量(0..1)，a 越大越"前段细腻、后段爆发"
                float m = Mathf.Sqrt(x * x + y * y);
                if (m > 1f) m = 1f;
                float a = ReplayPlugin.FreeWalkCurve;
                if (a < 0.1f) a = 0.1f;
                float curved = Mathf.Tan(m * a) / Mathf.Tan(a);
                float sp = ReplayPlugin.FreeWalkSpeed * curved;
                var dir = new Vector2(x, y) / Mathf.Max(0.0001f, Mathf.Sqrt(x * x + y * y));
                var p = cs.noClipPos;
                p.x += dir.x * sp * Time.unscaledDeltaTime;
                p.y += dir.y * sp * Time.unscaledDeltaTime;
                cs.noClipPos = p;
                if (_fwLogs++ % 90 == 0)
                    ReplayLog.Info("replay: 摇杆漫游 x=" + x.ToString("0.00") + " y=" + y.ToString("0.00")
                        + " noClip=" + cs.noClip + " pos=" + p.ToString("0.0"));
            }
            catch (Exception e) { if (ReplayPlugin.Diagnostics) ReplayLog.Warn("replay: 摇杆漫游失败 " + e.Message); }
        }

        // ---- 拉远去黑框（[Replay] ZoomFrame）----
        // 场景里有一组四块精灵 left/right/up/down（Top 层、sortingOrder=32767、各 64 厚），
        // 拼成一个以"相机位置"为中心的 174×174 方框 —— 这就是缩放后那圈跟着屏幕走的黑框。
        // 拉远时把它们按缩放推开/放大是不现实的（它们是屏幕空间感的固定框），直接隐藏，拉回 1 倍还原。
        static readonly List<SpriteRenderer> _frameRs = new List<SpriteRenderer>();
        static int _frameLogs;

        static bool IsZoomFrame(SpriteRenderer sr, Vector3 camPos)
        {
            if (sr.sortingLayerName != "Top") return false;
            if (sr.sortingOrder < 30000) return false;
            var b = sr.bounds;
            float w = b.size.x, h = b.size.y;
            bool shape = (Mathf.Abs(w - 64f) < 8f && Mathf.Abs(h - 174f) < 24f)
                      || (Mathf.Abs(h - 64f) < 8f && Mathf.Abs(w - 174f) < 24f);
            if (!shape) return false;
            return Mathf.Abs(b.center.x - camPos.x) < 300f && Mathf.Abs(b.center.y - camPos.y) < 300f;
        }

        static void ApplyZoomFrame()
        {
            if (!ReplayPump.IsActive) return;
            try
            {
                var cam = _cam != null ? _cam : Camera.main;
                if (cam == null) return;
                Vector3 cp = cam.transform.position;

                // 每 2 秒重新扫一遍（seek 会换场景对象）
                if (_frameRs.Count == 0 || Time.unscaledTime >= _nextFrameScan)
                {
                    _nextFrameScan = Time.unscaledTime + 2f;
                    _frameRs.Clear();
                    foreach (var sr in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                    {
                        if (sr == null || sr.gameObject == null) continue;
                        if (!sr.gameObject.scene.IsValid()) continue;
                        if (!IsZoomFrame(sr, cp)) continue;
                        _frameRs.Add(sr);
                    }
                    if (_frameLogs++ < 3 && _frameRs.Count > 0)
                    {
                        var sb = new System.Text.StringBuilder();
                        foreach (var sr in _frameRs)
                            sb.Append(" | ").Append(sr.gameObject.name)
                              .Append(" 父=").Append(sr.transform.parent != null ? sr.transform.parent.name : "-")
                              .Append(" 本地=").Append(sr.transform.localPosition.ToString("0"))
                              .Append(" bounds=").Append(sr.bounds.center.ToString("0")).Append('/').Append(sr.bounds.size.ToString("0"));
                        ReplayLog.Info("replay: 黑框找到 " + _frameRs.Count + " 块：" + sb);
                    }
                }

                bool hide = Scale > 1.02f;
                foreach (var sr in _frameRs)
                {
                    if (sr == null) continue;
                    if (sr.enabled == !hide) continue;
                    sr.enabled = !hide;
                }
            }
            catch (Exception e) { if (_frameLogs++ < 3) ReplayLog.Warn("replay: 黑框处理失败 " + e.Message); }
        }

        static float _nextFrameScan;

        static void ApplyVisionMask()
        {
            try
            {
                // 遮罩对象可能是 inactive / 每次换场景重建的，用 FindObjectsOfTypeAll 且每秒重试
                if (_visionMaskR == null && Time.unscaledTime >= _nextMaskLook)
                {
                    _nextMaskLook = Time.unscaledTime + 1f;
                    var vms = Resources.FindObjectsOfTypeAll<VisionMask>();
                    for (int i = 0; i < vms.Length; i++)
                    {
                        var vm = vms[i];
                        if (vm == null || vm.gameObject == null) continue;
                        var r = vm.GetComponent<UnityEngine.Renderer>();
                        if (r == null) continue;
                        _visionMaskR = r;
                        ReplayLog.Info("replay: 找到视野遮罩 " + r.gameObject.name + "#" + r.gameObject.GetInstanceID());
                        break;
                    }
                }
                if (_visionMaskR == null) return;
                bool show = Mathf.Approximately(Scale, 1f);
                if (_visionMaskR.enabled != show) _visionMaskR.enabled = show;
            }
            catch { }
        }

        static void WakeTilemaps()
        {
            int n = 0;
            try
            {
                // 注意：休眠可能是把 chunk 的 GameObject 整个 SetActive(false)，
                // 只打开 renderer 是不够的 → 用 FindObjectsOfTypeAll（含未激活）连物体一起激活。
                foreach (var tr in Resources.FindObjectsOfTypeAll<UnityEngine.Tilemaps.TilemapRenderer>())
                {
                    if (tr == null || tr.gameObject == null) continue;
                    bool did = false;
                    if (!tr.gameObject.activeSelf) { tr.gameObject.SetActive(true); did = true; }
                    if (!tr.enabled) { tr.enabled = true; did = true; }
                    if (did) n++;
                }
            }
            catch { }
            if (n > 0) ReplayLog.Info("replay: 拉远视野，叫醒 " + n + " 个地块渲染器");
        }

        /// <summary>开/关剪辑器（F9）的手柄键：PS 的 B/Circle、Xbox 的 B，永远是我们的。
        /// 其余手柄键按用户 2026-12-02 的要求分情况：面板开着才拦，面板关着直接漏给游戏。</summary>
        /// <summary>Unity 手柄键号 → 面板绑定表里的编号（没对应返回 0）。</summary>
        public static int PadIdOfKey(int key)
        {
            switch (key)
            {
                case 0: return 7;    // ×
                case 1: return 6;    // ○
                case 2: return 8;    // □
                case 3: return 5;    // △
                case 4: return 15;   // L1
                case 5: return 16;   // R1
                case 8: return 13;   // Share / Create
                case 9: return 14;   // Options
                default: return 0;
            }
        }

        /// <summary>补丁用：这个手柄键现在该不该从游戏手里抢过来。
        /// 规则（NKL 2026-12-04）：**绑了哪个键，那个键就归我们**；没绑定的原样漏给游戏。
        /// 不再有"某个键固定是 F9"的特殊通道。</summary>
        public static bool ShouldBlockPadKey(int key)
        {
            if (!ReplayPlugin.BlockPadForGame || !ReplayPump.IsActive || Reading) return false;
            int id = PadIdOfKey(key);
            if (id <= 0) return false;
            return !string.IsNullOrEmpty(ReplayPadBind.Get(id));
        }

        /// <summary>PS 构型的按键名（Unity 旧输入系统的编号：0=× 1=○ 2=□ 3=△ 4=L1 5=R1 6=L2 7=R2 8=Share 9=Options）。</summary>
        static string PadName(int i)
        {
            switch (i)
            {
                // 这台机器上 Steam 套了一层 XInput 模拟 → 编号按 Xbox 顺序，物理键对应关系如下：
                // 0=A=×  1=B=○  2=X=□  3=Y=△
                case 0: return "× Cross(A)";
                case 1: return "○ Circle(B)";
                case 2: return "□ Square(X)";
                case 3: return "△ Triangle(Y)";
                case 4: return "L1";
                case 5: return "R1";
                case 6: return "L2";
                case 7: return "R2";
                case 8: return "Share/Select";
                case 9: return "Options/Start";
                case 10: return "L3";
                case 11: return "R3";
                case 12: return "PS";
                default: return "键" + i;
            }
        }

        /// <summary>我们在面板打开时会响应的手柄键（0=× 1=○ 2=□ 3=△ 4=L1 5=R1 6/8=Share 7/9=Options）。</summary>
        static bool IsOurPadKey(int key)
        {
            int id = PadIdOfKey(key);
            return id > 0 && !string.IsNullOrEmpty(ReplayPadBind.Get(id));
        }

        /// <summary>健康面板（WoundView）：游戏自己会因 cutscene / body 已死而拒绝打开，
        /// 漫游/观战之后 cam.body 常常不是"活着的焦点身体"，于是按键没反应。
        /// 这里先把面板数据源补成可用身体，实在不行就绕过游戏守卫直接开关（NKL 2026-12-04）。</summary>
        /// <summary>挑一个"模组认为还在"的身体：带 NetBody 且 syncBody 非空。
        /// 回放里的裸 Body 没有 NetBody，模组每帧都会判 HealthTargetGone 并强行关面板。</summary>
        static Body PickHealthBody(Body fallback)
        {
            try
            {
                var all = Resources.FindObjectsOfTypeAll<Body>();
                Body best = null;
                foreach (var b in all)
                {
                    if (b == null || b.gameObject == null || !b.gameObject.scene.IsValid()) continue;
                    if (!b.alive) continue;
                    foreach (var c in b.GetComponents<Component>())
                    {
                        if (c == null) continue;
                        var t = c.GetType();
                        if (t.Name != "NetBody") continue;
                        var f = t.GetField("syncBody", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        if (f == null) break;
                        if (f.GetValue(c) != null) return b;   // 有同步数据的最稳
                        if (best == null) best = b;
                        break;
                    }
                }
                if (best != null) return best;
            }
            catch { }
            return fallback;
        }

        public static void ToggleHealthPanel()
        {
            try
            {
                var cam = PlayerCamera.main;
                if (cam == null || cam.woundView == null) return;
                var wv = cam.woundView.GetComponent<WoundView>();
                bool open = !cam.woundView.activeSelf;

                if (open && wv != null)
                {
                    Body b = cam.body;
                    if (b == null || !b.alive) b = ReplaySpectator.Current;
                    if (b == null || !b.alive) b = ReplayMode.ShellBody;
                    b = PickHealthBody(b);
                    if (b != null) wv.body = b;
                }

                // 先走游戏自己的方法（带音效、mainView、模组同步）；失败再手动兜底。
                // Together 的 Prefix 在 HealthTargetGone()（身体没有 NetBody）时会 return false
                // 把这次调用吞掉，所以用"状态有没有变"来判断它是不是没干活。
                bool before = cam.woundView.activeSelf;
                bool viaGame = false;
                try
                {
                    cam.ToggleWoundView(true);
                    viaGame = cam.woundView.activeSelf != before;
                }
                catch { viaGame = false; }

                if (!viaGame)
                {
                    cam.woundView.SetActive(open);
                    if (open && wv != null)
                    {
                        try { wv.UpdateView(); } catch { }
                        try { wv.timeOpen = 0f; } catch { }
                    }
                    try { if (cam.mainView != null) cam.mainView.SetActive(!cam.mainView.activeSelf); } catch { }
                }
                ReplayLog.Info("health: " + (viaGame ? "游戏方法" : "手动") + " open=" + open
                    + " body=" + (wv != null && wv.body != null ? wv.body.name : "-"));
            }
            catch (Exception e) { ReplayLog.Warn("health: " + e.Message); }
        }

        public static void ResetForReplay()
        {
            _suppressWas = false;
            _nextMaskLook = 0f;
            _visionMaskR = null;
            _baseByCam.Clear();
            Scale = 1f;
            _target = 1f;
            _baseOrtho = -1f;
            _cam = null;
            _padDown.Clear();
            _padHidDown.Clear();
            _touchClickWas = false;
        }

        public static void Tick()
        {
            try
            {
                if (!ReplayPump.IsActive)
                {
                    if (_hooked) Restore();
                    return;
                }
                if (!_hooked) { _hooked = true; Camera.onPreCull += OnPreCull; }
                EnsureCamera();
                bool sup = SuppressChunkSleep;
                if (sup != _suppressWas) { _suppressWas = sup; if (sup) WakeTilemaps(); }
                RefreshVisibleChunks();
                ApplyVisionMask();
                DumpScreenMaterial();
                ApplyDarkUiTest();
                KillAllUi();
                ZoomDiag();
                ForceUpdateAllChunksOnce();
                ApplyZoomFrame();     // 拉远时隐藏那块四片拼的黑框
                FreeWalkStick();      // 自由漫游：左摇杆（正切曲线）推假身
            ReplayPadCursor.Tick();   // 右摇杆 → 鼠标指针
            ReplayPadCursor.TickTouchpad();   // 触摸板 → 绝对定位指针 + 左键
                MouseZoom();          // 滚轮只改目标值
                SmoothZoom();         // 每帧把 Scale 平滑逼近目标值
                Pad();
            }
            catch (Exception e) { if (ReplayPlugin.Diagnostics) ReplayLog.Warn("view: " + e.Message); }
        }

        static void Restore()
        {
            _hooked = false;
            try { Camera.onPreCull -= OnPreCull; } catch { }
            try { if (_cam != null && _baseOrtho > 0f) _cam.orthographicSize = _baseOrtho; } catch { }
            _baseOrtho = -1f;
        }

        static int _camLogs;

        static void EnsureCamera()
        {
            if (_cam != null) return;
            try
            {
                var pc = PlayerCamera.main;
                if (pc != null) _cam = pc.GetComponent<Camera>();
                if (_cam == null) _cam = Camera.main;
                if (_camLogs++ < 3)
                    ReplayLog.Info("replay: 缩放相机 = " + (_cam != null ? _cam.gameObject.name + "#" + _cam.GetInstanceID()
                        + " ortho=" + _cam.orthographic + " size=" + _cam.orthographicSize.ToString("0.0") : "null")
                        + " | PlayerCamera.main=" + (pc != null ? pc.gameObject.name : "null"));
            }
            catch (Exception e) { if (_camLogs++ < 3) ReplayLog.Warn("replay: 找相机失败 " + e.Message); _cam = Camera.main; }
        }

        static void OnPreCull(Camera cam) { ApplyZoomTo(cam); }

        static int _camProbe;
        static int _endProbe;

        /// <summary>渲染完再看一眼：size 和投影矩阵 m11（正交相机 m11 = 1/orthoSize）是否真用了我们的值。</summary>
        static void OnEndCamera(UnityEngine.Rendering.ScriptableRenderContext ctx, Camera cam)
        {
            try
            {
                if (!Mathf.Approximately(Scale, 1f) && _endProbe++ < 8)
                {
                    var m = cam.projectionMatrix;
                    ReplayLog.Info("replay: 渲染后 #" + cam.GetInstanceID() + " size=" + cam.orthographicSize.ToString("0.0")
                        + " m11=" + m.m11.ToString("0.0000") + "（1/22.5=" + (1f / 22.5f).ToString("0.0000")
                        + "，1/" + cam.orthographicSize.ToString("0.0") + "=" + (1f / cam.orthographicSize).ToString("0.0000") + "）scale=" + Scale.ToString("0.00"));
                }
            }
            catch { }
        }

        static void OnBeginCamera(UnityEngine.Rendering.ScriptableRenderContext ctx, Camera cam)
        {
            try
            {
                if (_camProbe++ < 12)
                    ReplayLog.Info("replay: 渲染相机 " + cam.gameObject.name + "#" + cam.GetInstanceID()
                        + " ortho=" + cam.orthographic + " size=" + cam.orthographicSize.ToString("0.0")
                        + " depth=" + cam.depth + " target=" + (cam.targetTexture != null ? cam.targetTexture.name : "屏幕")
                        + " culling=" + cam.cullingMask);
            }
            catch { }
            ApplyZoomTo(cam);
            try
            {
                if (!Mathf.Approximately(Scale, 1f) && _camProbe < 40)
                {
                    var m = cam.projectionMatrix;
                    ReplayLog.Info("replay: 渲染前 #" + cam.GetInstanceID() + " size=" + cam.orthographicSize.ToString("0.0") + " m11=" + m.m11.ToString("0.0000"));
                }
            }
            catch { }
        }

        /// <summary>每帧（LateUpdate 末尾 / 渲染前）把缩放写回相机。</summary>
        static void ApplyZoom()
        {
            try
            {
                if (_cam != null) ApplyZoomTo(_cam);
                else ApplyZoomTo(Camera.main);
            }
            catch { }
        }

        static int _zoomLogs;

        // 每台相机各自的基准值（回放里有主相机，也可能有 UI/渲染纹理相机）
        static readonly Dictionary<int, float> _baseByCam = new Dictionary<int, float>();

        static void ApplyZoomTo(Camera cam)
        {
            if (!ReplayPump.IsActive || !ReplayPlugin.ZoomEnabled) return;
            if (cam == null || !cam.orthographic) return;
            if (Mathf.Approximately(Scale, 1f))
            {
                // 归位：把记下来的基准值还回去，并把投影/剔除矩阵交还给相机自己算
                float b0;
                if (_baseByCam.TryGetValue(cam.GetInstanceID(), out b0)) cam.orthographicSize = b0;
                try { cam.ResetProjectionMatrix(); } catch { }
                try { cam.ResetCullingMatrix(); } catch { }
                return;
            }

            int id = cam.GetInstanceID();
            float baseSize;
            if (!_baseByCam.TryGetValue(id, out baseSize))
            {
                baseSize = cam.orthographicSize;
                _baseByCam[id] = baseSize;
                if (_camLogs++ < 8)
                    ReplayLog.Info("replay: 缩放基准 " + cam.gameObject.name + "#" + id + " size=" + baseSize.ToString("0.0")
                        + " target=" + (cam.targetTexture != null ? cam.targetTexture.name : "屏幕"));
            }
            float want = baseSize * Scale;
            if (_zoomLogs++ < 12)
                ReplayLog.Info("replay: 缩放相机 " + cam.gameObject.name + " size " + cam.orthographicSize.ToString("0.0")
                    + " -> " + want.ToString("0.0") + "（base=" + baseSize.ToString("0.0") + " scale=" + Scale.ToString("0.00") + "）");
            cam.orthographicSize = want;
            // 游戏会在渲染内部把 orthographicSize 写回去，所以再显式写一份投影矩阵（URP 渲染时用的是它）。
            try
            {
                float halfH = want;
                float halfW = halfH * cam.aspect;
                var proj = Matrix4x4.Ortho(-halfW, halfW, -halfH, halfH, cam.nearClipPlane, cam.farClipPlane);
                cam.projectionMatrix = proj;
                // 关键：Unity 的视锥剔除用的是 cullingMatrix，不是投影矩阵。
                // 游戏在渲染内部把 orthographicSize 改回 22.5 之后，剔除范围还是旧的，
                // 于是"画面拉到很远，但屏幕外的物件全被剔掉不渲染"。这里把剔除矩阵也按我们的视野写死。
                try { cam.cullingMatrix = proj * cam.worldToCameraMatrix; } catch { }
                if (_zoomLogs <= 12)
                    ReplayLog.Info("replay: 写后读 " + cam.gameObject.name + " size=" + cam.orthographicSize.ToString("0.0")
                        + "（期望 " + want.ToString("0.0") + "）proj.m11=" + cam.projectionMatrix.m11.ToString("0.0000"));
            }
            catch (Exception e) { if (_zoomLogs <= 12) ReplayLog.Warn("replay: 写投影失败 " + e.Message); }
        }

        /// <summary>IMGUI 滚轮捕获：旧输入系统的 Input.mouseScrollDelta 在这台机器上恒为 0，
        /// 改用 Event.current（IMGUI 一定能拿到滚轮事件）。</summary>
        /// <summary>执行顺序放到很晚：游戏自己会在 Update/LateUpdate 里写 orthographicSize，我们最后写。
        /// 另外 URP（SRP）**不会**触发 Camera.onPreCull，所以缩放不能只挂那个回调——这里
        /// 在 LateUpdate + RenderPipelineManager.beginCameraRendering 两处都补一次。</summary>
        [DefaultExecutionOrder(32000)]
        sealed class Driver : MonoBehaviour
        {
            void OnGUI()
            {
                try
                {
                    var e = Event.current;
                    if (e != null && e.type == EventType.ScrollWheel && Mathf.Abs(e.delta.y) > 0.001f)
                        ReplayView.FeedScroll(e.delta.y);

                    // 中键：缩放回默认（1.0）
                    if (e != null && e.type == EventType.MouseDown && e.button == 2 && ReplayPump.IsActive)
                    {
                        ReplayView.ResetZoom();
                        ReplayLog.Info("view: 中键重置缩放");
                        e.Use();
                    }
                }
                catch { }
            }

            void LateUpdate()
            {
                ReplayView.ApplyZoom();
                ReplayScreenPass.Apply(PlayerCamera.main);   // 渲染前最后写一次屏幕后处理参数
            }

        }

        /// <summary>**帧最前面**也要写一次：游戏在 PlayerCamera.HandleCameraPosition 里会**读**
        /// orthographicSize 来算"视野内要启用哪些区块"（IL 证实：只有 get，没有 set）。
        /// 我们只在 LateUpdate 写的话，它读到的还是 22.5，于是新露出来的区域不启用 → 屏幕外一片空。
        /// 所以最早（-32000）和最后（32000）各写一次：先让游戏读到正确视野，渲染前再盖一次投影。</summary>
        [DefaultExecutionOrder(-32000)]
        sealed class EarlyDriver : MonoBehaviour
        {
            void Update() { ReplayView.ApplyZoom(); }
        }

        static float _pendingScroll;
        static float _vcLogAt;
        static GameObject _catcher;

        public static void FeedScroll(float dy) { _pendingScroll += dy; }

        static void EnsureCatcher()
        {
            if (_catcher != null) return;
            try
            {
                _catcher = new GameObject("ReplayViewDriver");
                UnityEngine.Object.DontDestroyOnLoad(_catcher);
                _catcher.AddComponent<Driver>();
                _catcher.AddComponent<EarlyDriver>();
                try { UnityEngine.Rendering.RenderPipelineManager.beginCameraRendering += OnBeginCamera; } catch { }
                try { UnityEngine.Rendering.RenderPipelineManager.endCameraRendering += OnEndCamera; } catch { }
            }
            catch { }
        }

        /// <summary>滚轮：往上滚放大（正交尺寸变小）。</summary>
        static void MouseZoom()
        {
            if (!ReplayPlugin.ZoomEnabled) return;
            EnsureCatcher();
            // 两路都读：IMGUI 的 Event.current 为主，legacy 的 mouseScrollDelta 兜底
            float im = _pendingScroll; _pendingScroll = 0f;
            // 面板开着时滚轮是给列表用的，别抢
            bool ui = false;
            try { ui = ReplayPlugin.UiOpen || ReplayRecordUi.Visible; } catch { }
            if (ui) return;
            float w = im;
            if (Mathf.Abs(w) < 0.01f) { try { w = Input.mouseScrollDelta.y; } catch { } }
            if (Mathf.Abs(w) < 0.01f) return;
            if (_scrollProbe++ < 20) ReplayLog.Info("replay: 滚轮 d=" + w.ToString("0.00") + " scale=" + Scale.ToString("0.00"));

            // 滚轮一格 ≈ ZoomStep（0.1），乘性变化手感更均匀
            float k = Mathf.Pow(1f - Mathf.Clamp(ReplayPlugin.ZoomStep, 0.01f, 0.5f), w);
            Nudge(k);
        }

        // ---- 手柄 ----
        // 手柄走旧输入系统（KeyCode.JoystickButtonN）。游戏本身用的是新 Input System，
        // 但工程里 Legacy 也是开的（我们的热键就是走 Input.GetKey）。
        static void Pad()
        {
            if (!ReplayPlugin.PadEnabled) return;
            Reading = true;          // 我们自己读的时候放行（补丁看到这个标志就不挡）
            try
            {
                LogPadOnce();

                // L2/R2：一直可用（跟滚轮一样，不受面板开关限制），按住连续缩放
                TriggerZoom();

                // 触摸板：点哪半就触发那半的绑定（触摸板左=11 / 触摸板右=12），只给面板开的场景用
                TouchpadTap();

                // 绑定决定归属：绑了就一直生效（不管面板开没开），没绑的键游戏照常收
                DownPad(7, KeyCode.JoystickButton0, "×");
                DownPad(6, KeyCode.JoystickButton1, "○");
                DownPad(8, KeyCode.JoystickButton2, "□");
                DownPad(5, KeyCode.JoystickButton3, "△");
                DownPad(15, KeyCode.JoystickButton4, "L1");
                DownPad(16, KeyCode.JoystickButton5, "R1");
                DownPad(13, KeyCode.JoystickButton8, "Share");
                DownPad(14, KeyCode.JoystickButton9, "Options");

                ProbeButtons();
            }
            finally { Reading = false; }
        }

        static bool _touchClickWas;
        static int _touchTapLogs;
        static int _touchDropLogs;

        /// <summary>触摸板单击 → 按键 11（左半）/ 12（右半）。
        /// **只用按下那一帧的触点 X**：读不到坐标就直接丢（NKL 2026-12-03：任何"沿用上一次位置"的兜底
        /// 都会让左右连点时按键乱跑，宁可丢一次也不能按错）。
        /// 触摸板在指针模式下不分左右半，这里直接不参与。</summary>
        static void TouchpadTap()
        {
            if (ReplayPlugin.PadTouchpadPointer) return;   // 已经当鼠标用，不再当两个按钮

            bool a1, a2, click;
            float x1, y1, x2, y2;
            if (!ReplayPadHid.TryTouch2(out a1, out x1, out y1, out a2, out x2, out y2, out click)) return;

            bool down = click && !_touchClickWas;
            _touchClickWas = click;
            if (!down) return;
            if (!ReplayPlugin.UiOpen) return;     // 面板关着：不抢

            // 两个触点各自判半边、各自触发（双指同时按左右就两条都发）
            bool fired = false;
            if (a1) { fired = true; FireHalf(x1, "触点1"); }
            if (a2) { fired = true; FireHalf(x2, "触点2"); }
            if (!fired && _touchDropLogs++ < 5)
                ReplayLog.Info("replay: 触摸板 tap 无坐标，丢弃");
        }

        static void FireHalf(float nx, string who)
        {
            bool left = nx < 0.5f;
            int idx = left ? 11 : 12;
            if (_touchTapLogs++ < 12)
                ReplayLog.Info("replay: 触摸板 tap " + who + " x=" + nx.ToString("0.000") + " → 按键 " + idx + "（" + (left ? "左" : "右") + "）");
            RunPad(idx);
        }

        static readonly HashSet<int> _padHidDown = new HashSet<int>();

        /// <summary>面板键：HID 在跑就用 HID 的位（实测准），否则退回 Unity 旧输入。</summary>
        static void DownPad(int idx, KeyCode kc, string name)
        {
            bool down;
            if (ReplayPadHid.Running)
            {
                down = ReplayPadState.Pressed(idx);
                if (!down) { _padHidDown.Remove(idx); return; }
                if (!_padHidDown.Add(idx)) return;
            }
            else
            {
                if (!Input.GetKeyDown(kc)) return;
            }
            RunPad(idx);
        }

        static void RunPad(int idx)
        {
            try
            {
                var id = ReplayPadBind.Get(idx);
                if (string.IsNullOrEmpty(id)) return;
                ReplayPadBind.RunAction(id);
            }
            catch { }
        }


        static void LogPadOnce()
        {
            if (_padLogged) return;
            _padLogged = true;
            try
            {
                var names = Input.GetJoystickNames();
                if (names != null && names.Length > 0 && !string.IsNullOrEmpty(string.Join("", names)))
                    ReplayLog.Info("replay: 手柄 " + names.Length + " 个：" + string.Join(" / ", names));
                else
                    ReplayLog.Info("replay: 手柄设备名为空（旧输入系统常见）；按下任意键会打出编号");
            }
            catch { }
        }

static float _holdL, _holdR;

        static void TriggerZoom()
        {
            if (!ReplayPlugin.ZoomEnabled) return;
            float dt = Time.unscaledDeltaTime;

            float lt, rt;
            // 顺序：HID 直读（真压力）→ XInput（真 Xbox 手柄）→ 按钮 + 按住加速
            string src = "HID";
            bool analog = ReplayPadHid.TryRead(out lt, out rt);
            if (!analog) { src = "XInput"; analog = XInputTriggers.TryRead(out lt, out rt); }
            if (!analog) src = "按钮回退";
            if (!analog)
            {
                // XInput 读不到（这台机器就是这样：手柄走 HID 直连，不在 XInput 槽里）
                // → 退回按钮，并用"按住时长"模拟按压力度：轻按=慢，按住不放=逐渐加速。
                lt = rt = 0f;
                try
                {
                    if (Input.GetKey(KeyCode.JoystickButton6)) { lt = Mathf.Clamp01(0.35f + _holdL * 0.9f); _holdL += dt; }
                    else _holdL = 0f;
                    if (Input.GetKey(KeyCode.JoystickButton7)) { rt = Mathf.Clamp01(0.35f + _holdR * 0.9f); _holdR += dt; }
                    else _holdR = 0f;
                }
                catch { }
            }

            // 扳机只在自己被绑成"线性放大/缩小"时才驱动缩放（NKL 2026-12-04）
            string bL = ReplayPadBind.Get(17), bR = ReplayPadBind.Get(18);
            float inAmt = 0f, outAmt = 0f;
            if (bL == "zoomin_analog") inAmt += lt; else if (bL == "zoomout_analog") outAmt += lt;
            if (bR == "zoomin_analog") inAmt += rt; else if (bR == "zoomout_analog") outAmt += rt;
            // 注意 Nudge 的语义：因子 >1 = 拉远、<1 = 拉近，所以这里让"缩小"为正
            float dir = outAmt - inAmt;
            if (Mathf.Abs(dir) < 0.05f) return;       // 扳机死区

            // 压力 → 正切曲线 → 每秒 rate 倍。轻按细、按到底猛，中间连续。
            float m = Mathf.Abs(dir);
            float a = ReplayPlugin.ZoomTriggerCurve;
            if (a < 0.1f) a = 0.1f;
            float curved = Mathf.Tan(m * a) / Mathf.Tan(a);
            float rate = Mathf.Max(1.05f, ReplayPlugin.ZoomTriggerRate);
            Nudge(Mathf.Pow(rate, Mathf.Sign(dir) * curved * dt));
            if (_trigLogs++ % 60 == 0)
                ReplayLog.Info("replay: 扳机 L2=" + lt.ToString("0.00") + " R2=" + rt.ToString("0.00")
                    + " target=" + Target.ToString("0.00") + " scale=" + Scale.ToString("0.00")
                    + "（" + src + "）");
        }

        static int _trigLogs;

        /// <summary>直接读 XInput 的扳机压力（Steam 就是用它把 DualSense 喂给游戏的）。
        /// Unity 旧输入系统在 Windows 上一般没有扳机轴名，所以绕开它。</summary>
        internal static class XInputTriggers
        {
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            struct Gamepad
            {
                public ushort wButtons;
                public byte bLeftTrigger;
                public byte bRightTrigger;
                public short sThumbLX;
                public short sThumbLY;
                public short sThumbRX;
                public short sThumbRY;
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            struct State
            {
                public uint dwPacketNumber;
                public Gamepad Gamepad;
            }

            [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
            static extern uint Get14(uint index, ref State state);

            [System.Runtime.InteropServices.DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
            static extern uint Get91(uint index, ref State state);

            [System.Runtime.InteropServices.DllImport("xinput1_3.dll", EntryPoint = "XInputGetState")]
            static extern uint Get13(uint index, ref State state);

            [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
            static extern uint Get14b(uint index, ref State state);

            static int _api = -1;    // -1 未试 / 0 = 1_4 / 1 = 1_3 / 2 = 9_1_0 / 3 = 不可用
            static int _slot = -1;   // 哪个槽有手柄
            static int _failLogs;

            static uint Raw(int api, uint index, ref State st)
            {
                if (api == 0) return Get14(index, ref st);
                if (api == 1) return Get13(index, ref st);
                return Get91(index, ref st);
            }

            public static bool TryRead(out float lt, out float rt)
            {
                lt = 0f; rt = 0f;

                if (_api < 0)
                {
                    // 依次试 dll
                    for (int a = 0; a < 3 && _api < 0; a++)
                    {
                        var st = new State();
                        try { Raw(a, 0, ref st); _api = a; }
                        catch (System.DllNotFoundException) { }
                        catch { _api = a; }
                    }
                    if (_api < 0) { _api = 3; ReplayLog.Warn("replay: XInput 三个 dll 都加载失败，扳机退回按钮模式"); }
                }
                if (_api == 3) return false;

                if (_slot < 0)
                {
                    // 依次试 0..3 号槽
                    for (uint i = 0; i < 4; i++)
                    {
                        var st0 = new State();
                        try { if (Raw(_api, i, ref st0) == 0) { _slot = (int)i; break; } } catch { }
                    }
                    if (_slot < 0)
                    {
                        if (_failLogs++ < 3) ReplayLog.Warn("replay: XInput 0~3 号槽都没有手柄（dll=" + _api + "）→ 扳机退回按钮模式");
                        return false;
                    }
                    ReplayLog.Info("replay: XInput 连上了 dll=" + _api + " 槽=" + _slot);
                }

                var cur = new State();
                uint res = Raw(_api, (uint)_slot, ref cur);
                if (res != 0)
                {
                    if (_failLogs++ < 6) ReplayLog.Warn("replay: XInput 读取失败 res=" + res + "（槽 " + _slot + "）");
                    return false;
                }
                lt = cur.Gamepad.bLeftTrigger / 255f;
                rt = cur.Gamepad.bRightTrigger / 255f;
                return true;
            }
        }

        // 旧的 L1/R1 缩放已移除：缩放只归 L2/R2（TriggerZoom），避免和 L1/R1 重复、
        // 也避免 R2 既缩放又切自由漫游。

        static void ProbeButtons()
        {
            for (int i = 0; i < 20; i++)
            {
                bool dn = false;
                try { dn = Input.GetKeyDown((KeyCode)((int)KeyCode.JoystickButton0 + i)); } catch { }
                    if (dn && _padProbe++ < 40) ReplayLog.Info("replay: 手柄按键 " + i + "（" + PadName(i) + "）");
            }
        }

        static void Down(KeyCode k, string label, Action act)
        {
            bool down;
            try { down = Input.GetKeyDown(k); } catch { return; }
            if (!down) { _padDown.Remove(k); return; }
            if (!_padDown.Add(k)) return;
            if (ReplayPlugin.Diagnostics) ReplayLog.Info("replay: 手柄 " + label);
            try { act(); } catch (Exception e) { ReplayLog.Warn("replay: 手柄 " + label + " 失败 " + e.Message); }
        }
    }
}
