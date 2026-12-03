using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 直连（LiteNetLib）环境下把断连超时从 10 秒放宽。
    ///
    /// mod 构造函数里写死了：
    ///     NetManager = new NetManager(...) { PingInterval = 500, DisconnectTimeout = 10000, ... }
    /// 客户端加入时通常要加载存档/建世界，主线程一卡就是十几秒，这期间发不出心跳 →
    /// 服务端 10 秒后判定超时踢人 → 客户端自动重连 → 再卡 → 再踢，正好是"10 秒必掉"的现象。
    /// Steam 传输不走这套计时（所以 Steam 联机完全正常）。
    ///
    /// 这里只在**服务端 + LiteNetLib** 时把 DisconnectTimeout 调到 30 秒，不影响原版其它逻辑。
    /// </summary>
    internal static class ReplayTransportTuning
    {
        static float _next;
        static bool _logged;
        static string _lastWhy;

        static void LogOnce(string why)
        {
            if (_lastWhy == why) return;
            _lastWhy = why;
            ReplayLog.Warn("transport: 跳过硬性超时调整 —— " + why);
        }

        public static void Tick()
        {
            float now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 5f;

            try
            {
                if (!Net.IsServer) return;

                var tType = AccessTools.TypeByName("Together.TransportLiteNetLib");
                if (tType == null) { LogOnce("找不到类型 Together.TransportLiteNetLib"); return; }

                var prop = typeof(Net).GetProperty("Transport",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var transport = prop?.GetValue(null);
                if (transport == null) { LogOnce("Net.Transport 为 null（不在联机里？）"); return; }
                if (!tType.IsInstanceOfType(transport)) { LogOnce("当前传输不是 LiteNetLib（" + transport.GetType().Name + "），不调超时"); return; }

                var nmField = tType.GetField("NetManager",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var nm = nmField?.GetValue(transport);
                if (nm == null) { LogOnce("TransportLiteNetLib.NetManager 取不到"); return; }

                var dt = nm.GetType().GetField("DisconnectTimeout",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (dt == null) { LogOnce("NetManager.DisconnectTimeout 字段不存在"); return; }

                int cur = Convert.ToInt32(dt.GetValue(nm));
                if (cur < 30000)
                {
                    dt.SetValue(nm, 30000);
                    if (!_logged)
                    {
                        _logged = true;
                        ReplayLog.Info("transport: LiteNetLib DisconnectTimeout " + cur + " -> 30000（客户端加载时不再 10 秒被踢）");
                    }
                }
            }
            catch { }
        }
    }
}