using System;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 录制端的生成事件（Fx[29]）。5.5.5 把换层/重开/世界清理的时序改得很重，
    /// 回放端只靠消息猜“这批区块属于哪一层”会错位，所以把生成阶段显式记下来：
    ///
    /// payload = [29][ev u8][layer i16][epoch u16][arg u8]
    ///   ev 1=开局(68) 2=种子(58) 3=重建开始(63) 4=生成结束(generatingWorld true→false)
    ///      5=世界清空(Clear) 6=层修饰(62) 7=FinishWorldGeneration 8=区块批次头
    /// chunk 记录的 pov 字段 = epoch 低 8 位；批次头带完整 epoch/layer。
    /// </summary>
    internal static class ReplayGenRecorder
    {
        public static ushort Epoch = 1;

        static bool _wasGenerating;
        static int _lastMsgLayer = int.MinValue;

        static int CurrentLayer()
        {
            try { var w = WorldGeneration.world; return w != null ? w.biomeDepth : -1; } catch { return -1; }
        }

        public static void Mark(byte ev, byte arg = 0)
        {
            try
            {
                int layer = CurrentLayer();
                var d = new byte[6];
                d[0] = 29;
                d[1] = ev;
                BitConverter.GetBytes((short)layer).CopyTo(d, 2);
                BitConverter.GetBytes(Epoch).CopyTo(d, 4);
                // arg 放进 layer 高位不用，长度保持 6；需要参数时用 ev 本身区分
                ReplayRecorder.GenEvent(d);
            }
            catch { }
        }

        /// <summary>服务器发出世界相关消息时（由 OnServerPacketCore 调用，先于消息本身记录）。</summary>
        public static void OnServerMsg(byte msgId)
        {
            if (msgId == (byte)NetmsgId.StartGameAnnouncement)
            {
                Epoch++;
                Mark(1);
            }
            else if (msgId == (byte)NetmsgId.CLIENT_Announce_RegenerateWorld)
            {
                Epoch++;
                Mark(3);
            }
            else if (msgId == (byte)NetmsgId.GenerateWorld_SeedAnnounce)
            {
                Mark(2);
            }
            else if (msgId == (byte)NetmsgId.CLIENT_Announce_LayerModifier)
            {
                Mark(6);
            }
        }

        /// <summary>每帧调用：检测 generatingWorld 的 true→false，记生成结束。</summary>
        public static void Tick()
        {
            try
            {
                var w = WorldGeneration.world;
                bool gen = w != null && w.generatingWorld;
                if (_wasGenerating && !gen) Mark(4);
                _wasGenerating = gen;
            }
            catch { }
        }

        public static void OnBeginDump(bool full)
        {
            Mark(8);
        }

        public static void OnWorldClear()
        {
            Mark(5);
        }
    }
}