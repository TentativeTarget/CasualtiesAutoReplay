using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 右摇杆 → 鼠标指针（NKL 2026-12-03）。
    /// 游戏自己的 UI 全用鼠标位置做悬停/点击，所以直接推系统光标就够用，
    /// Unity 的 Input.mousePosition 会跟着变，不用改游戏逻辑。
    ///
    /// 只在回放里、且窗口有焦点时生效；死区 0.18，带 1.35 次方曲线，移动量用小数累积避免丢帧。
    /// </summary>
    internal static class ReplayPadCursor
    {
        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extra);

        const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004;
        static bool _r3Was;

        static float _accX, _accY;

        static float Curve(float v)
        {
            float a = Mathf.Abs(v);
            if (a < 0.18f) return 0f;
            a = (a - 0.18f) / 0.82f;
            return Mathf.Sign(v) * Mathf.Pow(a, 1.35f);
        }

        public static void Tick()
        {
            if (!ReplayPlugin.PadCursor || !ReplayPlugin.PadEnabled) return;
            if (!ReplayPump.IsActive) return;

            int b8, b9, b10, hat;
            float rx, ry;
            if (!ReplayPadHid.TryRaw(out b8, out b9, out b10, out hat, out rx, out ry)) return;

            // 右摇杆按下（R3）= 鼠标左键：按下发 down、松开发 up，和真鼠标一样成对
            bool r3 = (b9 & 0x80) != 0;
            if (r3 != _r3Was)
            {
                _r3Was = r3;
                try { mouse_event(r3 ? LEFTDOWN : LEFTUP, 0, 0, 0, IntPtr.Zero); } catch { }
            }

            float dx = Curve(rx);
            float dy = -Curve(ry);            // 屏幕 Y 向下
            if (dx == 0f && dy == 0f) { _accX = 0f; _accY = 0f; return; }

            bool focused = true;
            try { focused = Application.isFocused; } catch { }
            if (!focused) return;

            float dt = Mathf.Min(0.05f, Time.unscaledDeltaTime);
            _accX += dx * ReplayPlugin.PadCursorSpeed * dt;
            _accY += dy * ReplayPlugin.PadCursorSpeed * dt;

            int sx = Mathf.RoundToInt(_accX), sy = Mathf.RoundToInt(_accY);
            if (sx == 0 && sy == 0) return;    // 攒够 1 像素再动
            _accX -= sx; _accY -= sy;

            try
            {
                POINT p;
                if (GetCursorPos(out p)) SetCursorPos(p.X + sx, p.Y + sy);
            }
            catch { }
        }

        static bool _touchWasDown;

        /// <summary>触摸板 → 绝对定位的鼠标指针：手指按上去光标就跟到对应位置，按下=左键（可拖拽）。
        /// NKL 2026-12-03：先按这个模式跑；想回到"分左右半当按钮"把 [Replay] TouchpadPointer 设 false。</summary>
        public static void TickTouchpad()
        {
            if (!ReplayPlugin.PadTouchpadPointer || !ReplayPlugin.PadEnabled) return;
            if (!ReplayPump.IsActive) return;

            bool a1, a2, click;
            float x1, y1, x2, y2;
            if (!ReplayPadHid.TryTouch2(out a1, out x1, out y1, out a2, out x2, out y2, out click)) return;

            // 指针跟"第一根按下的手指"：触点 1 有就用它，否则用触点 2
            bool act = a1 || a2;
            float tx = a1 ? x1 : x2;
            float ty = a1 ? y1 : y2;

            bool focused = true;
            try { focused = Application.isFocused; } catch { }
            if (!focused) return;

            // 手指在板上：绝对定位（触摸板 1920x1080 → 屏幕像素）
            if (act)
            {
                try
                {
                    int sx = Mathf.RoundToInt(Mathf.Clamp01(tx) * (Screen.width - 1));
                    int sy = Mathf.RoundToInt((1f - Mathf.Clamp01(ty)) * (Screen.height - 1));
                    SetCursorPos(sx, sy);
                }
                catch { }
            }

            // 按下 / 抬起 = 左键（按住移动就是拖拽）
            if (click != _touchWasDown)
            {
                _touchWasDown = click;
                try { mouse_event(click ? LEFTDOWN : LEFTUP, 0, 0, 0, IntPtr.Zero); } catch { }
            }
        }

        public static void Reset()
        {
            _accX = 0f; _accY = 0f;
            if (_touchWasDown) { try { mouse_event(LEFTUP, 0, 0, 0, IntPtr.Zero); } catch { } _touchWasDown = false; }
            if (_r3Was) { try { mouse_event(LEFTUP, 0, 0, 0, IntPtr.Zero); } catch { } _r3Was = false; }
        }
    }
}
