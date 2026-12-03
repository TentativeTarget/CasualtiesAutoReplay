using System;
using System.Reflection;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 回放期的屏幕后处理保底：在渲染前的最后一刻（LateUpdate，执行顺序 32000）
    /// 用 PlayerCamera 自己的平滑量重算 _Pain/_LowOxyAmt 等参数写回材质。
    ///
    /// 原因：HandleScreenShaders 一帧里可能被调用多次（不同 body），后一次会把前一次的值覆盖掉，
    /// 结果就是"数值算对了但屏幕没有效果"。这里保证最终生效的是当前 POV 身体的值。
    /// </summary>
    internal static class ReplayScreenPass
    {
        static FieldInfo _passF, _painSmoothF, _painbeatF, _oxyF, _coldF, _sadF, _dirtF;
        static bool _inited;

        static void Init(Type t)
        {
            if (_inited) return;
            _inited = true;
            const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _passF = t.GetField("mainScreenPass", bf);
            _painSmoothF = t.GetField("painSmooth", bf);
            _painbeatF = t.GetField("painbeatTime", bf);
            _oxyF = t.GetField("oxySmooth", bf);
            _coldF = t.GetField("coldSmooth", bf);
            _sadF = t.GetField("sadSmooth", bf);
            _dirtF = t.GetField("dirtSmooth", bf);
        }

        public static void Apply(PlayerCamera cam)
        {
            try
            {
                if (cam == null || !ReplayPump.IsActive) return;
                Init(cam.GetType());
                if (_passF == null) return;
                var mat = _passF.GetValue(cam) as Material;
                if (mat == null) return;

                float painSmooth = _painSmoothF != null ? (float)_painSmoothF.GetValue(cam) : 0f;
                float painbeat = _painbeatF != null ? (float)_painbeatF.GetValue(cam) : 0f;
                float num = Mathf.Max(0f, painSmooth + Mathf.Sin(painbeat) * (painSmooth * 0.15f));
                if (mat.HasProperty("_Pain")) mat.SetFloat("_Pain", num * 0.01f);

                if (_oxyF != null && mat.HasProperty("_LowOxyAmt"))
                    mat.SetFloat("_LowOxyAmt", (float)_oxyF.GetValue(cam));
                if (_coldF != null && mat.HasProperty("_FrostAmount"))
                    mat.SetFloat("_FrostAmount", (float)_coldF.GetValue(cam));
                if (_sadF != null && mat.HasProperty("_InsanityFX"))
                    mat.SetFloat("_InsanityFX", Mathf.Clamp01((float)_sadF.GetValue(cam) * -0.01f));
            }
            catch { }
        }
    }
}
