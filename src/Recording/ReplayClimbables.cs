using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 攀爬类实体（沙子藤 / 蘑菇绳 / 藤蔓 / 梯子 / 爬绳）补录。
    ///
    /// 为什么必须自己录：模组只用 `CLIENT_ThereIsARope____`(msgid 132) 把绳子发给**真正的
    /// ScavPlayer**（BuildingSynchronizer.cs:749-760 要 is_loaded_in），我们的录制假客户端是
    /// NetPlayer，永远收不到 → 录像里一条绳子数据都没有（CtrepStats msgid 直方图里没有 132）。
    /// 回放端重跑 `WorldPlaceEntities` 只能按当前 Random 摆，位置和录制时对不上（"生成错位"）。
    ///
    /// 所以按"状态通道"的老规矩：录制端扫一遍场景里的 Climbable，把位置/资源 id/折线点记下来，
    /// 回放端再照着发 CLIENT_ThereIsARope____ 给客户端（复刻模组自己的创建逻辑，包括挂帽子和颜色）。
    /// </summary>
    internal static class ReplayClimbables
    {
        static float _next;
        static int _lastBiome = int.MinValue;
        static float _stableSince;
        static readonly HashSet<int> _recorded = new HashSet<int>();

        public static void Reset()
        {
            _lastBiome = int.MinValue;
            _stableSince = 0f;
            _next = 0f;
            _recorded.Clear();
        }

        public static void Tick()
        {
            if (!ReplayRecorder.IsRecording)
            {
                if (_lastBiome != int.MinValue) Reset();   // 换了一次录制会话，重来
                return;
            }
            float now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 0.5f;

            try
            {
                var w = WorldGeneration.world;
                if (w == null || !w.worldExists || w.generatingWorld) { _stableSince = 0f; return; }

                int biome = w.biomeDepth;
                if (biome != _lastBiome)
                {
                    _lastBiome = biome;
                    _stableSince = now;
                    return;   // 换层后等世界生成跑完
                }
                if (_stableSince <= 0f) _stableSince = now;
                if (now - _stableSince < 2f) return;
                if (_recorded.Contains(biome)) return;

                var ropes = Collect();
                if (ropes.Count == 0)
                {
                    if (now - _stableSince > 15f) _recorded.Add(biome);   // 这层确实没有
                    return;
                }

                _recorded.Add(biome);
                int written = Write(ropes, biome);
                ReplayLog.Info("recorder: 攀爬实体 " + written + "/" + ropes.Count + " 条（层 " + biome + "）");
            }
            catch (Exception e) { ReplayLog.Warn("climbables: 采集失败 " + e.Message); }
        }

        public struct Rope
        {
            public Vector2 Pos;
            public string Id;
            public Vector2[] Points;
            public float Down;
            public Vector2 Scale;
            public float SpriteY;
        }

        static List<Rope> Collect()
        {
            var list = new List<Rope>(64);
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Climbable>())
            {
                if (c == null || c.gameObject == null) continue;
                if (!c.gameObject.scene.IsValid()) continue;
                var be = c.GetComponent<BuildingEntity>();
                if (be == null || string.IsNullOrEmpty(be.id)) continue;
                if (c.points == null || c.points.Count < 2) continue;

                var r = new Rope
                {
                    Pos = (Vector2)c.transform.position,
                    Id = be.id,
                    Points = c.points.ToArray(),
                    Down = c.downwardsVelocity,
                    Scale = GetScale(c.transform, be.id),
                    SpriteY = GetSpriteY(c, be.id),
                };
                if (r.Points.Length > 400) r.Points = new Vector2[0];   // 异常数据，丢掉
                list.Add(r);
            }
            return list;
        }

        // 复刻 TrackerClimbableEntity.spritescale / spritey（那两个是私有属性，这里按 id 还原）
        static Vector2 GetScale(Transform t, string id)
        {
            if (id == "Special/sandvinerope" || id == "Special/mushroomrope" || id == "Special/veinloop"
                || id == "spicevine" || id == "spicevineceiling")
                return t.localScale;
            if (id == "climbingropeextended" && t.childCount > 0)
                return t.GetChild(0).localScale;
            return Vector2.one;
        }

        static float GetSpriteY(Climbable c, string id)
        {
            if (id == "Special/sandvinerope" || id == "Special/mushroomrope" || id == "Special/veinloop")
            {
                var sr = c.GetComponent<SpriteRenderer>();
                if (sr != null) return sr.size.y;
            }
            return 100f;
        }

        const int MaxPayload = 58000;

        static int Write(List<Rope> ropes, int biome)
        {
            int written = 0;
            int i = 0;
            while (i < ropes.Count)
            {
                var body = new List<byte>(4096);
                int start = i;
                while (i < ropes.Count)
                {
                    int need = SizeOf(ropes[i]);
                    if (body.Count + need > MaxPayload && i > start) break;
                    Append(body, ropes[i]);
                    i++;
                }
                var payload = new byte[5 + body.Count];
                payload[0] = 30;   // 30 = 攀爬实体状态
                BitConverter.GetBytes((ushort)(i - start)).CopyTo(payload, 1);
                BitConverter.GetBytes((short)biome).CopyTo(payload, 3);
                body.CopyTo(payload, 5);
                ReplayRecorder.FxPayload(payload);
                written += i - start;
            }
            return written;
        }

        static int SizeOf(Rope r)
        {
            int idLen = System.Text.Encoding.UTF8.GetByteCount(r.Id ?? "");
            return 8 + 1 + idLen + 2 + r.Points.Length * 8 + 16;
        }

        static void Append(List<byte> body, Rope r)
        {
            Add(body, BitConverter.GetBytes(r.Pos.x));
            Add(body, BitConverter.GetBytes(r.Pos.y));
            var idb = System.Text.Encoding.UTF8.GetBytes(r.Id ?? "");
            if (idb.Length > 255) idb = new byte[0];
            body.Add((byte)idb.Length);
            Add(body, idb);
            Add(body, BitConverter.GetBytes((ushort)r.Points.Length));
            for (int k = 0; k < r.Points.Length; k++)
            {
                Add(body, BitConverter.GetBytes(r.Points[k].x));
                Add(body, BitConverter.GetBytes(r.Points[k].y));
            }
            Add(body, BitConverter.GetBytes(r.Down));
            Add(body, BitConverter.GetBytes(r.Scale.x));
            Add(body, BitConverter.GetBytes(r.Scale.y));
            Add(body, BitConverter.GetBytes(r.SpriteY));
        }

        static void Add(List<byte> list, byte[] bytes) { if (bytes != null) list.AddRange(bytes); }
    }
}
