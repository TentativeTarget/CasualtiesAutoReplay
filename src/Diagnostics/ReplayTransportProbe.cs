using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 诊断：Net.Transport 是运行时才创建的（LiteNetLib / Steam），而且 LiteNetLib 用的是
    /// 显式接口实现（NetTransportBase.Update）。所以这里在运行时拿到实例类型再补打计时补丁。
    /// </summary>
    internal static class ReplayTransportProbe
    {
        static Harmony _h;
        static bool _done;
        static readonly List<MethodInfo> _patched = new List<MethodInfo>();

        public static void Tick()
        {
            if (_done || !ReplayPump.IsActive) return;
            try
            {
                var netType = AccessTools.TypeByName("Together.Net");
                if (netType == null) { _done = true; return; }
                var prop = netType.GetProperty("Transport", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var tr = prop != null ? prop.GetValue(null) : null;
                if (tr == null) return;   // 还没建，下一帧再试

                _done = true;
                var t = tr.GetType();
                _h = new Harmony("dsh.replay.transport-probe");
                var methods = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                int n = 0;
                foreach (var m in methods)
                {
                    if (m == null || m.GetParameters().Length != 0) continue;
                    if (!(m.Name == "Update" || m.Name.EndsWith(".Update") || m.Name == "UpdateOneSecond")) continue;
                    try
                    {
                        _h.Patch(m,
                            new HarmonyMethod(typeof(ReplayTransportProbe).GetMethod(nameof(Pre), BindingFlags.Static | BindingFlags.NonPublic)),
                            new HarmonyMethod(typeof(ReplayTransportProbe).GetMethod(nameof(Post), BindingFlags.Static | BindingFlags.NonPublic)));
                        _patched.Add(m); n++;
                    }
                    catch (Exception e2) { ReplayLog.Warn("probe: 传输层计时失败 " + m.Name + " " + e2.Message); }
                }
                ReplayLog.Info("probe: 传输层 " + t.Name + " 计时已挂 " + n + " 个方法");
            }
            catch (Exception e) { ReplayLog.Warn("probe: 传输层探针异常 " + e.Message); }
        }

        static void Pre(out double __state) { __state = Time.realtimeSinceStartup; }

        static void Post(MethodBase __originalMethod, double __state)
        {
            try
            {
                double ms = (Time.realtimeSinceStartup - __state) * 1000.0;
                if (ms > 15.0)
                    ReplayLog.Warn("net: " + (__originalMethod != null ? __originalMethod.Name : "?") + " " + ms.ToString("0.0") + "ms");
            }
            catch { }
        }
    }
}
