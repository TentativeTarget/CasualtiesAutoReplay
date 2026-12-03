using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 水晶（CrystalBehaviour）的精灵染色补录。
    ///
    /// 颜色是**本地随机**的（SetColor 里 Random.Range(0.9f,1f) 乘到 rgb 上），不在网络流里；
    /// 所以照"状态类录状态"的规矩：每 2 秒扫一遍玩家 60m 内的水晶，只记变化的那几个。
    ///
    /// 7.7 起每条带上模组 SyncInfo 的实体 Id（回放时同一个 Id 会重建），位置只作兜底：
    /// payload = [26][count u16][biome i16] + 每条 14 字节
    ///   [x f32][y f32][sid u16][r u8][g u8][b u8][a u8]
    /// 老版本布局：5+count*12（带 biome）或 3+count*12（v7.4），回放端按长度区分。
    /// </summary>
    internal static class ReplayCrystals
    {
        struct Last
        {
            public Vector2 Pos;
            public Color Color;
        }

        static readonly Dictionary<int, Last> _last = new Dictionary<int, Last>();
        static readonly List<CrystalBehaviour> _buf = new List<CrystalBehaviour>(128);
        static float _next;

        static bool _resolved;
        static Type _syncInfoType;
        static MethodInfo _tryGetSyncInfo;
        static PropertyInfo _syncIdProp;

        static void Resolve()
        {
            _resolved = true;
            try
            {
                var fl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var regType = Type.GetType("Together.NetObjectRegistry, CasualtiesMP");
                if (regType != null)
                    foreach (var m in regType.GetMethods(fl))
                        if (m.Name == "TryGetSyncInfo") { _tryGetSyncInfo = m; break; }
                _syncInfoType = Type.GetType("Together.SyncInfo, CasualtiesMP");
                if (_syncInfoType != null) _syncIdProp = _syncInfoType.GetProperty("Id", fl);
            }
            catch { }
        }

        static ushort SyncIdOf(Component c)
        {
            try
            {
                if (_tryGetSyncInfo == null || _syncIdProp == null || c == null) return 0;
                var args = new object[] { c, null };
                if (!(bool)_tryGetSyncInfo.Invoke(null, args) || args[1] == null) return 0;
                return Convert.ToUInt16(_syncIdProp.GetValue(args[1]));
            }
            catch { return 0; }
        }

        public static void Tick()
        {
            if (!ReplayRecorder.IsRecording) { _last.Clear(); return; }
            if (!_resolved) Resolve();

            float now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 2f;

            try
            {
                Vector2 me = Vector2.zero;
                var lp = ScavPlayer.LocalPlayer;
                if (lp != null && lp.body != null) me = lp.body.transform.position;

                _buf.Clear();
                foreach (var c in Resources.FindObjectsOfTypeAll<CrystalBehaviour>())
                {
                    if (c == null || c.sprite == null) continue;
                    if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                    if (Vector2.Distance(c.transform.position, me) > 60f) continue;
                    _buf.Add(c);
                }

                var payload = new List<byte>(_buf.Count * 14 + 3);
                int n = 0;
                for (int i = 0; i < _buf.Count; i++)
                {
                    var c = _buf[i];
                    var pos = (Vector2)c.transform.position;
                    var col = c.sprite.color;

                    int id = c.GetInstanceID();
                    if (_last.TryGetValue(id, out var prev)
                        && Vector2.Distance(prev.Pos, pos) < 0.05f
                        && Mathf.Abs(prev.Color.r - col.r) < 0.004f
                        && Mathf.Abs(prev.Color.g - col.g) < 0.004f
                        && Mathf.Abs(prev.Color.b - col.b) < 0.004f
                        && Mathf.Abs(prev.Color.a - col.a) < 0.004f)
                        continue;

                    _last[id] = new Last { Pos = pos, Color = col };

                    ushort sid = SyncIdOf(c);

                    payload.AddRange(BitConverter.GetBytes(pos.x));
                    payload.AddRange(BitConverter.GetBytes(pos.y));
                    payload.Add((byte)(sid & 0xFF));
                    payload.Add((byte)(sid >> 8));
                    payload.Add((byte)Mathf.Clamp(Mathf.RoundToInt(col.r * 255f), 0, 255));
                    payload.Add((byte)Mathf.Clamp(Mathf.RoundToInt(col.g * 255f), 0, 255));
                    payload.Add((byte)Mathf.Clamp(Mathf.RoundToInt(col.b * 255f), 0, 255));
                    payload.Add((byte)Mathf.Clamp(Mathf.RoundToInt(col.a * 255f), 0, 255));
                    n++;

                    if (n >= 2000) { Flush(payload, n); payload.Clear(); n = 0; }
                }

                if (n > 0) Flush(payload, n);
                if (_last.Count > 8192) _last.Clear();
            }
            catch (Exception e) { ReplayLog.Warn("crystals: 采集失败 " + e.Message); }
        }

        static void Flush(List<byte> payload, int count)
        {
            var outb = new byte[5 + payload.Count];
            outb[0] = 26;
            BitConverter.GetBytes((ushort)count).CopyTo(outb, 1);
            BitConverter.GetBytes((short)CurrentBiome()).CopyTo(outb, 3);
            payload.CopyTo(outb, 5);
            ReplayRecorder.SpriteColors(outb);
        }

        static int CurrentBiome()
        {
            try
            {
                var w = WorldGeneration.world;
                return w != null ? w.biomeDepth : -1;
            }
            catch { return -1; }
        }
    }
}