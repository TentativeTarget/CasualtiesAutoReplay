using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 「这个物理键现在按着吗」的统一入口：设置页的手柄面板用它做"按下就暗"的反馈。
    ///
    /// 来源分两路：
    ///  · Unity 旧输入（KeyCode.JoystickButtonN）——面板里 0=× 1=○ 2=□ 3=△ 4=L1 5=R1 8=Share 9=Options；
    ///  · HID 直读（ReplayPadHid）——扳机压力、左右摇杆、十字键 hat、触摸板。
    /// NKL 2026-12-03：第一次先按这套映射跑，日志里 `pad 按键 b8/b9/b10/hat` 用来核对。
    /// </summary>
    internal static class ReplayPadState
    {
        static bool J(int i) => Input.GetKey((KeyCode)((int)KeyCode.JoystickButton0 + i));

        /// <summary>面板编号（1..18，见 ReplayPadDiagram.Idx）现在是否按下。</summary>
        public static bool Pressed(int idx)
        {
            int b8, b9, b10, hat;
            float rx, ry;
            bool hid = ReplayPadHid.TryRaw(out b8, out b9, out b10, out hat, out rx, out ry);

            switch (idx)
            {
                // 十字键：hat 0=N 1=NE 2=E 3=SE 4=S 5=SW 6=W 7=NW 8=松开
                case 1: return hid && (hat == 7 || hat == 0 || hat == 1);
                case 2: return hid && (hat == 3 || hat == 4 || hat == 5);
                case 3: return hid && (hat == 5 || hat == 6 || hat == 7);
                case 4: return hid && (hat == 1 || hat == 2 || hat == 3);

                // 面板键位（2026-12-03 实机 dump 确认）：b8 高 4 位 = □0x10 ×0x20 ○0x40 △0x80
                case 5: return hid && (b8 & 0x80) != 0;   // △ Triangle
                case 6: return hid && (b8 & 0x40) != 0;   // ○ Circle
                case 7: return hid && (b8 & 0x20) != 0;   // × Cross
                case 8: return hid && (b8 & 0x10) != 0;   // □ Square

                // 摇杆只认"按下"（L3/R3），轴位移不绑任何动作（NKL 2026-12-03）
                case 9:  return hid && (b9 & 0x40) != 0;   // 左摇杆按下 L3
                case 10: return hid && (b9 & 0x80) != 0;   // 右摇杆按下 R3

                case 11:                                                       // 触摸板左
                case 12:                                                       // 触摸板右
                {
                    bool a1, a2, click;
                    float x1, y1, x2, y2;
                    if (!ReplayPadHid.TryTouch2(out a1, out x1, out y1, out a2, out x2, out y2, out click)) return false;
                    if (!click) return false;
                    bool wantLeft = idx == 11;
                    if (a1 && (x1 < 0.5f) == wantLeft) return true;
                    if (a2 && (x2 < 0.5f) == wantLeft) return true;
                    return false;
                }

                // b9：L1 0x01 · R1 0x02 · L2 0x04 · R2 0x08 · Create 0x10 · Options 0x20 · L3 0x40 · R3 0x80
                case 13: return hid && (b9 & 0x10) != 0;   // Create/Share
                case 14: return hid && (b9 & 0x20) != 0;   // Options
                case 15: return hid && (b9 & 0x01) != 0;   // L1
                case 16: return hid && (b9 & 0x02) != 0;   // R1

                case 17:                                                       // LT (L2)
                case 18:                                                       // RT (R2)
                {
                    float lt, rt;
                    if (ReplayPadHid.TryRead(out lt, out rt)) return idx == 17 ? lt > 0.12f : rt > 0.12f;
                    return hid && (idx == 17 ? (b9 & 0x04) != 0 : (b9 & 0x08) != 0);
                }
            }
            return false;
        }

    }
}
