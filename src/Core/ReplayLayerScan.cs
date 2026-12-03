using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 全文件分层扫描：把每个层的背景墙装饰(Fx 24/19)和攀爬实体(Fx 30)各存一份，
    /// 同时记下每层的起始时间，当前层缺数据时把扫描器 seek 到那一层。
    /// 分帧预算 3000 条/帧，不再用"只扫前 120 秒"这种截断。
    /// </summary>
    internal static class ReplayLayerScan
    {
        static ReplayReader _reader;
        static bool _done;
        static int _seekedFor = -1;

        public static readonly Dictionary<int, byte[]> Wallholes = new Dictionary<int, byte[]>();
        public static readonly Dictionary<int, byte[]> Climbables = new Dictionary<int, byte[]>();
        static readonly Dictionary<int, long> _layerStart = new Dictionary<int, long>();

        public static void Start(string path)
        {
            Stop();
            _done = false;
            _seekedFor = -1;
            Wallholes.Clear();
            Climbables.Clear();
            _layerStart.Clear();
            try { _reader = new ReplayReader(path); }
            catch (Exception e) { ReplayLog.Warn("replay: 分层扫描器创建失败 " + e.Message); }
        }

        public static void Stop()
        {
            _done = true;
            try { _reader?.Dispose(); } catch { }
            _reader = null;
        }

        public static byte[] WallholesFor(int layer)
        {
            byte[] d;
            return Wallholes.TryGetValue(layer, out d) ? d : null;
        }

        public static byte[] ClimbablesFor(int layer)
        {
            byte[] d;
            return Climbables.TryGetValue(layer, out d) ? d : null;
        }

        public static void Tick()
        {
            if (_done || _reader == null) return;
            try
            {
                int cur = -1;
                try { var w = WorldGeneration.world; if (w != null) cur = w.biomeDepth; } catch { }
                if (cur >= 0 && (!Wallholes.ContainsKey(cur) || !Climbables.ContainsKey(cur)) && _seekedFor != cur)
                {
                    long st;
                    if (_layerStart.TryGetValue(cur, out st))
                    {
                        _seekedFor = cur;
                        try { _reader.SeekToTime((uint)(st > 2000 ? st - 2000 : 0)); } catch { }
                        ReplayLog.Info("replay: 分层扫描跳到层 " + cur + " 起点 " + (st / 1000) + "s");
                    }
                }

                int budget = 3000;
                while (budget-- > 0)
                {
                    ReplayRecord r;
                    if (!_reader.TryRead(out r)) { _done = true; Stop(); ReplayLog.Info("replay: 分层扫描完成"); return; }
                    if (r.Kind != ReplayKind.Fx || r.Data == null || r.Length <= 5) continue;
                    byte k = r.Data[0];
                    if (k == 29)
                    {
                        int layer = BitConverter.ToInt16(r.Data, 2);
                        long st0;
                        if (!_layerStart.TryGetValue(layer, out st0) || r.TimeMs < st0) _layerStart[layer] = r.TimeMs;
                    }
                    else if (k == 24 || k == 19)
                    {
                        int b = BitConverter.ToUInt16(r.Data, 3);
                        if (!Wallholes.ContainsKey(b))
                        {
                            Wallholes[b] = r.Data;
                            ReplayLog.Info("replay: 扫描到背景墙装饰（层 " + b + "，t=" + (r.TimeMs / 1000) + "s）");
                        }
                    }
                    else if (k == 30)
                    {
                        int b = BitConverter.ToInt16(r.Data, 3);
                        if (!Climbables.ContainsKey(b))
                        {
                            Climbables[b] = r.Data;
                            ReplayLog.Info("replay: 扫描到攀爬实体（层 " + b + "，t=" + (r.TimeMs / 1000) + "s）");
                        }
                    }
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 分层扫描出错 " + e.Message); _done = true; Stop(); }
        }
    }
}
