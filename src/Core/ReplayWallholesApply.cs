using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace Together.Replay
{
    /// <summary>回放端：按录像里的位置重建背景墙装饰（wallholes）。</summary>
    internal static class ReplayWallholesApply
    {
        static GameObject _prefab;
        static int _lastSkipBiome = int.MinValue;

        // 已经建好的墙洞对象。EnsureParallaxBackgrounds 每 2 秒会调一次 ReapplyWallholes，
        // 以前这里每次都 Clear() + 重新 Instantiate 103 个对象 —— 正好是"隔一秒卡一下 + 闪一下"的来源。
        // 只要同一层、数量一致且对象都还在，就直接跳过。
        static readonly List<GameObject> _made = new List<GameObject>();
        static int _madeBiome = int.MinValue;
        static int _madeCount = -1;

        static int CurrentBiome()
        {
            try
            {
                var w = WorldGeneration.world;
                return w != null ? w.biomeDepth : int.MinValue;
            }
            catch { return int.MinValue; }
        }

        public static void Apply(byte[] data)
        {
            try
            {
                if (data == null || data.Length < 5) { Clear(); return; }   // 当前层没有记录：清掉上一层留下的
                int count = BitConverter.ToUInt16(data, 1);
                int biome = BitConverter.ToUInt16(data, 3);
                if (count <= 0 || data.Length < 5 + count * 24) return;

                // 背景墙装饰（原版 Special/wallholes）只在**生成它的那一层**有意义：
                // 游戏里只有 biome 0 会生成这 100 来个洞（WorldCreateBackground 的 biomeDepth==0 分支）。
                // 不判层的话，跳转到深层时 ReapplyWallholes 会把第 0 层的洞原样铺到第 7 层 ——
                // 实测日志：层已经 depth=7，还在打 "背景墙装饰 103/103 个（层 0）"。
                int cur = CurrentBiome();
                if (cur >= 0 && cur != biome)
                {
                    if (_lastSkipBiome != cur)
                    {
                        _lastSkipBiome = cur;
                        ReplayLog.Info("replay: 背景墙装饰属于层 " + biome + "，当前层 " + cur + " —— 跳过（并清掉遗留）");
                    }
                    Clear();
                    return;
                }

                _lastSkipBiome = int.MinValue;

                // 同一层、数量一致、对象都还在 → 不重建
                int alive = 0;
                for (int i = 0; i < _made.Count; i++) if (_made[i] != null) alive++;
                if (alive == count && _madeBiome == biome && _madeCount == count) return;

                ReplayLog.Info("replay: 应用背景墙装饰 count=" + count + " biome=" + biome + " len=" + data.Length);

                Clear();

                if (_prefab == null) _prefab = Resources.Load("Special/wallholes") as GameObject;
                if (_prefab == null) { ReplayLog.Warn("replay: 找不到 Special/wallholes"); return; }

                var parents = ChunkTransforms();
                int made = 0;

                int off = 5;
                for (int i = 0; i < count; i++)
                {
                    var pos = new Vector3(BitConverter.ToSingle(data, off), BitConverter.ToSingle(data, off + 4), 0f);
                    float rot = BitConverter.ToSingle(data, off + 8);
                    float pitch = BitConverter.ToSingle(data, off + 12);
                    var parentPos = new Vector2(BitConverter.ToSingle(data, off + 16), BitConverter.ToSingle(data, off + 20));
                    off += 24;

                    var parent = FindParent(parents, parentPos);

                    // 先按世界坐标生成，再挂父节点并保留世界坐标：
                    // 直接 Instantiate(prefab, pos, rot, parent) 在某些情况下会按局部坐标解释，
                    // 洞会整体偏移一个父块的位置（实测向下偏 halfHeight）。
                    var go = UnityEngine.Object.Instantiate(_prefab, pos, Quaternion.Euler(0f, 0f, rot));
                    if (go == null) continue;
                    if (parent != null) go.transform.SetParent(parent, true);   // worldPositionStays=true

                    var a = go.GetComponent<AudioSource>();
                    if (a != null) a.pitch = pitch;
                    _made.Add(go);
                    made++;
                }

                _madeBiome = biome;
                _madeCount = count;
                ReplayLog.Info("replay: 背景墙装饰 " + made + "/" + count + " 个（层 " + biome + "）");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 背景墙装饰失败 " + e.Message); }
        }

        public static void Clear()
        {
            for (int i = 0; i < _made.Count; i++)
            {
                var go = _made[i];
                if (go != null) UnityEngine.Object.Destroy(go);
            }
            _made.Clear();
            _madeBiome = int.MinValue;
            _madeCount = -1;

            try
            {
                foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
                {
                    if (t == null || t.gameObject == null) continue;
                    if (!t.gameObject.scene.IsValid()) continue;
                    if (t.name.IndexOf("wallholes", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (t.parent == null || t.parent.GetComponent<Tilemap>() == null) continue;
                    UnityEngine.Object.Destroy(t.gameObject);
                }
            }
            catch { }
        }

        static List<Transform> ChunkTransforms()
        {
            var list = new List<Transform>(512);
            try
            {
                var w = WorldGeneration.world;
                if (w == null) return list;
                var f = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var chunks = w.GetType().GetField("chunks", f)?.GetValue(w) as Tilemap[,];
                if (chunks == null) return list;
                foreach (var tm in chunks)
                {
                    if (tm != null) list.Add(tm.transform);
                }
            }
            catch { }
            return list;
        }

        static Transform FindParent(List<Transform> parents, Vector2 pos)
        {
            Transform best = null;
            float bestD = 512f * 512f;
            for (int i = 0; i < parents.Count; i++)
            {
                var t = parents[i];
                if (t == null) continue;
                float d = ((Vector2)t.position - pos).sqrMagnitude;
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }
    }
}
