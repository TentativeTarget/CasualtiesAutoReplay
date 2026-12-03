using System;
using System.Collections.Generic;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 回放端：把 Fx[27] 里录下的布娃娃肢体姿态直接写回肢体。
    ///
    /// 不依赖模组的 SyncGroup3（那个通道对假客户端永远不开，见 ReplayRagdollRecord 的注释）。
    /// 每帧重写一次：模组的 RemoteRagdoll 在 FixedUpdate 里会把肢体写成它自己的（空的）同步值，
    /// 而 Update 阶段（我们）在它之后，写完就直接进渲染。
    /// 身体站起来/死亡/超过 2 秒没有新姿态 → 停止接管。
    /// </summary>
    internal static class ReplayRagdollApply
    {
        sealed class Entry
        {
            public Body Body;
            public Vector2[] Pos;
            public float[] Rot;
            public float At;
        }

        static readonly Dictionary<int, Entry> _byBody = new Dictionary<int, Entry>();
        static readonly Dictionary<string, byte[]> _pending = new Dictionary<string, byte[]>();
        static bool _hooked;

        public static void Apply(byte[] data)
        {
            if (!ReplayPlugin.ApplyRagdoll) return;
            try
            {
                if (data.Length < 4) return;
                int nameLen = data[1];
                int off = 2;
                if (nameLen <= 0 || off + nameLen + 1 > data.Length) return;
                string name = System.Text.Encoding.UTF8.GetString(data, off, nameLen);
                off += nameLen;
                int count = data[off++];
                if (count <= 0 || count > 32) return;
                if (off + count * 12 > data.Length) return;

                var body = FindBody(name);
                if (body == null)
                {
                    _pending[name] = data;      // 身体还没同步出来：先存着，Tick 里重试
                    return;
                }

                int id = body.GetInstanceID();
                Entry e;
                if (!_byBody.TryGetValue(id, out e)) { e = new Entry { Body = body }; _byBody[id] = e; }
                if (e.Pos == null || e.Pos.Length < count)
                {
                    e.Pos = new Vector2[count];
                    e.Rot = new float[count];
                }
                for (int i = 0; i < count; i++)
                {
                    e.Pos[i] = new Vector2(BitConverter.ToSingle(data, off), BitConverter.ToSingle(data, off + 4));
                    e.Rot[i] = BitConverter.ToSingle(data, off + 8);
                    off += 12;
                }
                e.At = Time.unscaledTime;
                Write(body, e.Pos, e.Rot);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 布娃娃姿态失败 " + e.Message); }
        }

        /// <summary>这具身体当前是否有"新鲜"的布娃娃姿态（相机锚点要用它判断倒没倒）。</summary>
        public static bool HasFreshPose(Body b)
        {
            if (b == null) return false;
            try
            {
                Entry e;
                if (!_byBody.TryGetValue(b.GetInstanceID(), out e) || e == null) return false;
                return Time.unscaledTime - e.At < 0.6f;
            }
            catch { return false; }
        }

        public static void Tick()
        {
            if (ReplayPlugin.DisableCameraHooks) return;
            if (!_hooked)
            {
                _hooked = true;
                Camera.onPreCull += _ => ApplyAll();   // 所有 FixedUpdate/Update/LateUpdate 之后、渲染之前
            }

            if (!ReplayPump.IsActive)
            {
                if (_byBody.Count > 0 || _pending.Count > 0) { _byBody.Clear(); _pending.Clear(); }
                return;
            }

            // 身体晚于姿态记录才出现的情况：重试几次
            if (_pending.Count > 0)
            {
                List<string> done = null;
                foreach (var kv in _pending)
                {
                    if (FindBody(kv.Key) == null) continue;
                    var d = kv.Value;
                    (done ?? (done = new List<string>())).Add(kv.Key);
                    Apply(d);
                }
                if (done != null) foreach (var k in done) _pending.Remove(k);
            }

            if (_byBody.Count == 0) return;
            float now = Time.unscaledTime;
            List<int> drop = null;
            foreach (var kv in _byBody)
            {
                var e = kv.Value;
                if (e.Body == null || !e.Body.alive || e.Body.standing || now - e.At > 2f)
                {
                    (drop ?? (drop = new List<int>())).Add(kv.Key);
                }
            }
            if (drop != null) foreach (var k in drop)
            {
                Entry gone;
                if (_byBody.TryGetValue(k, out gone)) Release(gone.Body);
                _byBody.Remove(k);
            }
        }

        /// <summary>渲染前最后一步把肢体摆到录下来的位置/角度（模组在 FixedUpdate 里会写回它自己的空同步值）。</summary>
        static void ApplyAll()
        {
            if (!ReplayPump.IsActive || _byBody.Count == 0) return;
            foreach (var kv in _byBody)
            {
                var e = kv.Value;
                if (e.Body == null) continue;
                Write(e.Body, e.Pos, e.Rot);
            }
        }

        static void Write(Body body, Vector2[] pos, float[] rot)
        {
            var limbs = body.limbs;
            if (limbs == null) return;
            int n = Mathf.Min(limbs.Length, pos.Length);
            for (int i = 0; i < n; i++)
            {
                var limb = limbs[i];
                if (limb == null) continue;
                try
                {
                    if (limb.dismembered) continue;
                    var p = new Vector3(pos[i].x, pos[i].y, limb.transform.position.z);
                    limb.transform.position = p;
                    // 之前只写了 rb.rotation、没写 transform.rotation：精灵不旋转，看起来就是"肢体在平移乱跑"
                    limb.transform.rotation = Quaternion.Euler(0f, 0f, rot[i]);
                    if (limb.rb != null)
                    {
                        limb.rb.position = pos[i];
                        limb.rb.rotation = rot[i];
                    }
                }
                catch { }
            }
        }


        /// <summary>
        /// 接管结束时把肢体刚体的速度清零。以前直接放手：我们每帧写 rb.position，
        /// 速度场里残留着大步位移，交给游戏的站立插值/关节后会在几帧里把四肢甩出去再拉回来。
        /// </summary>
        static void Release(Body body)
        {
            try
            {
                if (body == null || body.limbs == null) return;
                foreach (var limb in body.limbs)
                {
                    if (limb == null || limb.rb == null) continue;
                    limb.rb.velocity = Vector2.zero;
                    limb.rb.angularVelocity = 0f;
                }
            }
            catch { }
        }

        static Body FindBody(string playerName)
        {
            try
            {
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var b = kv.Key; var p = kv.Value;
                    if (b == null || p == null) continue;
                    if (p.playerName == playerName) return b;
                }
            }
            catch { }
            return null;
        }
    }
}