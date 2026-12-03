using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 诊断：同一位置出现多个 BuildingEntity = 重复建造。
    /// 回放里一栋固定建筑反复出现，通常有三种来源叠在一起：
    ///   ① 客户端按录像种子本地生成的建筑；
    ///   ② 录像里同步下来的 SyncInfo 建筑；
    ///   ③ 我们补跑 WorldGenerateStructures / WorldPlaceEntities 又摆了一遍。
    /// 这盏探针每 5 秒按 0.5 格精度分组，报告重复的位置和 prefab id。
    /// </summary>
    internal static class ReplayDupeProbe
    {
        static float _next;
        static int _logs;
        static readonly Dictionary<long, int> _counts = new Dictionary<long, int>();

        public static void Tick()
        {
            if (!ReplayPump.IsActive) { _next = 0f; return; }
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 5f;
            if (_logs >= 12) return;

            try
            {
                _counts.Clear();
                var all = Resources.FindObjectsOfTypeAll<BuildingEntity>();
                var byPos = new Dictionary<long, List<string>>();
                for (int i = 0; i < all.Length; i++)
                {
                    var b = all[i];
                    if (b == null || b.gameObject == null || !b.gameObject.scene.IsValid()) continue;
                    var p = b.transform.position;
                    long key = ((long)Mathf.RoundToInt(p.x * 2f) << 32) ^ (uint)Mathf.RoundToInt(p.y * 2f);
                    if (!byPos.TryGetValue(key, out var list)) byPos[key] = list = new List<string>();
                    list.Add(string.IsNullOrEmpty(b.id) ? b.name : b.id);
                }

                int dup = 0;
                foreach (var kv in byPos)
                {
                    if (kv.Value.Count < 2) continue;
                    dup++;
                    if (_logs++ < 12)
                    {
                        long k = kv.Key;
                        float x = ((int)(k >> 32)) / 2f;
                        float y = (int)(k & 0xFFFFFFFF) / 2f;
                        ReplayLog.Warn("replay: 重复建筑 @(" + x.ToString("0.0") + "," + y.ToString("0.0") + ") x"
                            + kv.Value.Count + " → " + string.Join(",", kv.Value));
                    }
                }
                if (dup == 0 && _logs++ < 1) ReplayLog.Info("replay: 建筑重复探针：暂未发现同位置重复");
            }
            catch { }
        }
    }
}