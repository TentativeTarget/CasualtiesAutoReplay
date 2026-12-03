using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 直接读 DualSense 的 HID 输入报告，拿 L2/R2 的真实压力（0..255）。
    ///
    /// 为什么不用 Unity 的输入：Unity 旧输入在这台机器上拿不到扳机轴（90 个候选轴名全返回 0），
    /// XInput 也看不见它（DualSense 是 HID 直连，XInput 0~3 号槽全空）。
    ///
    /// 报告格式（USB，有线）：report id = 0x01
    ///   [0]=0x01 [1]=LX [2]=LY [3]=RX [4]=RY [5]=L2 [6]=R2 [7]=序号 [8..9]=按键 ...
    /// 蓝牙（0x31）前面多一个 0xA1 前缀，所以这里先按 USB 解，并在日志里打出原始字节供核对。
    /// </summary>
    internal static class ReplayPadHid
    {
        // ---- Win32 ----
        [StructLayout(LayoutKind.Sequential)]
        struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage; public ushort UsagePage;
            public ushort InputReportByteLength; public ushort OutputReportByteLength; public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes; public ushort NumberInputButtonCaps; public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices; public ushort NumberOutputButtonCaps; public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices; public ushort NumberFeatureButtonCaps; public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll")] static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES a);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr pp);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pp);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, ref HIDP_CAPS caps);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(IntPtr h, StringBuilder buf, int len);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr p, int flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr h, IntPtr info, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr h, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int required, IntPtr info);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] buf, int toRead, out int read, IntPtr ov);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        const uint GENERIC_READ = 0x80000000;
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
        const uint OPEN_EXISTING = 3;
        const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;

        static volatile int _l2, _r2;
        static volatile int _lx = 128, _ly = 128;

        // 触摸板：DS5 报告 0x01 里，触摸点 1 在 [33]，x/y 各 12 位；按下（touchpad click）在 [9] 的 bit5
        static volatile bool _touchActive;
        static volatile int _touchX, _touchY;
        static volatile bool _touchClick;
        static int _touchLogs;
        // 最后一次"看到手指"的 X 与时间：按下那一帧偶尔读不到坐标（报告未刷新），
        // 用这个兜住，免得左右判定瞬间掉成默认值（2026-12-03 左半不响的怀疑点）。
        static volatile int _touchLastX = -1;
        static int _touchLastSeen;

        // 触点 2（[37..40]）：DualSense 支持两根手指，之前只读触点 1，双指时永远只看先碰到的那根
        static volatile bool _touch2Active;
        static volatile int _touch2X, _touch2Y;
        static volatile int _touchId1 = -1, _touchId2 = -1;

        // 加速度计（DS5 报告 0x01 的 [20..25]，三个 int16 LE，单位 g≈8192）：用来做"倾斜/晃动"输入
        static volatile int _ax, _ay, _az;
        static int _accLogs;
        static int _lastAccX, _lastAccY, _lastAccZ, _lastAccAt;   // 触点 id（低 7 位），用来判断"是不是同一根手指"

        // 按键原始字节（8/9/10）+ 十字键 hat + 右摇杆，用于设置页的"按下就暗"反馈
        static volatile int _b8, _b9, _b10, _hat = 8, _rx = 128, _ry = 128;
        static int _btnLogs;
        static int _lastKeyState = -1;
        // 整包原始字节 dump（[Debug] PadDump）：按下按键/摸触摸板时哪几个字节在变，一看便知
        static readonly byte[] _lastDump = new byte[64];
        static int _lastDumpAt;
        static int _dumpLogs;
        static volatile bool _running;
        static Thread _thread;
        static string _status = "未启动";
        static bool _tried;
        static float _nextTry;
        static int _failLogs;
        static int _dbgLogs;
        static int _lastLoggedL2 = -1, _lastLoggedR2 = -1;

        public static string Status { get { return _status; } }

        /// <summary>HID 线程是否在跑（跑着就用 HID 的按键位，最准）。</summary>
        public static bool Running { get { return _running; } }

        /// <summary>读最近一次报告里的 L2/R2（0..1）。返回 false 表示还没有数据。</summary>
        public static bool TryRead(out float lt, out float rt)
        {
            Start();
            lt = _l2 / 255f;
            rt = _r2 / 255f;
            return _running;
        }

        /// <summary>左摇杆（-1..1，死区 0.2）。没有 HID 数据时返回 false。</summary>
        public static bool TryStick(out float x, out float y)
        {
            x = 0f; y = 0f;
            if (!_running) return false;
            float sx = (_lx - 128f) / 127f;
            float sy = (128f - _ly) / 127f;    // 屏幕/世界 Y 向上为正，手柄报告是向下为正
            const float dead = 0.2f;
            if (Mathf.Abs(sx) < dead) sx = 0f;
            if (Mathf.Abs(sy) < dead) sy = 0f;
            x = Mathf.Clamp(sx, -1f, 1f);
            y = Mathf.Clamp(sy, -1f, 1f);
            return true;
        }

        /// <summary>按键/十字键/右摇杆的原始状态（设置页反馈用；映射见 ReplayPadState）。</summary>
        public static bool TryRaw(out int b8, out int b9, out int b10, out int hat, out float rx, out float ry)
        {
            Start();
            b8 = _b8; b9 = _b9; b10 = _b10; hat = _hat;
            rx = (_rx - 128f) / 127f;
            ry = (128f - _ry) / 127f;
            return _running;
        }

        /// <summary>触摸板：active=有手指、x/y 归一化 0..1（左上为 0,0）、click=按下。</summary>
        /// <summary>最近一次看到手指的归一化 X（没有则为 -1），以及距今毫秒数。</summary>
        public static int TouchLastX { get { return _touchLastX; } }
        public static int TouchId1 { get { return _touchId1; } }
        public static int TouchId2 { get { return _touchId2; } }
        public static int TouchLastSeenMs { get { return _touchLastSeen == 0 ? 99999 : Environment.TickCount - _touchLastSeen; } }

        public static bool TryTouch(out bool active, out float x, out float y, out bool click)
        {
            Start();
            active = _touchActive;
            x = _touchX / 1919f;
            y = _touchY / 1079f;
            click = _touchClick;
            return _running;
        }

        /// <summary>加速度计（单位 g，1g≈1.0）。x 右、y 前/后、z 上（按 DS5 常见布局，实测再校）。</summary>
        public static bool TryAccel(out float x, out float y, out float z)
        {
            Start();
            x = _ax / 8192f;
            y = _ay / 8192f;
            z = _az / 8192f;
            return _running;
        }

        /// <summary>两个触点分别读：第二根手指也参与（NKL 2026-12-03：原来只读触点 1，双指会乱）。</summary>
        public static bool TryTouch2(out bool a1, out float x1, out float y1,
                                     out bool a2, out float x2, out float y2, out bool click)
        {
            Start();
            a1 = _touchActive;  x1 = _touchX / 1919f;  y1 = _touchY / 1079f;
            a2 = _touch2Active; x2 = _touch2X / 1919f; y2 = _touch2Y / 1079f;
            click = _touchClick;
            return _running;
        }

        public static void Start()
        {
            if (_running) return;
            if (_tried && Time.realtimeSinceStartup < _nextTry) return;
            _tried = true;
            _nextTry = Time.realtimeSinceStartup + 5f;   // 失败别每帧重试，5 秒一次
            if (_thread != null) return;
            try
            {
                IntPtr h = OpenDualSense();
                if (h == IntPtr.Zero)
                {
                    _status = "没找到 DualSense";
                    if (_failLogs++ < 3) ReplayLog.Warn("replay: HID 没找到 DualSense（见上面枚举到的设备清单）");
                    return;
                }
                _status = "已连接";
                _running = true;
                _thread = new Thread(() => Loop(h)) { IsBackground = true };
                _thread.Start();
            }
            catch (Exception e)
            {
                _status = "失败: " + e.Message;
                if (_failLogs++ < 3) ReplayLog.Warn("replay: HID 启动失败 " + e.Message);
            }
        }

        static IntPtr OpenDualSense()
        {
            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == (IntPtr)(-1)) { ReplayLog.Warn("replay: HID SetupDiGetClassDevs 失败 " + Marshal.GetLastWin32Error()); return IntPtr.Zero; }
            var seen = new StringBuilder();
            try
            {
                var did = new SP_DEVICE_INTERFACE_DATA();
                did.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref did); i++)
                {
                    int need = 0;
                    SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out need, IntPtr.Zero);
                    if (need <= 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal(need);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);   // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, need, out need, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                        if (string.IsNullOrEmpty(path)) continue;
                        IntPtr h = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                        if (h == (IntPtr)(-1) || h == IntPtr.Zero)
                        {
                            if (seen.Length < 1400)
                                seen.Append('\n').Append("  打开失败 err=").Append(Marshal.GetLastWin32Error())
                                    .Append(" path=").Append(path.Length > 90 ? path.Substring(0, 90) : path);
                            continue;
                        }
                        var attr = new HIDD_ATTRIBUTES();
                        attr.Size = Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
                        if (!HidD_GetAttributes(h, ref attr)) { CloseHandle(h); continue; }
                        var sb = new StringBuilder(256);
                        HidD_GetProductString(h, sb, 256);
                        if (seen.Length < 1400)
                            seen.Append('\n').Append("  vid=").Append(attr.VendorID.ToString("X4"))
                                .Append(" pid=").Append(attr.ProductID.ToString("X4"))
                                .Append(" name=").Append(sb)
                                .Append(" path=").Append(path.Length > 60 ? path.Substring(0, 60) : path);
                        bool sony = attr.VendorID == 0x054C
                            && (attr.ProductID == 0x0CE6 || attr.ProductID == 0x0DF2 || attr.ProductID == 0x05C4 || attr.ProductID == 0x09CC);
                        string nm = sb.ToString();
                        bool byName = nm.IndexOf("DualSense", StringComparison.OrdinalIgnoreCase) >= 0
                                   || nm.IndexOf("Wireless Controller", StringComparison.OrdinalIgnoreCase) >= 0
                                   || nm.IndexOf("DualShock", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!sony && !byName) { CloseHandle(h); continue; }
                        ReplayLog.Info("replay: HID 打开 " + sb + " vid=" + attr.VendorID.ToString("X4") + " pid=" + attr.ProductID.ToString("X4"));
                        return h;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
                ReplayLog.Info("replay: HID 枚举到的设备（匹配 Sony/DualSense）：" + (seen.Length > 0 ? seen.ToString() : " 无"));
            }
            return IntPtr.Zero;
        }

        static void Loop(IntPtr h)
        {
            int len = 64;
            try
            {
                IntPtr pp;
                if (HidD_GetPreparsedData(h, out pp))
                {
                    var caps = new HIDP_CAPS();
                    if (HidP_GetCaps(pp, ref caps) == 0x110000 && caps.InputReportByteLength > 0)
                        len = caps.InputReportByteLength;
                    HidD_FreePreparsedData(pp);
                }
            }
            catch { }

            var buf = new byte[Mathf.Max(64, len)];
            ReplayLog.Info("replay: HID 开始读取，报告长度 " + len);
            while (_running)
            {
                int got;
                if (!ReadFile(h, buf, len, out got, IntPtr.Zero)) break;
                if (got < 7) continue;

                // USB 报告 0x01：L2=byte5, R2=byte6；蓝牙 0x31 会多一个前缀，靠日志核对
                int l2 = buf[5], r2 = buf[6];
                if (buf[0] != 0x01)
                {
                    // 不是 0x01 就按 0x31（蓝牙）猜：前缀 1 字节后再偏移
                    if (got > 9) { l2 = buf[6]; r2 = buf[7]; }
                }
                _l2 = l2; _r2 = r2;
                _lx = buf[1]; _ly = buf[2];

                // ---- 按键/触摸状态 dump（只在真变化时打）----
                if (ReplayPlugin.PadDump && got >= 41 && _dumpLogs < 80)
                {
                    // 只盯这 11 个字节：8/9/10 是按键，33..40 是触摸点。
                    // 别把序号([7])或陀螺仪算进来，否则每帧都"变了"，预算几秒就烧完（踩过两次）。
                    bool diff = buf[8] != _lastDump[8] || buf[9] != _lastDump[9] || buf[10] != _lastDump[10];
                    for (int i = 33; i <= 40 && !diff; i++) if (buf[i] != _lastDump[i]) diff = true;
                    if (diff && Environment.TickCount - _lastDumpAt > 120)
                    {
                        _lastDumpAt = Environment.TickCount; _dumpLogs++;
                        for (int i = 0; i < 64; i++) _lastDump[i] = buf[i];
                        var tb = new StringBuilder();
                        for (int i = 33; i <= 40; i++) tb.Append(buf[i].ToString("X2")).Append(' ');
                        ReplayLog.Info("replay: HID 状态 #" + _dumpLogs
                            + " | b8=" + buf[8].ToString("X2") + " b9=" + buf[9].ToString("X2") + " b10=" + buf[10].ToString("X2")
                            + " | 触摸 33..40: " + tb);
                    }
                }

                // ---- 按键 / 十字键 / 右摇杆 ----
                if (buf[0] == 0x01 && got >= 11)
                {
                    _b8 = buf[8]; _b9 = buf[9]; _b10 = buf[10];
                    _hat = buf[8] & 0x0F;              // 十字键：0=N 1=NE 2=E 3=SE 4=S 5=SW 6=W 7=NW 8=松开
                    _rx = buf[3]; _ry = buf[4];

                    int st = (_b8 << 16) | (_b9 << 8) | _b10;
                    if (st != _lastKeyState && _btnLogs < 40)
                    {
                        _lastKeyState = st; _btnLogs++;
                        ReplayLog.Info("replay: pad 按键 b8=" + _b8.ToString("X2") + " b9=" + _b9.ToString("X2")
                            + " b10=" + _b10.ToString("X2") + " hat=" + _hat + " RX=" + _rx + " RY=" + _ry);
                    }
                }

                // ---- 触摸板 ----
                if (buf[0] == 0x01 && got >= 41)
                {
                    byte c1 = buf[33];
                    bool act = (c1 & 0x80) == 0;                       // bit7=1 表示没有触摸
                    int tx = buf[34] | ((buf[35] & 0x0F) << 8);
                    int ty = ((buf[35] >> 4) & 0x0F) | (buf[36] << 4);
                    _touchActive = act;
                    _touchId1 = act ? (c1 & 0x7F) : -1;
                    if (act) { _touchX = tx; _touchY = ty; _touchLastX = tx; _touchLastSeen = Environment.TickCount; }

                    // 触点 2：布局与触点 1 完全一致，偏移 +4
                    byte c2 = buf[37];
                    bool act2 = (c2 & 0x80) == 0;
                    int tx2 = buf[38] | ((buf[39] & 0x0F) << 8);
                    int ty2 = ((buf[39] >> 4) & 0x0F) | (buf[40] << 4);
                    // 加速度计：[20..25] 三个 int16 LE（DS5 USB 0x01 布局）
                    if (got >= 26)
                    {
                        _ax = (short)(buf[20] | (buf[21] << 8));
                        _ay = (short)(buf[22] | (buf[23] << 8));
                        _az = (short)(buf[24] | (buf[25] << 8));
                        // 触发条件改成"某个轴比上次记录跳了 300 计数以上"（≈0.037g）：
                        // 之前用高 9 位做 key，静止时的噪声就能把 30 条预算吃光，晃动反而没日志（2026-12-03 踩过）。
                        bool jump = Mathf.Abs(_ax - _lastAccX) > 300 || Mathf.Abs(_ay - _lastAccY) > 300 || Mathf.Abs(_az - _lastAccZ) > 300;
                        int nowAcc = Environment.TickCount;
                        if (jump && nowAcc - _lastAccAt > 100 && _accLogs < 200)
                        {
                            _lastAccX = _ax; _lastAccY = _ay; _lastAccZ = _az; _lastAccAt = nowAcc; _accLogs++;
                            ReplayLog.Info("replay: 加速度计 ax=" + _ax + " ay=" + _ay + " az=" + _az
                                + "（g: " + (_ax / 8192f).ToString("0.00") + " " + (_ay / 8192f).ToString("0.00") + " " + (_az / 8192f).ToString("0.00") + "）");
                        }
                    }

                    _touch2Active = act2;
                    _touchId2 = act2 ? (c2 & 0x7F) : -1;
                    if (act2) { _touch2X = tx2; _touch2Y = ty2; }
                    _touchClick = (buf[10] & 0x02) != 0;               // 实测：b10 bit1 = 触摸板按下（b9 bit5 是 Options）

                    // 前几次触摸打原始字节，方便核对偏移（蓝牙/不同固件可能不一样）
                    if (_touchLogs < 6 && (act || _touchClick))
                    {
                        _touchLogs++;
                        var tb = new StringBuilder();
                        for (int i = 32; i < Mathf.Min(42, got); i++) tb.Append(buf[i].ToString("X2")).Append(' ');
                        ReplayLog.Info("replay: 触摸板 act=" + act + " x=" + tx + " y=" + ty
                            + " click=" + _touchClick + " | 32..41: " + tb);
                    }
                }

                // 首次标定：扳机一动就把前 12 个字节打出来，用来核对偏移
                if (_dbgLogs < 20 && (Mathf.Abs(l2 - _lastLoggedL2) > 25 || Mathf.Abs(r2 - _lastLoggedR2) > 25))
                {
                    _lastLoggedL2 = l2; _lastLoggedR2 = r2; _dbgLogs++;
                    var sb = new StringBuilder();
                    for (int i = 0; i < Mathf.Min(12, got); i++) sb.Append(buf[i].ToString("X2")).Append(' ');
                    ReplayLog.Info("replay: HID 报告 id=" + buf[0].ToString("X2") + " len=" + got + " L2=" + l2 + " R2=" + r2 + " | " + sb);
                }
            }
            _running = false;
            try { CloseHandle(h); } catch { }
            ReplayLog.Warn("replay: HID 读取线程结束");
        }
    }
}