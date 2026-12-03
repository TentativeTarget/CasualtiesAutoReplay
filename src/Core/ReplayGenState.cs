using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace Together.Replay
{
    /// <summary>
    /// 回放端的生成状态机（对应录制端 Fx[29]）：
    ///   · 收到“开局/种子/重建开始” → 不投递实体/地形，先缓冲该批次的 chunk；
    ///   · 收到“生成结束” → 设 biomeDepth、重建背景、重跑世界物件，再把缓冲的块按批次铺进去；
    ///   · 只有 Ready 状态下到达的块（方块改动）才立即写。
    /// 这样 5.5.5 换层时“先清空再重建”的窗口里，块不会写进旧数组、也不会标错层。
    /// </summary>
    internal static class ReplayGenState
    {
        public static bool Enabled;
        public static bool Generating;
        /// <summary>换层重建期间为 true：回放层要暂停推进时钟，等这一层的区块整批铺完。</summary>
        public static bool TerrainHold;
        public static ushort Epoch = 1;
        public static int Layer = int.MinValue;

        static readonly List<byte[]> _pending = new List<byte[]>();
        static int _dropped;
        static bool _sawGenerating;
        static bool _watchGen;
        static bool _buffer;
        static float _bufferSince;
        static float _genWaitSince;

        public static void Reset()
        {
            Enabled = false;
            Generating = false;
            Epoch = 1;
            Layer = int.MinValue;
            _pending.Clear();
            _dropped = 0;
            _sawGenerating = false;
            _watchGen = false;
            _buffer = false;
            TerrainHold = false;
            _bufferSince = 0f;
            _genWaitSince = 0f;
        }

        public static void OnEvent(byte[] d)
        {
            if (d == null || d.Length < 6) return;
            Enabled = true;
            byte ev = d[1];
            int layer = BitConverter.ToInt16(d, 2);
            ushort epoch = BitConverter.ToUInt16(d, 4);

            switch (ev)
            {
                case 1:   // 开局
                    Epoch = epoch;
                    Layer = layer;
                    _watchGen = true;
                    _sawGenerating = false;
                    _genWaitSince = UnityEngine.Time.unscaledTime;
                    break;
                case 3:   // 重建开始（换层）：这里才缓冲区块
                    Epoch = epoch;
                    Layer = layer;
                    _watchGen = true;
                    _sawGenerating = false;
                    _buffer = true;
                    TerrainHold = true;
                    _bufferSince = UnityEngine.Time.unscaledTime;
                    _genWaitSince = UnityEngine.Time.unscaledTime;
                    if (_pending.Count > 0) _pending.Clear();
                    break;
                case 2:   // 种子（同一 epoch 内）
                    Epoch = epoch;
                    if (layer >= 0) Layer = layer;
                    _watchGen = true;
                    break;
                case 4:   // 生成结束
                    if (layer >= 0) Layer = layer;
                    Generating = false;
                    _buffer = false;
                    ApplyLayer();
                    break;
                case 6:   // 层修饰
                    if (layer >= 0) Layer = layer;
                    break;
                case 8:   // 区块批次头
                    Epoch = epoch;
                    if (layer >= 0) Layer = layer;
                    break;
            }
        }

        static void ApplyLayer()
        {
            try
            {
                var w = WorldGeneration.world;
                if (w != null && Layer >= 0 && w.biomeDepth != Layer)
                {
                    w.biomeDepth = Layer;
                    ReplayLog.Info("replay: 生成结束，biomeDepth 设为 " + Layer + "（epoch " + Epoch + "）");
                }
            }
            catch { }

            try { ReplayMode.RequestBackgroundRebuild(); } catch { }
            try { ReplayMode.RequestEntitiesReplace(); } catch { }
        }

        /// <summary>只有“换层重建”（ev=3）期间才缓冲区块；开局地形直接写，别缓冲成空世界。</summary>
        public static bool ShouldBufferChunk() => Enabled && _buffer;

        public static void BufferChunk(byte[] data, int len)
        {
            if (data == null || len <= 0) return;
            if (_pending.Count > 8192)
            {
                if (_dropped++ < 3) ReplayLog.Warn("replay: 生成缓冲超过 8192 块，丢弃旧缓冲");
                _pending.Clear();
                return;
            }
            var copy = new byte[len];
            Array.Copy(data, copy, len);
            _pending.Add(copy);
        }

        /// <summary>生成结束后按批次铺回去（每帧 32 块，配合地形冻结）。</summary>
        public static void Tick()
        {
            if (!Enabled) return;

            // 本地客户端自己的生成可能比录像里主机慢很多：只要看到“生成开始→生成结束”
            // 就当作本批次结束（不能一直等 ev=4，那会一直冻着时钟）。
            if (_watchGen || Generating)
            {
                bool gen = false;
                try { var w = WorldGeneration.world; gen = w != null && w.generatingWorld; } catch { }
                if (gen) { _sawGenerating = true; Generating = true; }

                // 缓冲态最长等 15 秒：客户端生成卡住时也要把地形铺出去，不能永远空白。
                if (_buffer && UnityEngine.Time.unscaledTime - _bufferSince > 15f)
                {
                    _buffer = false;
                    _watchGen = false;
                    Generating = false;
                    ReplayLog.Warn("replay: 生成等待超时 15s，强制铺缓冲批次 epoch=" + Epoch + " 共 " + _pending.Count + " 块");
                }

                float wait = UnityEngine.Time.unscaledTime - _genWaitSince;
                bool finished = _sawGenerating && !gen && wait > 1f;
                bool timedOut = !_sawGenerating && wait > 5f;
                if (finished || timedOut)
                {
                    _watchGen = false;
                    Generating = false;
                    ApplyLayer();
                    ReplayLog.Info("replay: 本地生成结束（" + (finished ? "检测到 generatingWorld=false" : "超时未开始")
                        + "），开始铺缓冲批次 epoch=" + Epoch + " 共 " + _pending.Count + " 块");
                }
                return;
            }

            if (_pending.Count == 0) return;
            int n = 0;
            while (_pending.Count > 0 && n < 32)
            {
                var d = _pending[0];
                _pending.RemoveAt(0);
                try { ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(d)); }
                catch { }
                n++;
            }
            if (_pending.Count == 0)
            {
                TerrainHold = false;
                ReplayLog.Info("replay: 生成批次已铺完（epoch " + Epoch + "，层 " + Layer + "）");
            }
        }

        public static int PendingCount => _pending.Count;
    }
}