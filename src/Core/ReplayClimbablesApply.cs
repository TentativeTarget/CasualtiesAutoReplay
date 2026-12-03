using System;
using System.Collections.Generic;
using UnityEngine;
using LiteNetLib.Utils;

namespace Together.Replay
{
    /// <summary>
    /// 回放端：把录下来的攀爬实体重新"发"一遍 `CLIENT_ThereIsARope____`(132)，
    /// 复刻模组自己的创建流程（Instantiate + points + 帽子 + 颜色），不做第二套实现。
    /// 同时清掉回放里 WorldPlaceEntities 按当前 Random 摆错位置的那些绳子。
    /// </summary>
    internal static class ReplayClimbablesApply
    {
        static byte[] _last;
        static int _lastBiome = int.MinValue;
        static int _logs;

        public static void Reset() { _last = null; _lastBiome = int.MinValue; }

        public static void Reapply() { if (_last != null) Apply(_last); }

        public static void Apply(byte[] d)
        {
            if (d == null || d.Length < 5) return;
            _last = d;
            int count = BitConverter.ToUInt16(d, 1);
            int biome = BitConverter.ToInt16(d, 3);
            _lastBiome = biome;

            int off = 5;
            int applied = 0;
            var positions = new List<Vector2>(count);
            var ids = new List<string>(count);

            for (int i = 0; i < count && off + 10 <= d.Length; i++)
            {
                float x = BitConverter.ToSingle(d, off); off += 4;
                float y = BitConverter.ToSingle(d, off); off += 4;
                int idLen = d[off++];
                if (idLen <= 0 || off + idLen > d.Length) break;
                string id = System.Text.Encoding.UTF8.GetString(d, off, idLen); off += idLen;
                if (off + 2 > d.Length) break;
                int ptCount = BitConverter.ToUInt16(d, off); off += 2;
                if (off + ptCount * 8 + 16 > d.Length) break;

                var pts = new Vector2[ptCount];
                for (int k = 0; k < ptCount; k++)
                {
                    pts[k] = new Vector2(BitConverter.ToSingle(d, off), BitConverter.ToSingle(d, off + 4));
                    off += 8;
                }
                float down = BitConverter.ToSingle(d, off); off += 4;
                float sx = BitConverter.ToSingle(d, off); off += 4;
                float sy = BitConverter.ToSingle(d, off); off += 4;
                float spriteY = BitConverter.ToSingle(d, off); off += 4;

                var pos = new Vector2(x, y);
                positions.Add(pos);
                ids.Add(id);

                // 目标层不对就跳过（换层/seek 会重投）
                try
                {
                    var w = WorldGeneration.world;
                    if (w != null && w.worldExists && w.biomeDepth != biome) continue;
                }
                catch { }

                try
                {
                    // 诊断：资源名在客户端加载不到时，模组 Instantiate 会静默失败（藤蔓常见）
                    try
                    {
                        if (Resources.Load(id) == null && _logs < 20)
                        {
                            _logs++;
                            ReplayLog.Warn("climbables: 客户端找不到预制体 id=" + id + "（层 " + biome + "，位置 " + pos.ToString("0.0") + "）");
                        }
                    }
                    catch { }
                    if (Send(pos, id, pts, down, new Vector2(sx, sy), spriteY)) applied++;
                }
                catch (Exception e) { if (_logs++ < 5) ReplayLog.Warn("climbables: 发送失败 " + e.Message); }
            }

            if (_logs < 12)
            {
                // 诊断：场景里到底有没有这些攀爬物、离录制点多远（判断"没生成"还是"位置偏"）
                int scene = 0; float minD = 9999f;
                try
                {
                    foreach (var c in UnityEngine.Object.FindObjectsOfType<Climbable>())
                    {
                        if (c == null || c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                        scene++;
                        if (positions.Count > 0)
                        {
                            var p = (Vector2)c.transform.position;
                            for (int i = 0; i < positions.Count && i < 8; i++)
                            {
                                float dist = (positions[i] - p).magnitude;
                                if (dist < minD) minD = dist;
                            }
                        }
                    }
                }
                catch { }
                ReplayLog.Info("replay: 攀爬实体 " + applied + "/" + count + " 条已重放（层 " + biome + "）"
                    + " 场景内=" + scene + " 最近距离=" + (minD > 9000f ? "-" : minD.ToString("0.0") + "m")
                    + " 首条=" + (positions.Count > 0 ? positions[0].ToString("0.0") : "-"));
            }

            // 清掉摆错位置的：WorldPlaceEntities 按当前 Random 摆的绳子会和录制位置对不上
            if (positions.Count > 0) SweepMisplaced(positions, ids);
        }

        static bool Send(Vector2 pos, string id, Vector2[] pts, float down, Vector2 scale, float spriteY)
        {
            // 自己拼 CLIENT_ThereIsARope____ 的包（布局照 BuildingSynchronizer 的发送端）：
            // [132][x f32][y f32][idLen u16][id][ptCount i32][x f32][y f32]…[down f32][sx f32][sy f32][spriteY f32]
            var idb = System.Text.Encoding.UTF8.GetBytes(id ?? "");
            int len = 1 + 8 + 2 + idb.Length + 4 + pts.Length * 8 + 16;
            if (len > 60000) return false;
            var m = new byte[len];
            int o = 0;
            m[o++] = (byte)NetmsgId.CLIENT_ThereIsARope____;
            Buffer.BlockCopy(BitConverter.GetBytes(pos.x), 0, m, o, 4); o += 4;
            Buffer.BlockCopy(BitConverter.GetBytes(pos.y), 0, m, o, 4); o += 4;
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)idb.Length), 0, m, o, 2); o += 2;
            Buffer.BlockCopy(idb, 0, m, o, idb.Length); o += idb.Length;
            Buffer.BlockCopy(BitConverter.GetBytes(pts.Length), 0, m, o, 4); o += 4;
            for (int k = 0; k < pts.Length; k++)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(pts[k].x), 0, m, o, 4); o += 4;
                Buffer.BlockCopy(BitConverter.GetBytes(pts[k].y), 0, m, o, 4); o += 4;
            }
            Buffer.BlockCopy(BitConverter.GetBytes(down), 0, m, o, 4); o += 4;
            Buffer.BlockCopy(BitConverter.GetBytes(scale.x), 0, m, o, 4); o += 4;
            Buffer.BlockCopy(BitConverter.GetBytes(scale.y), 0, m, o, 4); o += 4;
            Buffer.BlockCopy(BitConverter.GetBytes(spriteY), 0, m, o, 4); o += 4;

            ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(m));
            return true;
        }

        /// <summary>把明显不在录制位置上的绳子删掉（超过 3m 都算错位）。</summary>
        static void SweepMisplaced(List<Vector2> good, List<string> ids)
        {
            int removed = 0;
            try
            {
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Climbable>())
                {
                    if (c == null || c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                    var p = (Vector2)c.transform.position;
                    bool near = false;
                    for (int i = 0; i < good.Count; i++)
                    {
                        if ((good[i] - p).sqrMagnitude < 9f) { near = true; break; }
                    }
                    if (near) continue;

                    // 只清"和录像里同类"的错位对象（比如游戏随机摆的绳子）；
                    // 藤蔓等其它攀爬物不在录像里，不能因为我们没记录就删掉。
                    bool sameKind = false;
                    string n = c.gameObject.name ?? "";
                    for (int i = 0; i < ids.Count; i++)
                    {
                        var id = ids[i];
                        if (string.IsNullOrEmpty(id)) continue;
                        if (n.IndexOf(id, System.StringComparison.OrdinalIgnoreCase) >= 0) { sameKind = true; break; }
                    }
                    if (!sameKind) continue;

                    UnityEngine.Object.Destroy(c.gameObject);
                    removed++;
                }
            }
            catch (Exception e) { ReplayLog.Warn("climbables: 清理错位绳子失败 " + e.Message); }
            if (removed > 0 && _logs < 12) ReplayLog.Info("replay: 清掉错位的攀爬物 " + removed + " 条（同类才清）");
        }
    }
}
