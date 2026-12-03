using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Together.Replay
{
    /// <summary>点手柄图片本身：换算到图片局部坐标，找最近的按键中心并打开绑定选择。</summary>
    internal sealed class ReplayPadClick : MonoBehaviour, IPointerClickHandler
    {
        public static readonly float[] U = { 0.1979f,0.1979f,0.1431f,0.2535f,0.8118f,0.8659f,0.8118f,0.7577f,0.3485f,0.6496f,0.4116f,0.5865f,0.2674f,0.7307f,0.2075f,0.7847f,0.2210f,0.7770f };
        public static readonly float[] V = { 0.8003f,0.6352f,0.7178f,0.7178f,0.8036f,0.7120f,0.6203f,0.7120f,0.4943f,0.4943f,0.8152f,0.8152f,0.8839f,0.8839f,0.9613f,0.9613f,0.99f,0.99f };
        public static readonly int[] Idx = { 1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18 };

        public void OnPointerClick(PointerEventData e)
        {
            try
            {
                var rt = (RectTransform)transform;
                Vector2 local;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, e.position, e.pressEventCamera, out local)) return;
                float w = rt.rect.width, h = rt.rect.height;
                float nx = (local.x + w * 0.5f) / Mathf.Max(1f, w);
                float ny = 1f - (local.y + h * 0.5f) / Mathf.Max(1f, h);

                int best = -1; float bestD = 0.06f * 0.06f;
                for (int i = 0; i < U.Length; i++)
                {
                    float dx = nx - U[i], dy = ny - (1f - V[i]);
                    float d = dx * dx + dy * dy;
                    if (d < bestD) { bestD = d; best = i; }
                }
                if (best >= 0) ReplayPadBind.Selecting = Idx[best];
            }
            catch { }
        }
    }
}
