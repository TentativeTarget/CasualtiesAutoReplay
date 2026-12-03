using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>回放端：应用 Fx[28] 商人状态（好感/敌对 + 商品列表）。按模组 SyncInfo 实体 Id 匹配，位置兜底。</summary>
    internal static class ReplayTradersApply
    {
        static bool _resolved;
        static Type _traderType, _itemType, _syncInfoType;
        static FieldInfo _itemsField, _repField, _hostilField;
        static FieldInfo _itemId, _itemBought, _itemValue, _itemPref;
        static MethodInfo _tryGetSyncInfo;
        static PropertyInfo _syncIdProp;

        static readonly List<byte[]> _pending = new List<byte[]>();
        static float _nextRetry;

        static void Resolve()
        {
            _resolved = true;
            try
            {
                var fl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _traderType = Type.GetType("TraderScript, Assembly-CSharp");
                if (_traderType != null)
                {
                    _itemsField = _traderType.GetField("items", fl);
                    _repField = _traderType.GetField("reputation", fl);
                    _hostilField = _traderType.GetField("hostility", fl);
                }
                _itemType = Type.GetType("TraderItem, Assembly-CSharp");
                if (_itemType != null)
                {
                    _itemId = _itemType.GetField("id", fl);
                    _itemBought = _itemType.GetField("bought", fl);
                    _itemValue = _itemType.GetField("value", fl);
                    _itemPref = _itemType.GetField("preference", fl);
                }
                var regType = Type.GetType("Together.NetObjectRegistry, CasualtiesMP");
                if (regType != null)
                {
                    foreach (var m in regType.GetMethods(fl))
                        if (m.Name == "TryGetSyncInfo") { _tryGetSyncInfo = m; break; }
                }
                _syncInfoType = Type.GetType("Together.SyncInfo, CasualtiesMP");
                if (_syncInfoType != null) _syncIdProp = _syncInfoType.GetProperty("Id", fl);
            }
            catch { }
        }

        static ushort SyncIdOf(object traderScript)
        {
            try
            {
                if (_tryGetSyncInfo == null || _syncIdProp == null) return 0;
                var comp = traderScript as Component;
                if (comp == null) return 0;
                var args = new object[] { comp, null };
                if (!(bool)_tryGetSyncInfo.Invoke(null, args)) return 0;
                if (args[1] == null) return 0;
                return Convert.ToUInt16(_syncIdProp.GetValue(args[1]));
            }
            catch { return 0; }
        }

        public static void Apply(byte[] d)
        {
            if (!_resolved) Resolve();
            if (d == null || d.Length < 3 || _traderType == null) return;
            try
            {
                int off = 1;
                int count = BitConverter.ToUInt16(d, off); off += 2;
                for (int t = 0; t < count && off + 19 <= d.Length; t++)
                {
                    ushort sid = BitConverter.ToUInt16(d, off); off += 2;
                    var pos = new Vector2(BitConverter.ToSingle(d, off), BitConverter.ToSingle(d, off + 4)); off += 8;
                    float rep = BitConverter.ToSingle(d, off); off += 4;
                    float hos = BitConverter.ToSingle(d, off); off += 4;
                    int n = d[off++];

                    var items = new List<(string id, bool bought, int value, int pref)>(n);
                    for (int i = 0; i < n && off < d.Length; i++)
                    {
                        int idl = d[off++];
                        if (idl <= 0 || off + idl > d.Length) break;
                        string id = System.Text.Encoding.UTF8.GetString(d, off, idl); off += idl;
                        if (off + 9 > d.Length) break;
                        bool bought = d[off] != 0; off++;
                        int value = BitConverter.ToInt32(d, off); off += 4;
                        int pref = BitConverter.ToInt32(d, off); off += 4;
                        items.Add((id, bought, value, pref));
                    }

                    if (!ApplyOne(sid, pos, rep, hos, items)) _pending.Add(d);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 商人状态应用失败 " + e.Message); }
        }

        static bool ApplyOne(ushort sid, Vector2 pos, float rep, float hos,
                             List<(string id, bool bought, int value, int pref)> items)
        {
            object best = null;
            float bestD = 4f;
            try
            {
                foreach (var o in UnityEngine.Object.FindObjectsOfType(_traderType))
                {
                    if (o == null) continue;
                    var c = o as Component;
                    if (c == null) continue;

                    // ① syncId 精确匹配（最稳）
                    if (sid != 0 && SyncIdOf(o) == sid) { best = o; bestD = 0f; break; }

                    // ② 位置兜底
                    float dd = Vector2.Distance(c.transform.position, pos);
                    if (dd < bestD) { bestD = dd; best = o; }
                }
            }
            catch { }
            if (best == null) return false;

            try
            {
                if (_repField != null) _repField.SetValue(best, rep);
                if (_hostilField != null) _hostilField.SetValue(best, hos);

                if (_itemsField != null && _itemType != null)
                {
                    var list = _itemsField.GetValue(best) as IList;
                    if (list != null)
                    {
                        list.Clear();
                        foreach (var it in items)
                        {
                            var ti = Activator.CreateInstance(_itemType);
                            if (_itemId != null) _itemId.SetValue(ti, it.id);
                            if (_itemBought != null) _itemBought.SetValue(ti, it.bought);
                            if (_itemValue != null) _itemValue.SetValue(ti, it.value);
                            if (_itemPref != null && it.pref != 0)
                            {
                                var ft = _itemPref.FieldType;
                                if (ft.IsEnum) _itemPref.SetValue(ti, Enum.ToObject(ft, it.pref));
                            }
                            list.Add(ti);
                        }
                        ReplayLog.Info("replay: 商人状态已应用（id=" + sid + " 商品=" + items.Count
                            + " 好感=" + rep.ToString("0.0") + " 敌对=" + hos.ToString("0.0") + "）");
                    }
                }
                return true;
            }
            catch (Exception e) { ReplayLog.Warn("replay: 商人状态写入失败 " + e.Message); return false; }
        }

        public static void Tick()
        {
            if (_pending.Count > 0 && Time.unscaledTime >= _nextRetry)
            {
                _nextRetry = Time.unscaledTime + 1f;
                var copy = _pending.ToArray();
                _pending.Clear();
                foreach (var d in copy) Apply(d);
            }
        }

        public static void Reset() { _pending.Clear(); }
    }
}