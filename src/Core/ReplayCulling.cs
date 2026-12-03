using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 回放期对象裁剪（实验）：把远离相机的 BuildingEntity / 粒子 / 灯光关掉，
    /// 靠近再恢复，用来验证「每 2 秒 130ms」是否和场景规模相关。
    /// 只动渲染相关与被裁对象的脚本 enabled，不改网络/录制数据。
    /// </summary>
    internal static class ReplayCulling
    {
        sealed class Entry
        {
            public GameObject Go;
            public Renderer[] Rs;
            public ParticleSystem[] Ps;
            public Behaviour[] Bs;
            public bool Hidden;
        }

        static readonly List<Entry> _entries = new List<Entry>();
        static float _next;
        static Vector2 _cam;
        static int _hiddenLogs;

        public static void Reset()
        {
            RestoreAll();
            _entries.Clear();
            _next = 0f;
            _hiddenLogs = 0;
        }

        public static void RestoreAll()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e == null || e.Go == null) continue;
                try
                {
                    if (e.Rs != null) foreach (var r in e.Rs) if (r != null) r.enabled = true;
                    if (e.Bs != null) foreach (var b in e.Bs) if (b != null) b.enabled = true;
                    e.Hidden = false;
                }
                catch { }
            }
        }

        public static void Tick()
        {
            if (!ReplayPlugin.CullFarObjects || !ReplayPump.IsActive) return;
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + Mathf.Max(0.5f, ReplayPlugin.CullInterval);

            try
            {
                var cam = Camera.main;
                _cam = cam != null ? (Vector2)cam.transform.position : Vector2.zero;

                if (_entries.Count == 0) Collect();

                float r2 = ReplayPlugin.CullRadius * ReplayPlugin.CullRadius;
                int hidden = 0, total = 0;
                foreach (var e in _entries)
                {
                    if (e == null || e.Go == null) continue;
                    total++;
                    bool far = ((Vector2)e.Go.transform.position - _cam).sqrMagnitude > r2;
                    if (far == e.Hidden) continue;
                    try
                    {
                        if (far)
                        {
                            if (e.Rs != null) foreach (var r in e.Rs) if (r != null) r.enabled = false;
                            if (e.Bs != null) foreach (var b in e.Bs) if (b != null) b.enabled = false;
                            if (e.Ps != null) foreach (var p in e.Ps) if (p != null) p.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                            e.Hidden = true;
                            hidden++;
                        }
                        else
                        {
                            if (e.Rs != null) foreach (var r in e.Rs) if (r != null) r.enabled = true;
                            if (e.Bs != null) foreach (var b in e.Bs) if (b != null) b.enabled = true;
                            e.Hidden = false;
                        }
                    }
                    catch { }
                }

                if (_hiddenLogs++ < 4)
                    ReplayLog.Info("replay: 裁剪 " + _entries.Count + " 个对象，远处隐藏 " + hidden
                        + "（半径 " + ReplayPlugin.CullRadius + "m，相机 " + _cam.ToString("0") + "）");
            }
            catch (Exception e2) { ReplayLog.Warn("replay: 裁剪失败 " + e2.Message); }
        }

        static void Collect()
        {
            _entries.Clear();
            try
            {
                // 场景里的建筑可能暂时 inactive（区块休眠），FindObjectsOfType 会漏，改用 FindObjectsOfTypeAll + 场景过滤
                var bes = Resources.FindObjectsOfTypeAll<BuildingEntity>();
                foreach (var be in bes)
                {
                    if (be == null) continue;
                    var go = be.gameObject;
                    if (go == null || !go.scene.IsValid()) continue;
                    if (go.hideFlags != HideFlags.None) continue;
                    var ps = go.GetComponentsInChildren<ParticleSystem>(true);
                    if (ps != null && ps.Length > 3) ps = null;   // 粒子太多的不收集，避免每 2 秒遍历开销
                    _entries.Add(new Entry
                    {
                        Go = go,
                        Rs = go.GetComponentsInChildren<Renderer>(true),
                        Ps = ps,
                        Bs = new Behaviour[] { be },
                    });
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 裁剪收集失败 " + e.Message); }
        }
    }
}
