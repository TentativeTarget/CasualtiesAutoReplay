using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 回放端：按录像里的 syncId / 位置，把水晶的精灵染色写回 SpriteRenderer（对应 Fx[26]）。
    ///
    /// 颜色是状态：录制端每 2 秒只记变化的那几个；回放里跳转会重新生成世界，所以这里缓存下来，
    /// 每 2 秒（以及换层瞬间）重新往当前层的晶体上补一次。
    ///
    /// 布局：
    ///   7.7 新： [26][count u16][biome i16] + 每条 14 字节 [x][y][sid u16][r][g][b][a]
    ///   7.4-7.6： [26][count u16][biome i16] + 每条 12 字节 [x][y][r][g][b][a]
    ///   7.4 老：  [26][count u16]            + 每条 12 字节
    /// 按长度区分；有 sid 的优先按实体 Id 匹配，否则退回 3m 内最近。
    /// </summary>
    internal static class ReplayCrystalsApply
    {
        struct Entry
        {
            public int Biome;
            public Vector2 Pos;
            public ushort Sid;
            public Color Color;
        }

        static readonly Dictionary<long, Entry> _byPos = new Dictionary<long, Entry>();
        static readonly Dictionary<long, Entry> _bySid = new Dictionary<long, Entry>();
        static readonly List<SpriteRenderer> _crystals = new List<SpriteRenderer>(512);
        static readonly Dictionary<int, SpriteRenderer> _sidMap = new Dictionary<int, SpriteRenderer>();
        static float _next;
        static float _nextImmediate;
        static int _lastBiome = int.MinValue;
        static bool _loggedOk;
        static bool _loggedMiss;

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

        public static void Apply(byte[] data)
        {
            if (!_resolved) Resolve();
            try
            {
                if (data.Length < 3) return;
                int count = BitConverter.ToUInt16(data, 1);

                int stride;
                int off;
                int biome;
                bool hasSid;

                if (data.Length == 5 + count * 14)
                {
                    hasSid = true; stride = 14; off = 5; biome = BitConverter.ToInt16(data, 3);
                }
                else if (data.Length >= 5 + count * 12)
                {
                    hasSid = false; stride = 12; off = 5; biome = BitConverter.ToInt16(data, 3);
                }
                else
                {
                    hasSid = false; stride = 12; off = 3; biome = -1;
                }

                for (int i = 0; i < count && off + stride <= data.Length; i++)
                {
                    var pos = new Vector2(BitConverter.ToSingle(data, off), BitConverter.ToSingle(data, off + 4));
                    ushort sid = 0;
                    int cbase = off + 8;
                    if (hasSid) { sid = BitConverter.ToUInt16(data, off + 8); cbase = off + 10; }
                    var col = new Color(data[cbase] / 255f, data[cbase + 1] / 255f,
                                        data[cbase + 2] / 255f, data[cbase + 3] / 255f);
                    off += stride;

                    var e = new Entry { Biome = biome, Pos = pos, Sid = sid, Color = col };
                    if (sid != 0) _bySid[((long)(biome + 2) << 16) | sid] = e;
                    else _byPos[Key(biome, pos)] = e;
                }

                if (_byPos.Count + _bySid.Count > 8192) { _byPos.Clear(); _bySid.Clear(); }

                if (Time.unscaledTime >= _nextImmediate)
                {
                    _nextImmediate = Time.unscaledTime + 0.5f;
                    TryApply();
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 水晶颜色失败 " + e.Message); }
        }

        public static void Reset()
        {
            _byPos.Clear(); _bySid.Clear();
            _loggedOk = false; _loggedMiss = false;
            _lastBiome = int.MinValue;
            _next = 0f; _nextImmediate = 0f;
        }

        public static void Tick()
        {
            if (ReplayPlugin.SkipPeriodicTicks) return;
            if (!ReplayPump.IsActive)
            {
                if (_byPos.Count + _bySid.Count > 0) { _byPos.Clear(); _bySid.Clear(); _loggedOk = false; _loggedMiss = false; }
                _lastBiome = int.MinValue;
                return;
            }
            if (_byPos.Count + _bySid.Count == 0) return;

            int cur = CurrentBiome();
            if (cur != _lastBiome)
            {
                _lastBiome = cur;
                TryApply();
                return;
            }
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 2f;
            TryApply();
        }

        static int CurrentBiome()
        {
            try
            {
                var w = WorldGeneration.world;
                return w != null ? w.biomeDepth : int.MinValue;
            }
            catch { return int.MinValue; }
        }

        static void TryApply()
        {
            try
            {
                int cur = CurrentBiome();
                Collect();
                if (_crystals.Count == 0) { LogMiss(cur, 0); return; }

                var used = new HashSet<int>();
                int matched = 0, changed = 0;

                // ① 有 syncId 的：精确匹配
                foreach (var e in _bySid.Values)
                {
                    if (e.Biome >= 0 && cur >= 0 && e.Biome != cur) continue;
                    SpriteRenderer sr;
                    if (!_sidMap.TryGetValue(e.Sid, out sr) || sr == null)
                    {
                        sr = Nearest(e.Pos, 3f, used);
                    }
                    else used.Add(sr.GetInstanceID());
                    if (sr == null) continue;
                    matched++;
                    if (SetColor(sr, e.Color)) changed++;
                }

                // ② 老录像没有 sid：位置匹配
                foreach (var e in _byPos.Values)
                {
                    if (e.Biome >= 0 && cur >= 0 && e.Biome != cur) continue;
                    var sr = Nearest(e.Pos, 3f, used);
                    if (sr == null) continue;
                    matched++;
                    if (SetColor(sr, e.Color)) changed++;
                }

                if (matched > 0 && !_loggedOk)
                {
                    _loggedOk = true;
                    ReplayLog.Info("replay: 水晶颜色已应用 " + changed + " 条（缓存 " + (_byPos.Count + _bySid.Count)
                        + " 条，当前层 " + cur + "，场上水晶 " + _crystals.Count + " 个）");
                }
                else if (matched == 0) LogMiss(cur, _crystals.Count);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 水晶颜色应用失败 " + e.Message); }
        }

        static bool SetColor(SpriteRenderer sr, Color col)
        {
            var c = sr.color;
            if (Mathf.Abs(c.r - col.r) < 0.004f && Mathf.Abs(c.g - col.g) < 0.004f
                && Mathf.Abs(c.b - col.b) < 0.004f && Mathf.Abs(c.a - col.a) < 0.004f)
                return false;
            sr.color = col;
            return true;
        }

        static void LogMiss(int cur, int crystals)
        {
            if (_loggedMiss) return;
            _loggedMiss = true;
            ReplayLog.Info("replay: 水晶颜色暂未匹配（缓存 " + (_byPos.Count + _bySid.Count) + " 条，当前层 " + cur
                + "，场上水晶 " + crystals + " 个）—— 换层/回放中会继续补");
        }

        static void Collect()
        {
            _crystals.Clear();
            _sidMap.Clear();
            var all = Resources.FindObjectsOfTypeAll<CrystalBehaviour>();
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i];
                if (c == null || c.sprite == null) continue;
                if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                _crystals.Add(c.sprite);
                ushort sid = SyncIdOf(c);
                if (sid != 0) _sidMap[sid] = c.sprite;
            }
        }

        static SpriteRenderer Nearest(Vector2 pos, float maxD, HashSet<int> used)
        {
            SpriteRenderer best = null;
            float bestD = maxD * maxD;
            for (int i = 0; i < _crystals.Count; i++)
            {
                var sr = _crystals[i];
                if (sr == null) continue;
                int id = sr.GetInstanceID();
                if (used.Contains(id)) continue;
                float d = ((Vector2)sr.transform.position - pos).sqrMagnitude;
                if (d < bestD) { bestD = d; best = sr; }
            }
            if (best != null) used.Add(best.GetInstanceID());
            return best;
        }

        static long Key(int biome, Vector2 p)
        {
            long x = Mathf.RoundToInt(p.x * 4f) & 0xFFFFF;
            long y = Mathf.RoundToInt(p.y * 4f) & 0xFFFFF;
            return ((long)(biome + 2) << 40) ^ (x << 20) ^ y;
        }
    }
}