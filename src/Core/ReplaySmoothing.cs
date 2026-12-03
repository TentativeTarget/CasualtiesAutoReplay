using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 慢放插帧 v2。
    ///
    /// v1 的毛病：直接用 SmoothDamp 追"最近一次数据帧的位置"，而目标位置是**阶梯状**的，
    /// 每来一个包就往前跳一格 → 追到就停、再来再追，看起来就是"丢包式的一顿"。
    ///
    /// v2 改成**速度外推 + 稳态修正**：
    ///   - 每个数据帧到达时算出这一段的速度（位置差 / 真实时间差），并做指数平滑，避免抖动；
    ///   - 每帧的目标位置 = 最后权威位置 + 速度 × 已过去的时间（外推）；
    ///   - 渲染位置再用一个很短的 SmoothDamp 贴上去，只负责吸收修正量。
    /// 这样包到达时只是"修正速度"，不会重新加速/刹停，视觉上是连续速度。
    ///
    /// 另外整段逻辑挂在 Camera.onPreCull：所有 Update/LateUpdate/物理都跑完、真正渲染前才写 transform，
    /// 否则游戏可能在我们的 Update 之后再写一次，画面就会闪回权威位置（也是"顿一下"的来源之一）。
    /// </summary>
    internal static class ReplaySmoothing
    {
        struct Track
        {
            public Vector2 LastPos;    // 最近一次数据帧的权威位置
            public float LastTime;     // 该数据帧到达的真实时间
            public Vector2 Vel;        // 平滑后的速度（单位/秒，真实时间）
            public Vector2 Rendered;   // 我们写回 transform 的位置
            public Vector2 DampVel;    // SmoothDamp 用
        }

        static readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();
        static readonly List<Body> _buf = new List<Body>(128);
        static bool _hooked;

        public static bool Enabled = true;
        public static int ActiveCount { get { return _tracks.Count; } }

        public static void Reset() { _tracks.Clear(); }

        /// <summary>由插件 Update 调用：只负责挂回调，真正的写入在 onPreCull。</summary>
        public static void Tick()
        {
            if (ReplayPlugin.DisableCameraHooks) return;
            if (!_hooked)
            {
                _hooked = true;
                Camera.onPreCull += _ => Apply();   // 相机裁剪/渲染前最后一步
            }
        }

        static void Apply()
        {
            if (!Enabled || !ReplayPump.IsActive || ReplayPump.IsPaused || ReplayPump.Speed >= 0.999f)
            {
                if (_tracks.Count > 0) _tracks.Clear();
                return;
            }

            try
            {
                float now = Time.realtimeSinceStartup;
                float dt = Time.unscaledDeltaTime;
                if (dt <= 0f) return;

                // 数据帧间隔（真实时间）：30Hz × 速度
                float tickGap = 1f / Mathf.Max(1f, 30f * Mathf.Max(0.05f, ReplayPump.Speed));
                // 只吸收"修正量"，所以时间常数很短；主要位移由速度外推负责
                float smoothTime = Mathf.Clamp(tickGap * 0.35f, 0.02f, 0.12f);
                float maxExtrapolate = tickGap * 2.5f;

                Vector2 eye = Camera.main != null ? (Vector2)Camera.main.transform.position : Vector2.zero;

                _buf.Clear();
                foreach (var b in Object.FindObjectsOfType<Body>())
                {
                    if (b == null || b.transform == null) continue;
                    if (Vector2.Distance((Vector2)b.transform.position, eye) > 45f) continue;
                    _buf.Add(b);
                }

                for (int i = 0; i < _buf.Count; i++)
                {
                    var b = _buf[i];
                    if (b == null) continue;

                    var rb = b.rb;
                    if (rb != null && rb.simulated && rb.velocity.sqrMagnitude > 25f) continue;   // 物理驱动的别碰

                    int id = b.GetInstanceID();
                    Vector2 cur = (Vector2)b.transform.position;

                    Track t;
                    if (!_tracks.TryGetValue(id, out t))
                    {
                        t.LastPos = cur; t.LastTime = now;
                        t.Vel = Vector2.zero; t.Rendered = cur; t.DampVel = Vector2.zero;
                        _tracks[id] = t;
                        continue;
                    }

                    // transform 与"我们上次写回的值"不同 → 游戏刚写入了新数据帧
                    if (Vector2.Distance(cur, t.Rendered) > 0.02f)
                    {
                        float gap = now - t.LastTime;
                        if (Vector2.Distance(cur, t.Rendered) > 8f || gap <= 0.0001f)
                        {
                            // 传送 / 出生 / seek：直接吸附并清速度，别拉丝
                            t.LastPos = cur; t.LastTime = now;
                            t.Vel = Vector2.zero; t.Rendered = cur; t.DampVel = Vector2.zero;
                            _tracks[id] = t;
                            continue;
                        }

                        Vector2 inst = (cur - t.LastPos) / gap;              // 这一段的速度
                        t.Vel = Vector2.LerpUnclamped(t.Vel, inst, 0.6f);     // 指数平滑，压抖动
                        t.LastPos = cur;
                        t.LastTime = now;
                    }

                    // 速度外推：包之间让目标继续匀速前进
                    float ahead = Mathf.Min(now - t.LastTime, maxExtrapolate);
                    Vector2 predicted = t.LastPos + t.Vel * ahead;

                    t.Rendered = Vector2.SmoothDamp(t.Rendered, predicted, ref t.DampVel, smoothTime, Mathf.Infinity, dt);
                    _tracks[id] = t;

                    if (Vector2.Distance((Vector2)b.transform.position, t.Rendered) > 0.0005f)
                        b.transform.position = new Vector3(t.Rendered.x, t.Rendered.y, b.transform.position.z);
                }

                if (_tracks.Count > _buf.Count * 3 + 64)
                {
                    var keep = new HashSet<int>();
                    for (int i = 0; i < _buf.Count; i++) if (_buf[i] != null) keep.Add(_buf[i].GetInstanceID());
                    var drop = new List<int>();
                    foreach (var kv in _tracks) if (!keep.Contains(kv.Key)) drop.Add(kv.Key);
                    for (int i = 0; i < drop.Count; i++) _tracks.Remove(drop[i]);
                }
            }
            catch { }
        }
    }
}