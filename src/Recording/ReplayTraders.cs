using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 商人状态补录（录制端，触发式，自定义 Fx[28] 通道）：
    /// 原版只在玩家开店时才把库存/好感发给客户端，所以录制时没人开店 → 回放里是空的。
    /// 这里每 0.5s 比对每个商人的「好感/敌对/商品列表」，变了才写一条 Fx[28]。
    /// **身份用模组 SyncInfo 的实体 Id**（录像回放时同一个实体 Id 会重建），位置只作兜底。
    /// </summary>
    internal static class ReplayTraders
    {
        static float _next;
        static int _logs;
        static bool _resolved;
        static Type _traderType, _itemType, _syncInfoType;
        static FieldInfo _itemsField, _repField, _hostilField;
        static FieldInfo _itemId, _itemBought, _itemValue, _itemPref;
        static MethodInfo _tryGetSyncInfo;
        static PropertyInfo _syncIdProp;
        static readonly Dictionary<int, int> _sig = new Dictionary<int, int>();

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

                ReplayLog.Info("recorder: 商人 Fx[28] " + (_traderType != null && _itemsField != null && _itemType != null ? "ok" : "解析失败")
                    + " 身份=" + (_tryGetSyncInfo != null && _syncIdProp != null ? "syncId" : "位置"));
            }
            catch (Exception e) { ReplayLog.Warn("recorder: 商人 Fx[28] 解析失败 " + e.Message); }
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
                var si = args[1];
                if (si == null) return 0;
                return Convert.ToUInt16(_syncIdProp.GetValue(si));
            }
            catch { return 0; }
        }

        public static void Tick()
        {
            if (!ReplayRecorder.IsRecording) { _sig.Clear(); return; }
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            if (!_resolved) Resolve();
            if (_traderType == null || _itemsField == null) return;

            try
            {
                foreach (var ts in UnityEngine.Object.FindObjectsOfType(_traderType))
                {
                    if (ts == null) continue;
                    var comp = ts as Component;
                    if (comp == null) continue;

                    ushort sid = SyncIdOf(ts);
                    var pos = (Vector2)comp.transform.position;
                    float rep = _repField != null ? Convert.ToSingle(_repField.GetValue(ts)) : 0f;
                    float hos = _hostilField != null ? Convert.ToSingle(_hostilField.GetValue(ts)) : 0f;

                    var list = _itemsField.GetValue(ts) as IList;
                    int n = list != null ? list.Count : 0;

                    // 身份优先用 syncId（位置不再参与指纹，商人走动不会刷记录）
                    int sig = sid;
                    sig = sig * 31 ^ (Mathf.RoundToInt(rep * 10f) << 8) ^ (Mathf.RoundToInt(hos * 10f) << 16) ^ n;
                    for (int i = 0; i < n; i++)
                    {
                        var it = list[i];
                        if (it == null) continue;
                        var id = _itemId != null ? (_itemId.GetValue(it) as string) : null;
                        sig = sig * 31 + (id != null ? id.GetHashCode() : 0);
                        if (_itemBought != null && (bool)_itemBought.GetValue(it)) sig = sig * 31 + 7;
                        if (_itemValue != null) sig = sig * 31 + Convert.ToInt32(_itemValue.GetValue(it));
                    }

                    int key = comp.gameObject.GetInstanceID();
                    int prev;
                    if (_sig.TryGetValue(key, out prev) && prev == sig) continue;
                    _sig[key] = sig;

                    var bytes = new List<byte>(64 + n * 24);
                    bytes.Add(28);
                    bytes.Add(0); bytes.Add(0);

                    bytes.Add((byte)(sid & 0xFF)); bytes.Add((byte)(sid >> 8));
                    AddFloat(bytes, pos.x); AddFloat(bytes, pos.y);
                    AddFloat(bytes, rep); AddFloat(bytes, hos);
                    bytes.Add((byte)Mathf.Clamp(n, 0, 255));

                    for (int i = 0; i < n; i++)
                    {
                        var it = list[i];
                        if (it == null) { bytes.Add(0); continue; }
                        var id = (_itemId != null ? _itemId.GetValue(it) as string : null) ?? "";
                        var idb = System.Text.Encoding.UTF8.GetBytes(id);
                        bytes.Add((byte)Mathf.Min(idb.Length, 255));
                        for (int k = 0; k < idb.Length && k < 255; k++) bytes.Add(idb[k]);
                        bytes.Add((byte)(_itemBought != null && (bool)_itemBought.GetValue(it) ? 1 : 0));
                        AddInt(bytes, _itemValue != null ? Convert.ToInt32(_itemValue.GetValue(it)) : 0);
                        AddInt(bytes, _itemPref != null ? Convert.ToInt32(_itemPref.GetValue(it)) : 0);
                    }

                    var b = BitConverter.GetBytes((ushort)1);
                    bytes[1] = b[0]; bytes[2] = b[1];

                    ReplayRecorder.TraderState(bytes.ToArray());

                    if (_logs++ < 12)
                        ReplayLog.Info("recorder: 商人状态入录像（syncId=" + sid + " 商品=" + n
                            + " 好感=" + rep.ToString("0.0") + " 敌对=" + hos.ToString("0.0") + "）");
                }
            }
            catch (Exception e) { ReplayLog.Warn("recorder: 商人 Fx[28] 失败 " + e.Message); }
        }

        static void AddFloat(List<byte> b, float v) { b.AddRange(BitConverter.GetBytes(v)); }
        static void AddInt(List<byte> b, int v) { b.AddRange(BitConverter.GetBytes(v)); }
    }
}