using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Together.Replay
{
    /// <summary>标注框悬停时轻微加宽（Unity UI 事件，不影响布局）。</summary>
    internal sealed class ReplayPadTagHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public float BaseW;
        public void OnPointerEnter(PointerEventData e)
        {
            var rt = (RectTransform)transform;
            rt.sizeDelta = new Vector2(BaseW + 18f, rt.sizeDelta.y);
        }
        public void OnPointerExit(PointerEventData e)
        {
            var rt = (RectTransform)transform;
            rt.sizeDelta = new Vector2(BaseW, rt.sizeDelta.y);
        }
    }

    /// <summary>
    /// 设置页「手柄键位」：整块（图 + 标注框 + 引线）都是 Unity UI，挂在设置内容里，
    /// 跟随滚动、被面板裁剪、层级和设置项一致。框体用游戏九宫格贴图。
    /// </summary>
    internal static class ReplayPadDiagram
    {
        const string OwnerKey = "Casualties: Replay";
        const float TagW = 176f, TagH = 28f;

        static GameObject _panel;
        static RectTransform _panelRt, _imgRt;
        static Texture2D _tex;
        static Sprite _frame;
        static Type _extType;
        static FieldInfo _activeKeyF;
        static bool _typeTried;
        static Component _ext;
        static float _laidW = -1f;
        static float _nextRelayout;
        static float _nextDiag;
        static float _nextErr;
        static readonly List<RectTransform> _tags = new List<RectTransform>();
        static readonly List<RectTransform> _lines = new List<RectTransform>();
        // 引导线改虚线：1D 重复贴图 + RawImage 的 uvRect 控制段数（NKL 2026-12-03）
        static readonly List<RawImage> _dashRaw = new List<RawImage>();
        static Texture2D _dashTex;
        const float DashPx = 7f;    // 一个"实+空"周期占多少画布单位

        static Texture2D DashTex()
        {
            if (_dashTex != null) return _dashTex;
            int w = 32;
            _dashTex = new Texture2D(w, 1, TextureFormat.RGBA32, false);
            _dashTex.filterMode = FilterMode.Point;
            _dashTex.wrapMode = TextureWrapMode.Repeat;
            var px = new Color32[w];
            for (int i = 0; i < w; i++) px[i] = i < w / 2 ? new Color32(255, 255, 255, 255) : new Color32(255, 255, 255, 0);
            _dashTex.SetPixels32(px);
            _dashTex.Apply();
            return _dashTex;
        }

        /// <summary>设置第 i 条引导线的长度：顺手按长度算 uvRect，段数随长度变化。</summary>
        static void SetLineLen(int i, float len)
        {
            if (i < 0 || i >= _lines.Count) return;
            var rt = _lines[i];
            if (rt == null) return;
            rt.sizeDelta = new Vector2(len, 1.4f);
            if (i < _dashRaw.Count && _dashRaw[i] != null)
            {
                var uv = _dashRaw[i].uvRect;
                // 取整数个周期：短线段也不会出现"只采样到半个周期"导致的一大段实线/空隙
                float reps = Mathf.Max(1f, Mathf.Round(len / DashPx));
                uv.width = reps;
                uv.height = 1f;
                _dashRaw[i].uvRect = uv;
            }
        }
        static readonly float[] _baseY = new float[24];
        static readonly float[] _baseX = new float[24];
        static readonly float[] _btnX = new float[24];
        static readonly float[] _btnY = new float[24];
        static readonly float[] _push = new float[24];
        static readonly float[] _wid = new float[24];
        static readonly float[] _fitW = new float[24];
        // 按下反馈：每个标签的文字 + 下划线
        static readonly Text[] _tagText = new Text[24];
        static readonly Image[] _tagUl = new Image[24];
        // 开锁 minigame 的手：平时"悬浮"，任何手柄键按下时切"按下"——告诉用户"你的输入读到了"
        static Image _handImg;          // 右手（第一触点）
        static Image _handImg2;         // 左手（第二触点，镜像）
        static RectTransform _handRt, _handRt2, _handLayer, _handLayerBot;
        static bool _hand1Top = true, _hand2Top = true;
        static Sprite _handHover, _handClick;
        static Sprite _handPose2;        // 02：L1/R1 按下、或摇杆在动时用
        static Sprite _handTouchPose;    // 触摸板跟手时用（pool_04 = handPointIdle2）
        static Sprite _handTouchClick;   // 触摸板按下时（pool_05 = handPointClick）
        static bool _touchDrivenA, _touchDrivenB;
        static bool _handAltNow;
        static bool _l1Down, _r1Down;
        static RectTransform _touchDot1, _touchDot2;   // 诊断点：直接画在"触摸坐标映射出来的位置"上
        static int _handState = -1, _handState2 = -1;
        static Vector2 _handPos, _handPos2;
        static int _swapA, _swapB;   // 0=正常 1=淡出准备换层 2=换层后淡入
        static Vector2 _handVel, _handVel2, _handVelTmp;
        static bool _handPosInit;

        public static RectTransform ImageRect => _imgRt;
        public static bool TabActive { get; private set; }

        static readonly int[] Idx = { 1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18 };
        static readonly string[] Name =
            { "十字键 上","十字键 下","十字键 左","十字键 右","△","○","×","□","左摇杆按下","右摇杆按下","触摸板左","触摸板右","Create/Share","Options","L1","R1","LT (L2)","RT (R2)" };
        static readonly float[] U = { 0.1979f,0.1979f,0.1431f,0.2535f,0.8118f,0.8659f,0.8118f,0.7577f,0.3485f,0.6496f,0.4116f,0.5865f,0.2674f,0.7307f,0.2075f,0.7847f,0.2210f,0.7770f };
        static readonly float[] V = { 0.8003f,0.6352f,0.7178f,0.7178f,0.8036f,0.7120f,0.6203f,0.7120f,0.4943f,0.4943f,0.8152f,0.8152f,0.8839f,0.8839f,0.9613f,0.9613f,0.99f,0.99f };

        public static void Tick()
        {
            try
            {
                var sm = SettingsMenu.instance;
                if (sm == null || sm.content == null) { TabActive = false; DestroyPanel(); return; }

                // 设置页里也要有手柄数据：HID 线程平时只在回放里被 Pad() 叫起来，
                // 光看设置页的话得主动 Start()，否则"按下就暗"永远读不到（2026-12-03）。
                try { ReplayPadHid.Start(); } catch { }

                if (!_typeTried)
                {
                    _typeTried = true;
                    foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        var t = a.GetType("CUCoreLib.Helpers.SettingsMenuCategoryExtender");
                        if (t == null) continue;
                        _extType = t;
                        _activeKeyF = t.GetField("activeOwnedCategoryKey", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        break;
                    }
                }
                string key = null;
                if (_extType != null && _activeKeyF != null)
                {
                    if (_ext == null) _ext = sm.GetComponent(_extType);
                    if (_ext != null) key = _activeKeyF.GetValue(_ext) as string;
                }
                TabActive = string.Equals(key, OwnerKey, StringComparison.OrdinalIgnoreCase);
                if (!TabActive) { DestroyPanel(); return; }
                EnsurePanel(sm.content);
                Animate();
            }
            catch (Exception e)
            {
                if (Time.unscaledTime >= _nextErr) { _nextErr = Time.unscaledTime + 3f; ReplayLog.Warn("padpanel err: " + e); }
            }
        }

        static readonly Color TagNormal = new Color(0.95f, 0.97f, 1f);
        static readonly Color TagPressed = new Color(0.32f, 0.35f, 0.40f);
        // NKL 2026-12-03：下划线与引导线统一 75% 不透明
        // 半透明定在 50%（NKL 2026-12-03：0.25 太淡、0.75 太实）
        static readonly Color UlNormal = new Color(1f, 1f, 1f, 0.5f);
        static readonly Color UlPressed = new Color(0.72f, 0.80f, 0.90f, 0.6f);

        /// <summary>按下哪个键，对应的标注就暗下去（NKL 2026-12-03）。每帧刷一次，18 个 Text 很便宜。</summary>
        static float _nextHandTry;

        /// <summary>手部精灵是运行时才有的（跑过一次开锁小游戏才赋给 MinigameBase），所以隔一会儿重试一次。</summary>
        /// <summary>手的位置：跟着触点走；没触点回右下角；进出都用缓出，双指时镜像一只当左手。</summary>
        /// <summary>按配置从线性加速度里取一个分量（支持 x/y/z 与负号）。</summary>
        static float PickAxis(string spec, Vector3 lin)
        {
            switch ((spec ?? "").Trim().ToLowerInvariant())
            {
                case "x": return lin.x;
                case "-x": return -lin.x;
                case "y": return lin.y;
                case "-y": return -lin.y;
                case "z": return lin.z;
                case "-z": return -lin.z;
                default: return 0f;
            }
        }

        static Vector2 _tilt;   // 加速度积分出来的位移（px）
        // "按一下就点一下"：某键按下 → 手飞到该键锚点轻点一下再收回（L1/R1/L2/R2/触摸板不参与）
        static readonly bool[] _tapWasDown = new bool[24];
        static readonly List<int> _tapQueue = new List<int>();   // 正在按着的键（数组下标，按下顺序）
        static Vector2 _tiltVel; // 对应的速度（px/s）
        static Vector3 _gGrav;   // 重力估计
        static int _sideId1 = -1, _sideId2 = -1;
        static bool _side1Left, _side2Left;

        /// <summary>触点首次出现时定左右；同一 id 后续移动不改。</summary>
        static void LatchSide(int slot, bool active, int id, float x)
        {
            if (!active) { if (slot == 1) _sideId1 = -1; else _sideId2 = -1; return; }
            if (slot == 1)
            {
                if (_sideId1 != id) { _sideId1 = id; _side1Left = x < 0.5f; }
            }
            else
            {
                if (_sideId2 != id) { _sideId2 = id; _side2Left = x < 0.5f; }
            }
        }

        /// <summary>两只手的**外形固定**（A=右手不镜像，B=左手镜像），不再按位置翻镜像；
        /// 哪个触点给哪只手在接触时按半边决定，另一个触点拿剩下那只（允许重叠，NKL 2026-12-03）。</summary>
        /// <summary>手部驱动：触摸点 / 摇杆 / 按键点按各算一个"驱动"，按出现时间排队，
        /// 只保留最近两个（第三个新输入把最早的挤掉），再分配给左右手（NKL 2026-12-04）。</summary>
        sealed class HandDrv
        {
            public string Id;
            public float Since;
            public bool PreferLeft;
            public Vector2 Pos;
            public Sprite Pose;
            public bool Press;
            public Sprite PressPose;
        }

        static readonly System.Collections.Generic.Dictionary<string, float> _drvSince =
            new System.Collections.Generic.Dictionary<string, float>();
        static readonly System.Collections.Generic.List<HandDrv> _drvs = new System.Collections.Generic.List<HandDrv>();

        static void AddDrv(string id, bool preferLeft, Vector2 pos, Sprite pose, bool press, Sprite pressPose)
        {
            float since;
            if (!_drvSince.TryGetValue(id, out since)) { since = Time.unscaledTime; _drvSince[id] = since; }
            _drvs.Add(new HandDrv
            {
                Id = id, Since = since, PreferLeft = preferLeft, Pos = pos,
                Pose = pose ?? _handHover, Press = press, PressPose = pressPose ?? pose ?? _handHover
            });
        }

        static void UpdateHands(bool anyPressed)
        {
            bool a1, a2, click;
            float x1, y1, x2, y2;
            ReplayPadHid.TryTouch2(out a1, out x1, out y1, out a2, out x2, out y2, out click);

            float w = _imgRt != null ? _imgRt.sizeDelta.x * 0.5f : 200f;
            float h = _imgRt != null ? _imgRt.sizeDelta.y * 0.5f : 150f;
            var homeA = new Vector2(w + 14f, -(h - 10f));    // 右手
            var homeB = new Vector2(-(w + 14f), -(h - 10f)); // 左手

            float lsx = 0f, lsy = 0f, rsx = 0f, rsy = 0f;
            bool hasL = ReplayPadHid.TryStick(out lsx, out lsy);
            int rb8, rb9, rb10, rhat;
            bool hasR = ReplayPadHid.TryRaw(out rb8, out rb9, out rb10, out rhat, out rsx, out rsy);
            float lmag = Mathf.Clamp01(new Vector2(lsx, lsy).magnitude);
            float rmag = Mathf.Clamp01(new Vector2(rsx, rsy).magnitude);
            const float StickMaxR = 26f;

            // ---- 按键点按：按下入队、松手出队（扳机/触摸板不参与；L1/R1 只在原地切姿势）----
            for (int i = 0; i < Idx.Length; i++)
            {
                int id = Idx[i];
                bool down = false;
                try { down = ReplayPadState.Pressed(id); } catch { }
                bool was = _tapWasDown[i];
                _tapWasDown[i] = down;
                if (!down && was) { _tapQueue.Remove(i); continue; }
                if (!(down && !was)) continue;
                if (id == 11 || id == 12 || id == 15 || id == 16 || id == 17 || id == 18) continue;
                // 摇杆正在推的时候，它的"按下"（L3/R3）不算新输入，免得另一只手跑过来（NKL 2026-12-04）
                if (id == 9 && lmag > 0.15f) continue;
                if (id == 10 && rmag > 0.15f) continue;
                if (!_tapQueue.Contains(i)) _tapQueue.Add(i);
                while (_tapQueue.Count > 2) _tapQueue.RemoveAt(0);
            }

            bool l1Down = false, r1Down = false;
            try { l1Down = ReplayPadState.Pressed(15); r1Down = ReplayPadState.Pressed(16); } catch { }
            _l1Down = l1Down; _r1Down = r1Down;

            // ---- 收集本帧所有驱动 ----
            _drvs.Clear();
            // 左右归属在"手指刚接触"那一刻定死（contact id 判断是不是同一根手指），
            // 拖动跨过中线不换手（NKL 2026-12-04 再次强调）
            LatchSide(1, a1, ReplayPadHid.TouchId1, x1);
            LatchSide(2, a2, ReplayPadHid.TouchId2, x2);
            if (a1) AddDrv("t1", _side1Left, MapTouch(x1, y1, w, h), _handTouchPose, click, _handTouchClick);
            if (a2) AddDrv("t2", _side2Left, MapTouch(x2, y2, w, h), _handTouchPose, click, _handTouchClick);

            if (hasL && lmag > 0.15f)
            {
                _tapQueue.Remove(8);   // 左摇杆按下（id 9）不再单独占一只手
                var dir = new Vector2(lsx, lsy).normalized;
                AddDrv("sl", true, StickAnchor(8, w, h) + dir * (lmag * StickMaxR), _handPose2, false, null);
            }
            if (hasR && rmag > 0.15f)
            {
                _tapQueue.Remove(9);   // 右摇杆按下（id 10）
                var dir = new Vector2(rsx, rsy).normalized;
                AddDrv("sr", false, StickAnchor(9, w, h) + dir * (rmag * StickMaxR), _handPose2, false, null);
            }

            foreach (var ti in _tapQueue)
            {
                var p = new Vector2((U[ti] - 0.5f) * 2f * w, (V[ti] - 0.5f) * 2f * h);
                AddDrv("b" + ti, U[ti] < 0.5f, p, _handClick, true, _handClick);
            }

            // 只保留最近两个：第三个新输入把最早的挤掉
            _drvs.Sort((x, y) => x.Since.CompareTo(y.Since));
            while (_drvs.Count > 2) _drvs.RemoveAt(0);

            // 清掉已经不存在的驱动的起始时间（下次再按算新输入）
            if (_drvSince.Count > 0)
            {
                var stale = new System.Collections.Generic.List<string>();
                foreach (var kv in _drvSince)
                {
                    bool alive = false;
                    foreach (var d in _drvs) if (d.Id == kv.Key) { alive = true; break; }
                    if (!alive) stale.Add(kv.Key);
                }
                foreach (var key in stale) _drvSince.Remove(key);
            }

            // ---- 分配给左右手：优先各自偏好，冲突时用空着的那只 ----
            Vector2 posA = homeA, posB = homeB;
            bool hitA = false, hitB = false, pressA = false, pressB = false;
            Sprite poseA = _handHover, poseB = _handHover;

            foreach (var d in _drvs)
            {
                bool toLeft;
                if (d.PreferLeft)
                {
                    if (!hitB) toLeft = true;
                    else if (!hitA) toLeft = false;
                    else continue;
                }
                else
                {
                    if (!hitA) toLeft = false;
                    else if (!hitB) toLeft = true;
                    else continue;
                }

                if (toLeft)
                {
                    hitB = true; posB = d.Pos; pressB = d.Press;
                    poseB = d.Press ? d.PressPose : d.Pose;
                }
                else
                {
                    hitA = true; posA = d.Pos; pressA = d.Press;
                    poseA = d.Press ? d.PressPose : d.Pose;
                }
            }

            _touchDrivenA = false; _touchDrivenB = false;
            if (!hitA && _l1Down) { poseA = _handPose2; }
            if (!hitB && _r1Down) { poseB = _handPose2; }

            // ---- 加速度 ----
            if (ReplayPlugin.HandTilt && ReplayPadHid.TryAccel(out float ax, out float ay, out float az))
            {
                _gGrav = Vector3.Lerp(_gGrav, new Vector3(ax, ay, az), 1f - Mathf.Exp(-1.5f * Mathf.Min(0.05f, Time.unscaledDeltaTime)));
                var lin = new Vector3(ax, ay, az) - _gGrav;

                float pxPerG = Mathf.Clamp(ReplayPlugin.HandTiltAmount, 0f, 4f) * 120f;
                float hx = PickAxis(ReplayPlugin.HandAxisX, lin);
                float vy = PickAxis(ReplayPlugin.HandAxisY, lin);
                var want = new Vector2(hx, vy) * pxPerG;
                if (want.magnitude > 60f) want = want.normalized * 60f;
                float kk = 1f - Mathf.Exp(-14f * Mathf.Min(0.05f, Time.unscaledDeltaTime));
                _tilt = Vector2.Lerp(_tilt, want, kk);
            }
            posA += pressA ? _tilt * 0.35f : _tilt;
            posB += pressB ? _tilt * 0.35f : _tilt;

            // 诊断点
            bool dotOn = ReplayPlugin.PadTouchDot;
            if (_touchDot1 != null)
            {
                _touchDot1.gameObject.SetActive(dotOn && a1);
                if (dotOn && a1) _touchDot1.anchoredPosition = MapTouch(x1, y1, w, h);
            }
            if (_touchDot2 != null)
            {
                _touchDot2.gameObject.SetActive(dotOn && a2);
                if (dotOn && a2) _touchDot2.anchoredPosition = MapTouch(x2, y2, w, h);
            }

            if (!_handPosInit) { _handPos = posA; _handPos2 = posB; _handPosInit = true; }

            // 欠阻尼弹簧：有点过冲再回稳（NKL 2026-12-04）；刚度/阻尼可配
            float dt = Mathf.Min(0.05f, Time.unscaledDeltaTime);
            float stiff = Mathf.Max(1f, ReplayPlugin.HandSpring);
            float damp = Mathf.Max(0.1f, ReplayPlugin.HandDamp);
            _handVel += (posA - _handPos) * stiff * dt;
            _handVel *= Mathf.Exp(-damp * dt);
            _handPos += _handVel * dt;
            _handVel2 += (posB - _handPos2) * stiff * dt;
            _handVel2 *= Mathf.Exp(-damp * dt);
            _handPos2 += _handVel2 * dt;

            // 透明度仍用原来的平滑系数
            // 透明度：按下/松开用同一条速度曲线（18/s），比位移快一截（NKL 2026-12-04）
            float ka = 1f - Mathf.Exp(-18f * dt);

            if (_handRt != null)
            {
                _handRt.anchoredPosition = _handPos;
                float distA = (_handPos - homeA).magnitude;
                bool wantTopA = hitA || distA > 26f;
                int st = pressA ? 1 : 0;
                _handState = st;
                Sprite wantA = poseA;
                if (_handImg.sprite != wantA)
                {
                    _handImg.sprite = wantA;
                    _handRt.pivot = PivotFor(wantA);
                }
                var c = _handImg.color;
                float alphaA = hitA ? 1f : (distA < 26f ? 0.35f : 1f);
                c.a = SwapFade(ref _swapA, _hand1Top, wantTopA, c.a, alphaA, ka, dt,
                    () => MoveHandLayer(_handRt, ref _hand1Top, wantTopA));
                _handImg.color = c;
            }

            if (_handImg2 != null && _handRt2 != null)
            {
                _handRt2.anchoredPosition = _handPos2;
                float distB = (_handPos2 - homeB).magnitude;
                bool wantTopB = hitB || distB > 26f;
                int st2 = pressB ? 1 : 0;
                _handState2 = st2;
                Sprite wantB = poseB;
                if (_handImg2.sprite != wantB)
                {
                    _handImg2.sprite = wantB;
                    _handRt2.pivot = PivotFor(wantB);
                }
                var c2 = _handImg2.color;
                float alphaB = hitB ? 1f : (distB < 26f ? 0.35f : 1f);
                c2.a = SwapFade(ref _swapB, _hand2Top, wantTopB, c2.a, alphaB, ka, dt,
                    () => MoveHandLayer(_handRt2, ref _hand2Top, wantTopB));
                _handImg2.color = c2;
            }
        }

        static RectTransform MakeLayer(string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(_panel.transform, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = Vector2.zero;
            rt.anchoredPosition = Vector2.zero;
            return rt;
        }

        /// <summary>激活的手放顶层（压住文字），闲置的手沉到文字/引线之下。</summary>
        /// <summary>换层不能硬切：先淡到 0（26/s），换层，再淡回目标透明度（NKL 2026-12-04）。</summary>
        static float SwapFade(ref int state, bool isTop, bool wantTop, float cur, float target, float normalK, float dt, System.Action doSwap)
        {
            float kk = normalK;
            if (state == 0 && isTop != wantTop) state = 1;
            if (state == 1)
            {
                kk = 1f - Mathf.Exp(-26f * dt);
                var v = Mathf.Lerp(cur, 0f, kk);
                if (v < 0.06f)
                {
                    doSwap();
                    state = 2;
                    return v;
                }
                return v;
            }
            if (state == 2)
            {
                kk = 1f - Mathf.Exp(-26f * dt);
                var v2 = Mathf.Lerp(cur, target, kk);
                if (Mathf.Abs(v2 - target) < 0.05f) state = 0;
                return v2;
            }
            return Mathf.Lerp(cur, target, kk);
        }

        static void MoveHandLayer(RectTransform rt, ref bool isTop, bool wantTop)
        {
            if (rt == null || isTop == wantTop) return;
            var target = wantTop ? _handLayer : _handLayerBot;
            if (target == null || rt.parent == target) { isTop = wantTop; return; }
            isTop = wantTop;
            rt.SetParent(target, false);
        }

        static readonly Dictionary<Sprite, Vector2> _posePivot = new Dictionary<Sprite, Vector2>();

        static readonly Dictionary<Sprite, Vector2> _pivotCache = new Dictionary<Sprite, Vector2>();

        /// <summary>姿势锚点 = 该图"不透明顶部质心" + 让握拳姿势对上游戏 pivot 的固定偏移。
        /// 这样握拳（点按键用）仍然落在游戏配置的 pivot 上，其它姿势的指尖也对到同一点（NKL 2026-12-04）。</summary>
        static Vector2 PivotFor(Sprite sp)
        {
            var gamePivot = new Vector2(Mathf.Clamp01(ReplayPlugin.HandPivotX), Mathf.Clamp01(ReplayPlugin.HandPivotY));
            if (sp == null) return gamePivot;

            // 全部姿势统一用游戏 pivot（NKL 2026-12-04）；
            // 个别姿势若确实需要微调，用 [Replay] HandPivotTable = 名字=x,y 覆盖。
            Vector2 cfgPivot;
            if (ReplayPlugin.TryPosePivot(sp.name, out cfgPivot)) return cfgPivot;
            return gamePivot;
        }

        static Vector2 StickAnchor(int i, float w, float h)
        {
            return new Vector2((U[i] - 0.5f) * 2f * w, (V[i] - 0.5f) * 2f * h);
        }

        /// <summary>按触点所在半边分给对应那只手；那只已被占就给它剩下的一只。</summary>
        // 触摸板在手柄图上的实际矩形（来自 assets/pad_map.json 的 touchpad 字段，原图 518×349，原点左上）
        const float PadImgW = 518f, PadImgH = 349f;
        const float TpX1 = 168f, TpY1 = 12f, TpX2 = 349f, TpY2 = 117f;

        /// <summary>触摸板的 0..1 坐标 → 图上"触摸板那块区域"内的坐标（不再铺满整张图）。</summary>
        static Vector2 MapTouch(float tx, float ty, float w, float h)
        {
            float nx = (TpX1 + Mathf.Clamp01(tx) * (TpX2 - TpX1)) / PadImgW;
            float ny = (TpY1 + Mathf.Clamp01(ty) * (TpY2 - TpY1)) / PadImgH;   // 原点在上
            return new Vector2((nx - 0.5f) * 2f * w, (0.5f - ny) * 2f * h);
        }

        static void Assign(float x, float y, ref bool hitA, ref bool hitB, ref Vector2 posA, ref Vector2 posB,
                           bool left, float w, float h)
        {
            var p = MapTouch(x, y, w, h);
            bool wantA = !left;    // 右半 → 右手 A
            if (wantA && !hitA) { hitA = true; posA = p; return; }
            if (!wantA && !hitB) { hitB = true; posB = p; return; }
            if (!hitA) { hitA = true; posA = p; return; }
            if (!hitB) { hitB = true; posB = p; }
        }

        static Sprite _dotSprite;

        static Sprite DotSprite()
        {
            if (_dotSprite != null) return _dotSprite;
            int n = 16;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n - 0.5f, dy = (y + 0.5f) / n - 0.5f;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01((0.42f - d) / 0.06f);
                    tex.SetPixel(x, y, new Color(1f, 0.25f, 0.25f, a));
                }
            tex.Apply();
            _dotSprite = Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f);
            return _dotSprite;
        }

        static RectTransform MakeDot(string name, RectTransform parent)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(11f, 11f);
            var im = go.GetComponent<Image>();
            im.sprite = DotSprite();
            im.raycastTarget = false;
            im.color = new Color(1f, 1f, 1f, 0.85f);
            go.SetActive(false);   // 默认不显示：只在 Debug/PadTouchDot 打开时才由 UpdateHands 点亮
            return rt;
        }

        static Image MakeHand(string name, RectTransform parent, bool mirrored)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            // 锚点 = 指尖（由抓取时从游戏精灵的 pivot 推出来），不是图片中心
            rt.pivot = new Vector2(Mathf.Clamp01(ReplayPlugin.HandPivotX), Mathf.Clamp01(ReplayPlugin.HandPivotY));
            rt.sizeDelta = new Vector2(120f, 120f);
            var img = go.GetComponent<Image>();
            img.raycastTarget = false;
            img.preserveAspect = true;
            img.color = new Color(1f, 1f, 1f, 0f);
            if (mirrored) rt.localScale = new Vector3(-1f, 1f, 1f);   // 左手镜像
            if (name == "handR") _handRt = rt; else _handRt2 = rt;
            return img;
        }

        static void TryAttachHand()
        {
            if (_handImg == null) return;
            if (_handImg.gameObject.activeSelf) return;
            if (Time.unscaledTime < _nextHandTry) return;
            _nextHandTry = Time.unscaledTime + 2f;
            try
            {
                var hs = ReplayUiAssets.MinigameHand();
                if (hs == null || hs.Length == 0) return;
                _handHover = hs[0];
                _handClick = hs.Length > 1 ? hs[1] : hs[0];
                // 01/02 两套握姿（NKL 2026-12-04）：从 hand_dump 的散图里取，取不到就算了
                // 待机 = pool_01（GraspIdle2），摇杆 = pool_02（GraspClick）；触摸板的按下仍用抓到的那张 click
                // 只认 pak（NKL 2026-12-04）：分发版没有散图，读不到就不显示手
                var idlePose = ReplayUiAssets.LoadPoseSprite("handpose_pool_01_handGraspIdle2.png");
                if (idlePose == null)
                {
                    ReplayLog.Info("ui: pak 里没有 handpose_pool_01，手不显示");
                    return;
                }
                _handHover = idlePose;
                _handPose2 = ReplayUiAssets.LoadPoseSprite("handpose_pool_02_handGraspClick.png") ?? _handHover;
                // 按下帧用"指点 click"（游戏开锁小游戏实际用的就是这张，对应 pool_05），
                // 不再用握拳 click，否则一按所有手都变拳头（NKL 2026-12-04）
                _handClick = ReplayUiAssets.LoadPoseSprite("handpose_pool_05_handPointClick.png") ?? _handClick;
                // 触摸板姿态用"指点"图，但锚点用最开始那个游戏 pivot（NKL 2026-12-04：那个最准）
                _handTouchPose = ReplayUiAssets.LoadPoseSprite("handpose_pool_04_handPointIdle2.png") ?? _handHover;
                _handTouchClick = ReplayUiAssets.LoadPoseSprite("handpose_pool_05_handPointClick.png") ?? _handClick;
                ReplayLog.Info("ui: 手姿势 01=" + (_handHover != null ? _handHover.name : "-") + " 02=" + (_handPose2 != null ? _handPose2.name : "-"));
                _handImg.sprite = _handHover;
                if (_handImg2 != null) _handImg2.sprite = _handHover;

                // 500%（NKL）：按精灵原始尺寸放大，避免不同小游戏的图大小不一
                float scale = Mathf.Clamp(ReplayPlugin.HandScale, 1f, 12f);
                float sw = _handHover.rect.width > 1f ? _handHover.rect.width : 96f;
                float sh = _handHover.rect.height > 1f ? _handHover.rect.height : 96f;
                if (_handRt != null)
                {
                    _handRt.sizeDelta = new Vector2(sw * scale, sh * scale);
                    _handRt.pivot = new Vector2(Mathf.Clamp01(ReplayPlugin.HandPivotX), Mathf.Clamp01(ReplayPlugin.HandPivotY));
                }
                if (_handRt2 != null)
                {
                    _handRt2.sizeDelta = new Vector2(sw * scale, sh * scale);
                    // 左手：pivot 与右手相同。scale.x=-1 是绕 pivot 翻转的，指尖仍在 pivot 上，
                    // 之前把 X 反过来会让整只手位移到另一侧（NKL 2026-12-03 反馈"左手位置不对"）。
                    _handRt2.pivot = new Vector2(Mathf.Clamp01(ReplayPlugin.HandPivotX), Mathf.Clamp01(ReplayPlugin.HandPivotY));
                }

                _handImg.gameObject.SetActive(true);
                if (_handImg2 != null) _handImg2.gameObject.SetActive(true);
                _handState = -1; _handState2 = -1; _handPosInit = false;
            }
            catch { }
        }

        static RectTransform _panelInner;   // 面板内容容器：缩放在它身上，遮罩留在外面不跟着缩
        static float _panelScale = 1f;
        static float _nextTrigLog;

        /// <summary>扳机绑了"线性放大/缩小"时，按压力度把整块面板从 60% 缩到 45%（NKL 2026-12-04）。</summary>
        static void ApplyTriggerScale()
        {
            if (_panelRt == null) return;
            float target = 1f;
            if (ReplayPlugin.PadPanelZoomAnim && ReplayPadHid.TryRead(out float lt, out float rt))
            {
                string bL = ReplayPadBind.Get(17), bR = ReplayPadBind.Get(18);
                bool useL = bL == "zoomin_analog" || bL == "zoomout_analog";
                bool useR = bR == "zoomin_analog" || bR == "zoomout_analog";
                // ±3%（NKL 2026-12-04）：线性放大让面板略胀、线性缩小让它略缩
                float inAmt = 0f, outAmt = 0f;
                if (useL) { if (bL == "zoomin_analog") inAmt += lt; else outAmt += lt; }
                if (useR) { if (bR == "zoomin_analog") inAmt += rt; else outAmt += rt; }
                float p = Mathf.Clamp(inAmt - outAmt, -1f, 1f);
                float amt = Mathf.Clamp(ReplayPlugin.PadPanelScaleAmount, 0f, 0.2f);
                target = 1f + p * amt;

                if (Mathf.Abs(p) > 0.05f && Time.unscaledTime >= _nextTrigLog)
                {
                    _nextTrigLog = Time.unscaledTime + 0.6f;
                    ReplayLog.Info("padpanel trig: b17=" + bL + " b18=" + bR
                        + " lt=" + lt.ToString("0.00") + " rt=" + rt.ToString("0.00")
                        + " in=" + inAmt.ToString("0.00") + " out=" + outAmt.ToString("0.00")
                        + " target=" + target.ToString("0.000"));
                }
            }
            float k = 1f - Mathf.Exp(-12f * Mathf.Min(0.05f, Time.unscaledDeltaTime));
            _panelScale = Mathf.Lerp(_panelScale, target, k);
            var targetRt = _panelInner != null ? _panelInner : _panelRt;
            if (Mathf.Abs(targetRt.localScale.x - _panelScale) > 0.001f)
                targetRt.localScale = new Vector3(_panelScale, _panelScale, 1f);
        }

        static void ApplyFeedback()
        {
            bool anyPressed = false;
            for (int i = 0; i < Idx.Length; i++)
            {
                var tx = _tagText[i];
                if (tx == null) continue;
                bool on = false;
                try { on = ReplayPadState.Pressed(Idx[i]); } catch { }
                // 绑定表可能在设置页里刚被改过：文字每帧对一遍，变了就重排（原来要等下一次 relayout 才显示）
                string wantLabel = Label(i);   // Label 收的是数组下标（内部再映射 Idx[i]），别再套一层
                if (tx.text != wantLabel)
                {
                    FitTag(i, tx);
                    _wid[i] = _fitW[i];
                    if (i < _tags.Count && _tags[i] != null) _tags[i].sizeDelta = new Vector2(_fitW[i], TagH);
                    _laidW = -1f;   // 触发下一帧重排引线
                }

                // 文字始终保持亮色（NKL 2026-12-04），按下反馈只体现在下划线上
                if (tx.color != TagNormal) tx.color = TagNormal;
                anyPressed |= on;
                var ul = _tagUl[i];
                if (ul != null)
                {
                    var uc = on ? UlPressed : UlNormal;
                    if (ul.color != uc) ul.color = uc;
                }
            }

            // 手：没按 = 悬浮帧，按了 = 按下帧（顺带轻微上抬，像真按下去）
            if (_handImg == null || !_handImg.gameObject.activeSelf) TryAttachHand();
            if (_handImg != null && _handHover != null) UpdateHands(anyPressed);
        }

        static void DestroyPanel()
        {
            _ext = null;
            if (_panel != null) UnityEngine.Object.Destroy(_panel);
            _panel = null; _panelRt = null; _imgRt = null;
            _tags.Clear(); _lines.Clear(); _dashRaw.Clear(); _laidW = -1f;
            for (int i = 0; i < _tagText.Length; i++) { _tagText[i] = null; _tagUl[i] = null; }
        }

        static void EnsurePanel(RectTransform content)
        {
            if (_tex == null) _tex = ReplayUiAssets.GamepadArt();
            if (_tex == null) return;
            if (_frame == null) _frame = FrameSprite();

            if (_panel == null) Build(content);

            float cw = content.rect.width;
            if (cw <= 1f)
            {
                if (Time.unscaledTime >= _nextErr) { _nextErr = Time.unscaledTime + 3f; ReplayLog.Warn("padpanel: content 宽度为 " + cw.ToString("0.0") + "，暂不布局"); }
                return;
            }
            ApplyFeedback();
            ApplyTriggerScale();
            if (Mathf.Abs(cw - _laidW) < 0.5f && Time.unscaledTime < _nextRelayout) return;
            _nextRelayout = Time.unscaledTime + 1f;
            Layout(content, cw);
        }

        static void Build(RectTransform content)
        {
            // 每次进设置页都给手部精灵一次重新检查的机会（先把缓存清掉）：
            // 否则 MinigameHand() 的"只找一次"会让新抓的手必须重启才出现（NKL 2026-12-04）。
            try { ReplayUiAssets.ResetHandCache(); } catch { }
            _nextHandTry = 0f;

            _panel = new GameObject("ReplayPadPanel", typeof(RectTransform), typeof(RectMask2D));
            _panel.transform.SetParent(content, false);
            _panelRt = (RectTransform)_panel.transform;
            _panelRt.anchorMin = new Vector2(0.5f, 1f);
            _panelRt.anchorMax = new Vector2(0.5f, 1f);
            _panelRt.pivot = new Vector2(0.5f, 1f);

            var igo = new GameObject("art", typeof(RectTransform), typeof(RawImage));
            igo.transform.SetParent(_panel.transform, false);
            _imgRt = (RectTransform)igo.transform;
            _imgRt.anchorMin = _imgRt.anchorMax = new Vector2(0.5f, 0.5f);
            var raw = igo.GetComponent<RawImage>();
            raw.texture = _tex; raw.color = Color.white; raw.raycastTarget = true;
            igo.AddComponent<ReplayPadClick>();

            for (int i = 0; i < Idx.Length; i++)
            {
                var lgo = new GameObject("ln" + i, typeof(RectTransform), typeof(RawImage));
                lgo.transform.SetParent(_panel.transform, false);
                var lrt = (RectTransform)lgo.transform;
                lrt.anchorMin = lrt.anchorMax = new Vector2(0.5f, 0.5f);
                lrt.pivot = new Vector2(0f, 0.5f);
                var li = lgo.GetComponent<RawImage>();
                li.texture = DashTex();
                li.uvRect = new Rect(0f, 0f, 4f, 1f);
                li.color = new Color(1f, 1f, 1f, 0.5f); li.raycastTarget = false;   // 虚线：50% 透明
                _lines.Add(lrt);
                _dashRaw.Add(li);

                var tgo = new GameObject("tag" + i, typeof(RectTransform), typeof(Image), typeof(Button));
                tgo.transform.SetParent(_panel.transform, false);
                var trt = (RectTransform)tgo.transform;
                trt.anchorMin = trt.anchorMax = new Vector2(0.5f, 0.5f);
                trt.sizeDelta = new Vector2(TagW, TagH);
                var im = tgo.GetComponent<Image>();
                im.sprite = null; im.type = Image.Type.Simple;
                im.color = new Color(0f, 0f, 0f, 0.0f);    // 完全透明：只保留文字和下划线

                // 工程图风格：文字下面一条横线，引线从横线末端连到按键
                var ugo = new GameObject("ul", typeof(RectTransform), typeof(Image));
                ugo.transform.SetParent(tgo.transform, false);
                var urt = (RectTransform)ugo.transform;
                urt.anchorMin = new Vector2(0f, 0f);
                urt.anchorMax = new Vector2(1f, 0f);
                urt.pivot = new Vector2(0.5f, 0f);
                urt.offsetMin = new Vector2(2f, 1f);
                urt.offsetMax = new Vector2(-2f, 3f);
                var uim = ugo.GetComponent<Image>();
                uim.color = new Color(1f, 1f, 1f, 0.5f);   // 下划线：50% 透明
                uim.raycastTarget = false;
                int idx = Idx[i];
                tgo.GetComponent<Button>().onClick.AddListener(() => { ReplayPadBind.Selecting = idx; });

                if (i == 0)
                {
                    // 手放在面板右下角（只建一次）
                    // 手挂在手柄图下面：坐标以图中心为原点，方便"跟着触点走"
                    _handImg = MakeHand("handR", _imgRt, false);
                    _handImg2 = MakeHand("handL", _imgRt, true);
                    _handImg.gameObject.SetActive(false);   // 先藏；拿到精灵再显示（跑过一次小游戏后才有）
                    _handImg2.gameObject.SetActive(false);
                    TryAttachHand();
                }

                var xgo = new GameObject("txt", typeof(RectTransform), typeof(Text));
                xgo.transform.SetParent(tgo.transform, false);
                var xrt = (RectTransform)xgo.transform;
                xrt.anchorMin = Vector2.zero; xrt.anchorMax = Vector2.one;
                xrt.offsetMin = new Vector2(6f, 1f); xrt.offsetMax = new Vector2(-4f, -1f);
                var tx = xgo.GetComponent<Text>();
                tx.fontSize = 14; tx.color = new Color(0.95f, 0.97f, 1f); tx.alignment = TextAnchor.MiddleLeft;
                tx.horizontalOverflow = HorizontalWrapMode.Overflow;
                try { if (ReplayUiAssets.GameFont != null) tx.font = ReplayUiAssets.GameFont; } catch { }
                _tagText[i] = tx; _tagUl[i] = uim;
                FitTag(i, tx);
                _wid[i] = _fitW[i];
                trt.sizeDelta = new Vector2(_fitW[i], TagH);
                _tags.Add(trt);
            }

            // 手必须在最上层：UI 是按兄弟顺序绘制的，标签/引线是在循环里后建的，
            // 所以把手挪到 _panel 下并置为最后一个兄弟（NKL 2026-12-03）。
            try
            {
                // 用一个和手柄图同心的透明层承接双手：坐标语义不变（仍是图中心为原点），
                // 但层级可以排到所有标签/引线之后 → 手永远在最上面。
                if (_handLayer == null) _handLayer = MakeLayer("handLayerTop");
                if (_handLayerBot == null) _handLayerBot = MakeLayer("handLayerBot");
                if (_handRt != null) _handRt.SetParent(_handLayer, false);
                if (_handRt2 != null) _handRt2.SetParent(_handLayer, false);
                // 顶层排到最后（盖住文字），底层排到 art 之后（文字/引线之前）
                // 缩放用内层容器：面板自己的 RectMask2D 不动，内容整体缩，不会露出未渲染区/切手
                if (_panelInner == null)
                {
                    var igo2 = new GameObject("inner", typeof(RectTransform));
                    igo2.transform.SetParent(_panel.transform, false);
                    var irt = (RectTransform)igo2.transform;
                    irt.anchorMin = irt.anchorMax = new Vector2(0.5f, 0.5f);
                    irt.pivot = new Vector2(0.5f, 0.5f);
                    irt.sizeDelta = Vector2.zero;
                    irt.anchoredPosition = Vector2.zero;
                    _panelInner = irt;

                    var kids = new List<Transform>();
                    for (int ci = 0; ci < _panel.transform.childCount; ci++) kids.Add(_panel.transform.GetChild(ci));
                    foreach (var kd in kids) if (kd != irt) kd.SetParent(irt, false);
                }

                if (ReplayPlugin.PadTouchDot && _handLayer != null)
                {
                    if (_touchDot1 == null) _touchDot1 = MakeDot("touchDot1", _handLayer);
                    if (_touchDot2 == null) _touchDot2 = MakeDot("touchDot2", _handLayer);
                }

                _handLayer.SetAsLastSibling();
                _handLayerBot.SetSiblingIndex(Mathf.Min(1, _panel.transform.childCount - 1));
            }
            catch { }
        }

        static Sprite FrameSprite()
        {
            try
            {
                var t = Type.GetType("Together.UIBullshit, CasualtiesMP");
                if (t == null) return null;
                var bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                // 用游戏的 "nano"（细线/light）面板贴图，边框厚度取原来的一半
                var tex = t.GetField("unscaled_uiBlockNano", bf)?.GetValue(null) as Texture2D;
                var borderF = t.GetField("uiBlockNanoBorderSize", bf);
                int b = borderF != null ? Convert.ToInt32(borderF.GetValue(null)) : 8;
                if (tex == null)
                {
                    tex = t.GetField("unscaled_uiBlockSmall", bf)?.GetValue(null) as Texture2D;
                    borderF = t.GetField("uiBlockSmallBorderSize", bf);
                    b = borderF != null ? Convert.ToInt32(borderF.GetValue(null)) : 12;
                }
                if (tex == null) return null;
                b = Mathf.Max(2, b / 2);   // 粗细 50%
                return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f, 0,
                    SpriteMeshType.FullRect, new Vector4(b, b, b, b));
            }
            catch { return null; }
        }

        static void Layout(RectTransform content, float cw)
        {
            _laidW = cw;
            float imgW = cw * 0.50f;   // NKL 2026-12-03：手柄图放大到内容区宽度的 50%
            float imgH = imgW * _tex.height / Mathf.Max(1, _tex.width);
            if (_imgRt != null) _imgRt.sizeDelta = new Vector2(imgW, imgH);

            var left = new List<int>(); var right = new List<int>();
            for (int i = 0; i < Idx.Length; i++) (U[i] < 0.5f ? left : right).Add(i);
            left.Sort((a, b) => V[b].CompareTo(V[a]));
            right.Sort((a, b) => V[b].CompareTo(V[a]));

            // 触摸板左右提到最上面；其余微调：十字右↔下、□↔×
            MoveToFront(left, 11);
            MoveToFront(right, 12);
            SwapById(left, 4, 2);
            SwapById(right, 8, 7);

            // 双圆心：左右各一个，圆心在图内 1/4 处，半径可以做大
            float centerOff = imgW * 0.25f;
            float R = (imgW * 0.55f + TagW / 2f + 30f) * 0.8f;   // 半径缩小两成
            float sideW = Mathf.Max(TagW + 24f, centerOff + R + TagW / 2f + 8f - imgW / 2f);
            float panelW = imgW + 2f * sideW;
            // 上下各留图片高度 50% 给标签，标签在整块面板里从上到下均匀展开
            float panelH = imgH * 2f;
            _panelRt.sizeDelta = new Vector2(panelW, panelH);

            PlaceColumn(left, -1, imgW, imgH, panelH, R, panelW, centerOff);
            PlaceColumn(right, +1, imgW, imgH, panelH, R, panelW, centerOff);

            // 用世界角点换到内容局部坐标求"最低点"，不再假设行的锚点写法
            float minY = 0f;
            var corners = new Vector3[4];
            for (int i = 0; i < content.childCount; i++)
            {
                var c = content.GetChild(i) as RectTransform;
                if (c == null || c == _panelRt || c.IsChildOf(_panelRt)) continue;
                c.GetWorldCorners(corners);
                for (int k = 0; k < 4; k++)
                {
                    float ly = content.InverseTransformPoint(corners[k]).y;
                    if (ly < minY) minY = ly;
                }
            }

            float topY = minY - 8f;                        // 面板顶边
            _panelRt.anchoredPosition = new Vector2(0f, topY);
            float need = Mathf.Max(-topY + panelH + 8f, 200f);
            content.sizeDelta = new Vector2(content.sizeDelta.x, need);

            if (Time.unscaledTime >= _nextDiag)
            {
                _nextDiag = Time.unscaledTime + 2f;
                ReplayLog.Info("padpanel: children=" + content.childCount + " minY=" + minY.ToString("0.0")
                    + " topY=" + topY.ToString("0.0") + " panelH=" + panelH.ToString("0.0")
                    + " imgW=" + imgW.ToString("0.0") + " imgH=" + imgH.ToString("0.0")
                    + " contentH=" + content.rect.height.ToString("0.0")
                    + " pivotY=" + content.pivot.y.ToString("0.00") + " scale=" + content.lossyScale.y.ToString("0.00"));
            }
        }

        /// <summary>按当前文字（中/英长度不同）计算标签宽度，下划线随之伸缩。</summary>
        static void FitTag(int i, Text tx)
        {
            try
            {
                tx.text = Label(i);
                var gen = new TextGenerator();
                var settings = tx.GetGenerationSettings(Vector2.zero);
                float w = gen.GetPreferredWidth(tx.text, settings) / Mathf.Max(0.01f, tx.pixelsPerUnit) + 12f;
                w = Mathf.Clamp(w, 60f, TagW + 80f);
                _fitW[i] = w;
            }
            catch { _fitW[i] = TagW; }
        }

        static void PlaceColumn(List<int> list, int side, float imgW, float imgH, float panelH, float R, float panelW, float centerOff)
        {
            int n = list.Count;
            float top = panelH / 2f - TagH / 2f - 4f;
            float bot = -panelH / 2f + TagH / 2f + 4f;
            float minGap = TagH + 14f;              // 稍微宽松一点
            float maxCx = panelW / 2f - TagW / 2f - 6f;

            // 初始：真正按角度铺满 ±50° 圆弧（圆心在图中心，半径 R）
            float[] ys = new float[n];
            float[] xs = new float[n];
            for (int k = 0; k < n; k++)
            {
                float t = n > 1 ? k / (float)(n - 1) : 0.5f;
                float ang = Mathf.Deg2Rad * (-50f + 100f * t);
                ys[k] = Mathf.Clamp(-Mathf.Sin(ang) * R, bot, top);
                float ax = side * (centerOff + R * Mathf.Cos(ang));   // 以各自侧圆心展开
                xs[k] = side * Mathf.Min(Mathf.Abs(ax), maxCx);
            }
            for (int iter = 0; iter < 12; iter++)
            {
                for (int k = 0; k < n - 1; k++)
                {
                    float gap = ys[k] - ys[k + 1];          // 上大下小
                    if (gap >= minGap) continue;
                    float push = (minGap - gap) * 0.5f;
                    ys[k] += push;
                    ys[k + 1] -= push;
                }
                for (int k = 0; k < n; k++) ys[k] = Mathf.Clamp(ys[k], bot, top);
            }

            for (int k = 0; k < list.Count; k++)
            {
                int i = list[k];
                var trt = _tags[i];
                float y = ys[k];
                float cx = xs[k];
                _baseX[i] = cx; _baseY[i] = y;
                trt.sizeDelta = new Vector2(_fitW[i], TagH);
                _wid[i] = _fitW[i];
                trt.anchoredPosition = new Vector2(cx, y);

                float bx = (U[i] - 0.5f) * imgW;
                float by = (V[i] - 0.5f) * imgH;
                _btnX[i] = bx; _btnY[i] = by;
                float halfW = _wid[i] / 2f - 2f;   // 与下划线末端对齐（悬停加宽时同步）
                Vector2 edge = new Vector2(cx + (side < 0 ? halfW : -halfW), y - TagH / 2f + 2f);
                Vector2 d = new Vector2(bx, by) - edge;
                var lrt = _lines[i];
                lrt.anchoredPosition = edge;
                SetLineLen(i, d.magnitude);
                lrt.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
            }
        }

        /// <summary>鼠标悬停某条时，附近同侧标签让开一小段（带缓动）。</summary>
        static void Animate()
        {
            if (_panel == null || _tags.Count == 0) return;
            try
            {
                Vector2 mouse = Input.mousePosition;
                int hover = -1;
                for (int i = 0; i < _tags.Count; i++)
                {
                    var t = _tags[i];
                    if (t == null) continue;
                    if (RectTransformUtility.RectangleContainsScreenPoint(t, mouse, null)) { hover = i; break; }
                }

                float k = 1f - Mathf.Exp(-10f * Time.unscaledDeltaTime);
                for (int i = 0; i < _tags.Count; i++)
                {
                    float target = 0f;
                    if (hover >= 0 && i != hover && Mathf.Sign(_baseX[i]) == Mathf.Sign(_baseX[hover]))
                    {
                        float d = Mathf.Abs(_baseY[i] - _baseY[hover]);
                        float fall = Mathf.Clamp01(1f - d / (TagH * 3.2f));
                        if (fall > 0f) target = Mathf.Sign(_baseY[i] - _baseY[hover]) * 12f * fall;
                    }
                    _push[i] = Mathf.Lerp(_push[i], target, k);

                    var t = _tags[i];
                    if (t == null) continue;
                    float wantW = (hover == i) ? _fitW[i] + 18f : _fitW[i];
                    _wid[i] = Mathf.Lerp(_wid[i], wantW, 1f - Mathf.Exp(-6f * Time.unscaledDeltaTime));  // 缓出
                    t.sizeDelta = new Vector2(_wid[i], TagH);
                    t.anchoredPosition = new Vector2(_baseX[i], _baseY[i] + _push[i]);

                    var l = _lines[i];
                    if (l != null)
                    {
                        float hw = _wid[i] / 2f - 2f;
                        Vector2 edge = new Vector2(_baseX[i] + (Mathf.Sign(_baseX[i]) < 0 ? hw : -hw),
                            _baseY[i] + _push[i] - TagH / 2f + 2f);   // 对齐下划线，不是框中心
                        Vector2 d2 = new Vector2(_btnX[i] - edge.x, _btnY[i] - edge.y);
                        l.anchoredPosition = edge;
                        SetLineLen(i, d2.magnitude);
                        l.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(d2.y, d2.x) * Mathf.Rad2Deg);
                    }
                }
            }
            catch { }
        }

        /// <summary>order 里存的是数组下标（0..13），这里按“按键编号”换位。</summary>
        static void MoveToFront(List<int> order, int id)
        {
            int a = Array.IndexOf(Idx, id);
            if (a < 0) return;
            int ia = order.IndexOf(a);
            if (ia <= 0) return;
            order.RemoveAt(ia);
            order.Insert(0, a);
        }

        static void SwapById(List<int> order, int idA, int idB)
        {
            int a = Array.IndexOf(Idx, idA), b = Array.IndexOf(Idx, idB);
            if (a < 0 || b < 0) return;
            int ia = order.IndexOf(a), ib = order.IndexOf(b);
            if (ia < 0 || ib < 0) return;
            int t = order[ia]; order[ia] = order[ib]; order[ib] = t;
        }

        static string Label(int i) => ReplayPadBind.ZhOf(ReplayPadBind.Get(Idx[i]));
    }
}
