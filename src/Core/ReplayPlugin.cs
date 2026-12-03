using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Together.Replay
{
    [BepInPlugin(Guid, "Casualties: Replay", Version)]
    public sealed class ReplayPlugin : BaseUnityPlugin
    {
        public const string Guid = "casualties.together.replay";
        public const string Version = "0.3.0";

        internal static ReplayPlugin Instance { get; private set; }

        internal static ConfigEntry<bool> AutoRecord;
        internal static ConfigEntry<bool> EnablePhantom;
        public static bool ShowOverlay = true;
        /// <summary>seek 时是否销毁客户端全部实体。未在真机验证过，默认关闭（走"软跳转"）。</summary>
        /// <summary>回放时把视角绑到录像里的玩家（实验性，默认关闭）。</summary>
        public static bool PovBinding = false;
        /// <summary>POV 时把客户端自建的假身体设为不可见 + 无碰撞。</summary>
        public static bool HideFakeBody = true;
        /// <summary>不同模组版本的录像是否允许强行回放（默认拒绝，见 Playback/AllowVersionMismatch）。</summary>
        public static bool AllowVersionMismatch = false;
        /// <summary>地形块积压时冻结回放时钟（见 Playback/FreezeUntilTerrain）。</summary>
        public static bool FreezeUntilTerrain = true;
        /// <summary>回放里是否跳过客户端整图重建（见 Playback/SkipRegenerateWorld）。</summary>
        public static bool SkipRegenerateWorld = false;
        /// <summary>POV 时把 LocalPlayer 指向录像玩家（HUD 才会显示真实血量/物品）。
        /// 只改 LocalPlayer，不动 IsLocal——后者才是"夺舍"的来源。</summary>
        public static bool PovHijackLocal = false;
        /// <summary>隐藏除 POV 目标外的所有身体。默认关：先看清身份再开，避免误伤目标。</summary>
        public static bool HideOtherBodies = true;
        /// <summary>POV 观看时屏蔽移动轴输入（只读观看，防止操控录像里的身体）。</summary>
        public static bool BlockMoveInput = false;
        public static string DisableScriptsInReplay = "none";
        /// <summary>调试：停掉本插件所有 2 秒周期任务（用来判断卡顿是不是我们自己的定时器）。</summary>
        public static bool SkipPeriodicTicks = false;
        public static bool CullFarObjects = false;
        public static float CullRadius = 60f;
        public static float CullInterval = 2f;
        public static bool DisableFluidInReplay = false;
        public static bool ApplyRagdoll = true;
        public static bool DisableModRemoteRagdoll = false;
        public static bool DisableCameraHooks = false;
        public static float DispatchSliceMs = 6f;
        public static bool ManualGCInReplay = false;
        public static bool ManualGCNoCollect = false;   // 实验：回放期 Manual 模式、完全不回收
        public static bool SkipReplayModeTick = false;  // 实验：跳过 ReplayMode.Tick（二分分配来源）
        public static bool SkipPumpTick = false;        // 实验：跳过 ReplayPump.Tick
        public static bool SkipNetDoUpdate = false;     // 实验：回放期跳过模组 Net.DoUpdate
        public static bool SkipLesClientUpdate = false; // 实验：回放期跳过 LES 客户端管理器 Update
        // 2026-12-01：预载没有证明能改善卡顿（真凶是素材扫描 + TypeByName），却要按文件大小占内存
        // （最大那份 143MB）。默认关，需要时再开。
        public static bool PreloadReplayIntoMemory = false;
        public static float SkipNetAfterSec = 0f;          // 实验：回放到第 N 秒后掐断 Net.DoUpdate
        public static bool BlankRenderers = false;        // 实验：回放时关掉所有 SpriteRenderer
        public static bool DisableVisualClean = false;    // 实验：彻底停用自由视角视效清理
        public static bool DisableChunkScriptInReplay = false;
        /// <summary>把热键注册进游戏自带的"设置 → 输入"页（走 SettingKeybind）。</summary>
        /// <summary>诊断探针与详细日志。普通使用保持关闭，避免刷日志和额外开销。</summary>
        public static bool Diagnostics = false;
        /// <summary>回放开始时注入 CLIENT_forcespectator，让客户端自动进观战模式。</summary>
        public static bool AutoSpectate = true;
        /// <summary>进入回放时自动打开作弊（sv_cheats + 客户端作弊命令）。</summary>
        public static bool AutoCheats = true;
        /// <summary>进入世界后自动开启无 HUD 观战。</summary>
        public static bool AutoSpectator = true;

        /// <summary>生理量显示平滑（延迟一小段 + 线性插值）。默认开。</summary>
        public static bool SmoothVitals = true;

        /// <summary>平滑延迟（秒）：等于允许的"滞后量"，越小越跟手。</summary>
        public static float SmoothVitalsLag = 0.08f;

        /// <summary>相机锚点相对躯干的位置 Y 偏移。</summary>
        public static float CameraYOffset = 0f;

        /// <summary>回放里允许鼠标滚轮/手柄肩键缩放视角。</summary>
        public static bool ZoomEnabled = true;
        public static float ZoomStep = 0.1f;    // 滚轮一格的比例
        internal static ConfigEntry<float> ZoomMinCfg, ZoomMaxCfg;
        public static float ZoomMin = 0.2f;
        public static float ZoomMax = 4f;

        /// <summary>回放里读手柄按键（A 暂停 / B 剪辑器 / X 光箱 / Y 录制面板 / 肩键缩放）。</summary>
        public static bool PadEnabled = true;

        /// <summary>回放期间把手柄按键从游戏手里挡掉（否则会同时控制角色）。</summary>
        public static bool BlockPadForGame = true;

        /// <summary>
        /// 回放时补跑世界生成的"摆放实体/建筑"阶段（老的单人录像可能缺这部分）。
        /// ⚠️ 默认关：其中 GenerateLifePods / GenerateCollapsedPods **会直接写 worldBlocks**，
        /// 位置又来自 Random，回放里会刻出录像是没有的结构，只剩一圈瓦片（实测 2026-12-01）。
        /// </summary>
        public static bool PlaceWorldEntities = true;

        /// <summary>回放时往屏幕材质里强写的参数，形如 `_NightVisAmount=1;_BrightMult=5`（排查黑暗遮罩用）。</summary>
        public static string ScreenOverride = "";

        /// <summary>实验：回放时关掉 GlobalDark / 昏迷暗角这类全屏暗色 UI（排查黑区用）。</summary>
        public static bool HideDarkUi = false;

        /// <summary>实验：回放时关掉所有 Canvas，判断黑区是不是 UI 图层。</summary>
        public static bool KillAllUi = false;

        /// <summary>诊断：把 HID 输入报告整包 hex dump（排查按键/触摸板字节偏移）。</summary>
        public static bool PadDump = false;

        /// <summary>右摇杆控制鼠标指针（回放里用）。</summary>
        public static bool PadCursor = true;

        /// <summary>指针速度（像素/秒，摇杆推到底）。</summary>
        public static float PadCursorSpeed = 1800f;

        /// <summary>触摸板当"绝对定位指针 + 左键"用（false = 回到分左右半的按钮模式）。</summary>
        public static bool PadTouchpadPointer = true;

        /// <summary>设置页手柄图里那只手的放大倍数（NKL 2026-12-03：500%）。</summary>
        public static float HandScale = 3.5f;

        /// <summary>手跟随手柄倾斜（加速度计）。</summary>
        public static bool HandTilt = true;

        /// <summary>加速度→距离的增益（1 ≈ 1g 对应 120 画布单位；0 = 原位）。</summary>
        public static float HandTiltAmount = 1f;

        /// <summary>扳机按压力度把整块手柄面板缩放（60% → 45%）。</summary>
        public static bool PadPanelZoomAnim = true;
        /// <summary>面板随扳机缩放的幅度（±，默认 3%）。</summary>
        public static float PadPanelScaleAmount = 0.03f;

        /// <summary>触摸位置调试红点（默认关）。</summary>
        public static bool PadTouchDot = false;

        /// <summary>手部移动的弹簧刚度/阻尼：稍微欠阻尼 → 有一点过冲和回弹。</summary>
        public static float HandSpring = 220f;
        public static float HandDamp = 22f;

        /// <summary>手水平方向取哪个加速度分量（x/y/z，可加负号；空=不动）。</summary>
        public static string HandAxisX = "-y";

        /// <summary>手竖直方向取哪个加速度分量（x/y/z，可加负号；空=不动）。</summary>
        public static string HandAxisY = "-z";

        /// <summary>手部指示器的锚点（归一化，0..1）：应当落在"指尖"那一点上，不是图片中心。</summary>
        public static float HandPivotX = 0.5f;
        public static float HandPivotY = 0.5f;
        internal static ConfigEntry<float> HandPivotXCfg, HandPivotYCfg;

        /// <summary>逐姿势的锚点覆盖表，例如 "handPointIdle2=0.065,0.998;handTweezersIdle=0.2,0.9"。</summary>
        public static string HandPivotTable = "handPointIdle2=0.087,0.971;handPointClick=0.065,0.963";
        static readonly System.Collections.Generic.Dictionary<string, Vector2> _pivotTable = new System.Collections.Generic.Dictionary<string, Vector2>();

        public static bool TryPosePivot(string spriteName, out Vector2 p)
        {
            p = Vector2.zero;
            return spriteName != null && _pivotTable.TryGetValue(spriteName, out p);
        }

        static void ParsePivotTable()
        {
            _pivotTable.Clear();
            try
            {
                foreach (var part in (HandPivotTable ?? "").Split(';'))
                {
                    var kv = part.Split('=');
                    if (kv.Length != 2) continue;
                    var xy = kv[1].Split(',');
                    float x, y;
                    if (xy.Length != 2 || !float.TryParse(xy[0], out x) || !float.TryParse(xy[1], out y)) continue;
                    _pivotTable[kv[0].Trim()] = new Vector2(Mathf.Clamp01(x), Mathf.Clamp01(y));
                }
            }
            catch { }
        }

        /// <summary>强制全局光(Light2D)强度：-1=不干预，其它值直接写（可超过游戏上限 0.7）。</summary>
        public static float AmbientIntensity = -1f;

        /// <summary>实验：拉远时对世界全部区块强制 UpdateChunk 一次（重建 tilemap 网格）。</summary>
        public static bool ForceUpdateAllChunks = false;

        /// <summary>缩放平滑速率（每秒逼近目标值的倍率，越大越快）。</summary>
        public static float ZoomSmoothRate = 8f;

        /// <summary>自由漫游时左摇杆的移动速度（世界单位/秒，摇杆推到底时）。</summary>
        public static float FreeWalkSpeed = 50f;

        /// <summary>自由漫游摇杆曲线：tan(m·a)/tan(a) 里的 a（弧度）。越大 = 前段越细腻、后段越猛。</summary>
        public static float FreeWalkCurve = 1.4f;

        internal static ConfigEntry<float> FreeWalkSpeedCfg, FreeWalkCurveCfg;

        /// <summary>扳机缩放：推到底时每秒的倍率（2.2 ≈ 一秒 2.2 倍）。</summary>
        public static float ZoomTriggerRate = 3.7f;

        /// <summary>扳机缩放曲线：tan(m·a)/tan(a) 里的 a，越大越"轻按细、到底猛"。</summary>
        public static float ZoomTriggerCurve = 1.4f;

        internal static ConfigEntry<float> ZoomTriggerRateCfg, ZoomTriggerCurveCfg;

        /// <summary>强制环境光档位（-1=按录像；0/1/2=强制全黑/暗/亮）。排查"地图太黑"用。</summary>
        public static int ForceAmbient = -1;

        /// <summary>旧录像没有记录 ambientlight 时的兜底档位：0=全黑 1=暗 2=亮。</summary>
        public static int AmbientFallback = 2;

        /// <summary>是否应用录像里的灯光状态（排查"灯变黑"时可临时关掉）。</summary>
        public static bool ApplyLights = true;

        /// <summary>实验性：把多余的本地空壳彻底拆掉（只保留相机跟随的那具）。默认关。</summary>
        public static bool KillDuplicateShells;
        /// <summary>
        /// 把幽灵 id 注入 ServerMain 的广播列表，让"只发给客户端"的消息（血量/音效/爆炸/陷阱…）
        /// 在单人开房时也能被生成并录下来。真实发送会被单播钩子拦截。
        /// </summary>
        /// <summary>槽位按钮位置（归一化：0=最左/最下，1=最右/最上）。</summary>
        /// <summary>慢放时是否对角色位置做曲线插帧（默认开）。</summary>
        public static bool SmoothSlowMotion = true;

        /// <summary>界面字体整体缩放（所有字号按同一倍率缩放，相对比例不变）。</summary>
        public static float UiFontScale = 1f;
        internal static ConfigEntry<float> UiFontScaleCfg;

        public static float SlotPosX = 0.97f;
        public static float SlotPosY = 0.94f;
        public static float SlotScale = 1f;
        internal static ConfigEntry<float> SlotPosXCfg, SlotPosYCfg, SlotScaleCfg;

        public static bool InjectFakeClient = true;
        public static ushort FakeClientId = 250;
        /// <summary>直接销毁回放客户端自建的空壳玩家身体对象（而不是只隐藏）。</summary>
        public static bool KillShellPlayer = false;

        /// <summary>回放中且 POV 绑定、开关打开时，屏蔽游戏读输入。</summary>
        // 自由漫游时要让假身吃键盘/轴输入（游戏自己的 noclip 靠 moveDir 移动），所以不屏蔽
        public static bool InputBlocked => ReplayPump.IsActive && BlockMoveInput && !ReplayMode.FreeWalk;

        /// <summary>我们自己的 UI（光箱/剪辑器）是否打开——此时屏蔽游戏输入。</summary>
        public static bool UiOpen => ReplayLightboxUi.Visible || ReplayEditorUi.Visible;
        internal static ConfigEntry<bool> PovBindingCfg;
        /// <summary>回放里没有音乐状态时是否补播一首（见 ReplayMusic.EnsurePlaying）。</summary>
        internal static bool MusicFallback;   // 默认 false：原版行为严格遵守
        /// <summary>诊断：不改世界生成相关的任何标志，让游戏按联机原流程生成。</summary>
        public static bool NoWorldGenForce = false;
        internal static ConfigEntry<bool> NullMode;
        internal static ConfigEntry<bool> MemorySink;
        internal static ConfigEntry<bool> SkipUpdateWhileRecording;
        internal static ConfigEntry<bool> AllocTest;
        internal static ConfigEntry<bool> NullStream;
        internal static ConfigEntry<bool> NoPatches;
        internal static ConfigEntry<string> OutputDir;
        internal static ConfigEntry<bool> DeepProfile;
        internal static ConfigEntry<string> PatchDisable;
        static byte[] _allocKeep1, _allocKeep2;


        Harmony _harmony;
        float _nextAutoRecordTry;
        bool _autoRecordDone;
        bool _autoSkipLogged;
        bool _wasServer;

        void Awake()
        {
            Instance = this;
            ReplayLog.Bind(Logger.LogInfo, Logger.LogWarning, Logger.LogError);

            EnablePhantom = Config.Bind("Recording", "EnablePhantomPlayer", true,
                "是否创建一个幽灵玩家来接收实体状态。关掉后只录地形/广播，用于性能对照。");
            OutputDir = Config.Bind("Recording", "OutputDir", "",
                "录像输出目录，留空则用 persistentDataPath/mp_replays。");
            PatchDisable = Config.Bind("Debug", "PatchDisable", "",
                "诊断用：逗号分隔的补丁名，跳过安装。名字见日志 installed= 列表。");
            DeepProfile = Config.Bind("Debug", "DeepProfile", false,
                "诊断用：给所有 MonoBehaviour 的 Update/LateUpdate 挂计时，输出耗时 Top8。");
            NoPatches = Config.Bind("Debug", "NoPatches", false,
                "诊断用：不装任何 Harmony 补丁。");
            NullStream = Config.Bind("Debug", "NullStream", false,
                "诊断用：不打开任何文件/流，写入直接丢弃。");
            AllocTest = Config.Bind("Debug", "AllocTest", false,
                "诊断用：启动时分配 2MB 常驻数组，用来验证大对象分配是否影响帧率。");
            SkipUpdateWhileRecording = Config.Bind("Debug", "SkipUpdateWhileRecording", false,
                "诊断用：录制期间插件的 Update 直接返回，完全不执行（HUD/快照/诊断都停）。");
            MemorySink = Config.Bind("Debug", "MemorySink", false,
                "诊断用：照常录制但不写磁盘（全部写内存）。");
            PovBindingCfg = Config.Bind("Replay", "PovBinding", false,
                "把回放视角绑到录像里的玩家（修 HUD 血量不跟随），实验性。");
            var nwgf = Config.Bind("Debug", "NoWorldGenForce", false,
                "诊断用：不干预世界生成标志，用于对比随机序列是否一致。");
            NullMode = Config.Bind("Debug", "NullMode", false,
                "诊断用：建文件但不写任何数据、不挂幽灵、不做快照。");
            AutoRecord = Config.Bind("Recording", "AutoRecordOnSession", true,
                "主机一建立会话就自动开始全知录制（含世界生成引导，Host / DedicatedServer 都行）。");
            SkipRegenerateWorld = Config.Bind("Playback", "SkipRegenerateWorld", false,
                "回放里跳过模组的 CLIENT_Announce_RegenerateWorld（换层时客户端整图重建，实测单帧卡 12 秒）。"
                + "打开后换层只靠录像里的地形块，层背景/生物群系可能不对，需要实测。").Value;
            FreezeUntilTerrain = Config.Bind("Playback", "FreezeUntilTerrain", true,
                "地形块还没写完时冻结回放时钟（液体/实体先不投递），避免地形没好液体先流走。").Value;
            AllowVersionMismatch = Config.Bind("Playback", "AllowVersionMismatch", false,
                "允许回放不同模组版本的录像。默认关闭：5.5.5 新增了 SyncVar（placeGhost/_bodyScale 等），"
                + "实体状态长度变了，旧录像读出来玩家/怪物会消失，画面是坏的。").Value;

            try { Diagnostics = Config.Bind("Debug", "Diagnostics", false, "开启诊断探针与详细日志（普通使用请保持关闭）。").Value; } catch { }
            try { ReplayKeys.Init(); } catch (Exception e) { Logger.LogWarning("keys: 初始化失败 " + e.Message); }
            LogDependencies();   // 打印游戏/模组/CCL 版本与 API 能力
            ReplayPaths.OverrideDir = string.IsNullOrWhiteSpace(OutputDir.Value) ? null : OutputDir.Value;
            if (ReplayPaths.OverrideDir != null) Logger.LogInfo("recorder: 输出目录覆盖为 " + ReplayPaths.OverrideDir);
            NoWorldGenForce = nwgf.Value;
            PovBinding = PovBindingCfg.Value;
            try { HideFakeBody = Config.Bind("Replay", "HideFakeBody", true, "POV 时隐藏客户端自建的假身体（不可见 + 无碰撞）。").Value; } catch { }
            try { KillShellPlayer = Config.Bind("Replay", "KillShellPlayer", true, "销毁回放客户端自建的空壳玩家（默认关：销毁会让相机失去目标而卡死）。").Value; } catch { }
            try
            {
                UiFontScaleCfg = Config.Bind("UI", "FontScale", 1f, "界面字体缩放倍率（0.5~2.5，所有字号等比缩放）");
                UiFontScale = Mathf.Clamp(UiFontScaleCfg.Value, 0.5f, 2.5f);
            }
            catch { }
            try { SlotPosXCfg = Config.Bind("UI", "SlotPosX", 0.97f, "录制按钮水平位置 0~1（0=最左）"); } catch { }
            try { SlotPosYCfg = Config.Bind("UI", "SlotPosY", 0.94f, "录制按钮垂直位置 0~1（0=最下）"); } catch { }
            try { SlotScaleCfg = Config.Bind("UI", "SlotScale", 1f, "录制按钮尺寸倍率"); } catch { }
            try { if (SlotPosXCfg != null) SlotPosX = Mathf.Clamp01(SlotPosXCfg.Value); } catch { }
            try { if (SlotPosYCfg != null) SlotPosY = Mathf.Clamp01(SlotPosYCfg.Value); } catch { }
            try { if (SlotScaleCfg != null) SlotScale = Mathf.Clamp(SlotScaleCfg.Value, 0.4f, 3f); } catch { }
            try { InjectFakeClient = Config.Bind("Recording", "InjectFakeClient", true, "注入假客户端 id，让只发给客户端的消息也能被录到。").Value; } catch { }
            try { FakeClientId = (ushort)Config.Bind("Recording", "FakeClientId", 250, "假客户端 id（不要与真实玩家 id 冲突）。").Value; } catch { }
            try { ReplayText.Mode = Config.Bind("UI", "Language", "auto", "插件界面语言：auto（跟游戏）/ zh / en。").Value; } catch { }
            try { AutoSpectator = Config.Bind("Replay", "AutoSpectator", true, "进入世界后自动开启无 HUD 观战。").Value; } catch { }
            try { SmoothVitals = Config.Bind("Replay", "SmoothVitals", true,
                "生理量显示平滑（延迟 + 插值），避免血压/心率之类一跳一跳。").Value; } catch { }
            try { SmoothVitalsLag = Config.Bind("Replay", "SmoothVitalsLag", 0.08f,
                "平滑延迟（秒）：越小越跟手，越大越平滑。").Value; } catch { }
            try { CameraYOffset = Config.Bind("Replay", "CameraYOffset", 0f,
                "相机锚点相对上躯干的 Y 偏移（负数压低，单位≈米）。").Value; } catch { }
            try { PlaceWorldEntities = Config.Bind("Replay", "PlaceWorldEntities", true,
                "缺建筑/道具/灯时，由我们补跑世界生成阶段。注意：GenerateLifePods/GenerateCollapsedPods 会写地形且位置随机，" +
                "会凭空刻出只有瓦片的舱室（实测 2026-12-01），除非录像确实缺这些内容，否则不要打开。").Value; } catch { }
            try { ZoomEnabled = Config.Bind("Replay", "ZoomEnabled", true, "回放里允许滚轮/手柄肩键缩放视角。").Value; } catch { }
            try { ZoomStep = Config.Bind("Replay", "ZoomStep", 0.1f, "滚轮一格缩放比例（0.05~0.3）。").Value; } catch { }
            try
            {
                ZoomMinCfg = Config.Bind("Replay", "ZoomMin", 0.2f, "最小缩放（0.1 ~ 1；<1 = 拉近）。");
                ZoomMin = Mathf.Clamp(ZoomMinCfg.Value, 0.1f, 1f);
            }
            catch { }
            try
            {
                ZoomMaxCfg = Config.Bind("Replay", "ZoomMax", 4f, "最大缩放（1 ~ 5；>1 = 拉远）。");
                ZoomMax = Mathf.Clamp(ZoomMaxCfg.Value, 1f, 5f);
            }
            catch { }

            try { BlockPadForGame = Config.Bind("Replay", "BlockPadForGame", true, "回放期间手柄按键只给插件用，不再驱动角色。").Value; } catch { }
            try { PadEnabled = Config.Bind("Replay", "PadEnabled", true, "回放里读手柄（PS 构型：○ 开关剪辑器 / × 暂停 / □ 光箱 / △ 录制面板 / L1 R1 缩放 / Share 归位 / Options 自由漫游）。").Value; } catch { }
            try { ApplyLights = Config.Bind("Replay", "ApplyLights", true, "是否应用录像里的灯光状态。排查灯光问题时设 false。").Value; } catch { }
            try { ForceUpdateAllChunks = Config.Bind("Debug", "ForceUpdateAllChunks", false, "实验：拉远时对全部区块强制 UpdateChunk 一次。").Value; } catch { }
            try { AmbientIntensity = Config.Bind("Debug", "AmbientIntensity", -1f, "强制全局光强度（-1=不干预；1.0~2.0 可把整张图点亮），回放排查/看全局用。").Value; } catch { }
            try { PadCursor = Config.Bind("Replay", "PadCursor", true, "右摇杆控制鼠标指针（回放里用，方便手柄操作 UI）。").Value; } catch { }
            try { HandPivotXCfg = Config.Bind("Replay", "HandPivotX", 0.5f, "手部指示器锚点 X（0~1，指尖所在比例；抓到小游戏的手之后会自动写回）。"); HandPivotX = HandPivotXCfg.Value; } catch { }
            try { HandPivotTable = Config.Bind("Replay", "HandPivotTable", "handPointIdle2=0.087,0.971;handPointClick=0.065,0.963", "逐姿势锚点覆盖（名字=x,y;名字=x,y）。握拳系不用填，用游戏 pivot；指点系实测指尖在图的左上方，已给默认值。").Value ?? ""; ParsePivotTable(); } catch { }
            try { HandPivotYCfg = Config.Bind("Replay", "HandPivotY", 0.5f, "手部指示器锚点 Y（0~1，指尖所在比例）。"); HandPivotY = HandPivotYCfg.Value; } catch { }
            try { HandTilt = Config.Bind("Replay", "HandTilt", true, "手跟随手柄的**加速度**（读 DualSense 加速度计，线性加速度积分成位移，不映射倾斜姿态）。").Value; } catch { }
            try { HandAxisX = Config.Bind("Replay", "HandAxisX", "-y", "手水平方向取哪个加速度分量：x/y/z，可加负号（空=不动）。").Value ?? "-y"; } catch { }
            try { HandAxisY = Config.Bind("Replay", "HandAxisY", "-z", "手竖直方向取哪个加速度分量：x/y/z，可加负号（空=不动）。").Value ?? "-z"; } catch { }
            try { PadPanelZoomAnim = Config.Bind("Replay", "PadPanelZoomAnim", true, "绑了线性放大/缩小的扳机按下时，把整块手柄面板按压力缩小（60%→45%）。").Value; } catch { }
            try { PadTouchDot = Config.Bind("Debug", "PadTouchDot", false, "触摸板调试红点：标出映射位置（默认关）。").Value; } catch { }
            try { HandSpring = Config.Bind("Replay", "HandSpring", 220f, "手部跟随的弹簧刚度（越大越快）。").Value; } catch { }
            try { HandDamp = Config.Bind("Replay", "HandDamp", 22f, "手部跟随的阻尼（越小过冲/回弹越明显）。").Value; } catch { }
            try { PadPanelScaleAmount = Config.Bind("Replay", "PadPanelScaleAmount", 0.03f, "面板随扳机缩放的正负幅度（0.03 = ±3%）。").Value; } catch { }
            try { HandTiltAmount = Config.Bind("Replay", "HandTiltAmount", 1f, "加速度→距离增益（0~4；1 ≈ 1g 加速度对应 120 画布单位位移，0 = 原位）。").Value; } catch { }
            try { HandScale = Mathf.Clamp(Config.Bind("Replay", "HandScale", 3.5f, "设置页手柄图里手部指示器的放大倍数（1~12，默认 500%）。").Value, 1f, 12f); } catch { }
            try { PadTouchpadPointer = Config.Bind("Replay", "TouchpadPointer", true, "触摸板当鼠标指针用（绝对定位、按下=左键）；关掉则回到「分左右半当两个按钮」。").Value; } catch { }
            try { PadCursorSpeed = Mathf.Clamp(Config.Bind("Replay", "PadCursorSpeed", 1800f, "右摇杆推到底时的指针速度（像素/秒，200~3000）。").Value, 200f, 3000f); } catch { }
            try { PadDump = Config.Bind("Debug", "PadDump", false, "诊断：整包 dump HID 输入报告（最多 60 条），用来核对按键/触摸板字节偏移。").Value; } catch { }
            try { KillAllUi = Config.Bind("Debug", "KillAllUi", false, "实验：回放时关掉所有 Canvas（含未激活），判断黑区是不是 UI。").Value; } catch { }
            try { HideDarkUi = Config.Bind("Debug", "HideDarkUi", false, "实验：回放时关掉全屏暗色 UI（GlobalDark/昏迷暗角），排查黑区用。").Value; } catch { }
            try { ScreenOverride = Config.Bind("Debug", "ScreenOverride", "", "回放时强写屏幕材质参数，例如 _NightVisAmount=1;_BrightMult=5（排查黑暗遮罩用，留空=不写）。").Value; } catch { }
            try
            {
                FreeWalkSpeedCfg = Config.Bind("Replay", "FreeWalkSpeed", 50f, "自由漫游时左摇杆的移动速度（世界单位/秒，推到底时）。");
                FreeWalkSpeed = Mathf.Clamp(FreeWalkSpeedCfg.Value, 5f, 80f);
            }
            catch { }
            try
            {
                FreeWalkCurveCfg = Config.Bind("Replay", "FreeWalkCurve", 1.4f, "自由漫游摇杆曲线（tan）：0.8=接近线性，1.35=前段细后段猛，1.5=更极端。");
                FreeWalkCurve = Mathf.Clamp(FreeWalkCurveCfg.Value, 0.6f, 1.55f);
            }
            catch { }
            try
            {
                ZoomTriggerRateCfg = Config.Bind("Replay", "ZoomTriggerRate", 3.7f, "扳机缩放速度：推到底时每秒的倍率（2.2 ≈ 一秒 2.2 倍）。");
                ZoomTriggerRate = Mathf.Clamp(ZoomTriggerRateCfg.Value, 1.2f, 6f);
            }
            catch { }
            try
            {
                ZoomTriggerCurveCfg = Config.Bind("Replay", "ZoomTriggerCurve", 1.4f, "扳机缩放曲线（tan）：0.8=接近线性，1.35=轻按细、按到底猛。");
                ZoomTriggerCurve = Mathf.Clamp(ZoomTriggerCurveCfg.Value, 0.6f, 1.55f);
            }
            catch { }
            try { ZoomSmoothRate = Config.Bind("Replay", "ZoomSmoothRate", 8f, "缩放平滑速率（每秒逼近目标值的速度，4=慢 12=快）。").Value; } catch { }
            try { ForceAmbient = Config.Bind("Replay", "ForceAmbient", -1, "强制环境光：-1 按录像，0 全黑，1 暗(0.12)，2 亮(0.4)。排查地图太黑时设 2。").Value; } catch { }
            try { AmbientFallback = Config.Bind("Replay", "AmbientFallback", 2,
                "旧录像没有记录 ambientlight 时的兜底：0=全黑 1=暗(0.12) 2=亮(0.4)。").Value; } catch { }
            try { KillDuplicateShells = Config.Bind("Replay", "KillDuplicateShells", false,
                "实验性：把多余的本地空壳彻底销毁（只保留相机跟随的那具）。会碰模组内部的玩家表，先看 replay: 拆除多余空壳 日志再决定是否常开。").Value; } catch { }
            try { ReplayPatches.CaptureAll = Config.Bind("Recording", "CaptureAllEffects", true,
                "录制所有能挂的表现层：实例化特效（攻击/死亡/碎屑）+ 所有 Animator.Play。精度优先，体积会涨。").Value; } catch { }
            // 原版行为严格遵守：默认不补播、不发明任何"更好听"的东西。
            // 打开它 = 主动偏离原版（只在做展示/诊断时用）。
            try { MusicFallback = Config.Bind("Replay", "MusicFallback", false,
                "录像里没记到音乐时是否补播一首（默认关闭 = 严格按原版，该静默就静默）。").Value; } catch { }
            try { AutoCheats = Config.Bind("Replay", "AutoCheats", true, "进入回放时自动开启作弊（sv_cheats + 客户端作弊命令）。").Value; } catch { }
            try { AutoSpectate = Config.Bind("Replay", "AutoSpectate", true, "回放开始时让客户端自动进入观战模式（尝试避免生成本地身体）。").Value; } catch { }
            try
            {
                SmoothSlowMotion = Config.Bind("Replay", "SmoothSlowMotion", true,
                    "慢放（<1x）时对角色位置做曲线插帧，消除数据帧之间的瞬移").Value;
            }
            catch { }
            try { SkipPumpTick = Config.Bind("Debug", "SkipPumpTick", false, "实验：跳过 ReplayPump.Tick。").Value; } catch { }
            try { PreloadReplayIntoMemory = Config.Bind("Replay", "PreloadReplayIntoMemory", false, "把录像文件整体读进内存（大录像会占几百 MB；只怀疑读盘时才开）。").Value; } catch { }
            try { SkipLesClientUpdate = Config.Bind("Debug", "SkipLesClientUpdate", false, "实验：回放期跳过 LES 客户端 Update。").Value; } catch { }
            try { SkipNetDoUpdate = Config.Bind("Debug", "SkipNetDoUpdate", false, "实验：回放期跳过模组 Net.DoUpdate。").Value; } catch { }
            try { SkipReplayModeTick = Config.Bind("Debug", "SkipReplayModeTick", false, "实验：跳过 ReplayMode.Tick。").Value; } catch { }
            try { ManualGCNoCollect = Config.Bind("Debug", "ManualGCNoCollect", false, "实验：回放期 Manual GC 模式且完全不回收（验证卡顿是否来自 GC）。").Value; } catch { }
            try { ManualGCInReplay = Config.Bind("Debug", "ManualGCInReplay", false, "调试：回放期手动分片 GC（验证 130ms 卡顿是否来自自动 GC 全回收）。").Value; } catch { }
            try { DispatchSliceMs = Config.Bind("Replay", "DispatchSliceMs", 6f, "每帧投递回放消息的时间片（毫秒）。录像里的消息是成批到达的，太小会追不上、太大会卡顿。").Value; } catch { }
            try { DisableCameraHooks = Config.Bind("Debug", "DisableCameraHooks", false, "调试：不挂 Camera.onPreCull（平滑/布娃娃姿态）。").Value; } catch { }
            try { DisableModRemoteRagdoll = Config.Bind("Debug", "DisableModRemoteRagdoll", false, "调试：回放期让模组远程布娃娃补丁失效。").Value; } catch { }
            try { ApplyRagdoll = Config.Bind("Replay", "ApplyRagdoll", true, "回放是否接管布娃娃肢体姿态（Fx[27]）。").Value; } catch { }
            try { DisableFluidInReplay = Config.Bind("Debug", "DisableFluidInReplay", false, "调试：回放期跳过液体模拟/渲染。").Value; } catch { }
            try { DisableChunkScriptInReplay = Config.Bind("Debug", "DisableChunkScriptInReplay", false, "调试：回放期跳过 ChunkScript.Update。").Value; } catch { }
            try { CullFarObjects = Config.Bind("Replay", "CullFarObjects", false, "实验：回放时把远处建筑/粒子关掉，靠近再恢复。").Value; } catch { }
            try { CullRadius = Config.Bind("Replay", "CullRadius", 60f, "裁剪半径（米）。").Value; } catch { }
            try { CullInterval = Config.Bind("Replay", "CullInterval", 2f, "裁剪检查间隔（秒）。").Value; } catch { }
            try { SkipPeriodicTicks = Config.Bind("Debug", "SkipPeriodicTicks", false, "调试：停掉插件内所有 2 秒周期任务。").Value; } catch { }
            try { DisableScriptsInReplay = Config.Bind("Replay", "DisableScriptsInReplay", "none", "二分排查用：none / mod / 逗号分隔类名。回放期间停用这些脚本。").Value; } catch { }
            try { BlockMoveInput = Config.Bind("Replay", "BlockMoveInput", false, "回放时屏蔽鼠标/键盘输入（防止操控录像里的身体）。默认关闭：先让观看者自由操作，确认无副作用再开。").Value; } catch { }
            try { HideOtherBodies = Config.Bind("Replay", "HideOtherBodies", true, "隐藏除 POV 目标外的所有玩家身体（慎用，已验证前保持关闭）。").Value; } catch { }
            try { PovHijackLocal = Config.Bind("Replay", "PovHijackLocal", false, "POV 时把 LocalPlayer 指向录像玩家，让 HUD 显示真实血量/物品。").Value; } catch { }
            try { ReplayPadBind.Load(Config); } catch { }
            LoadExperimentFile();   // BepInEx/config/replay_exp.txt 里的实验开关（优先于 cfg）
            ReplayWriter.MemorySink = MemorySink.Value;
            ReplayWriter.NullStream = NullStream.Value;
            if (AllocTest.Value)
            {
                _allocKeep1 = new byte[1 << 20];
                _allocKeep2 = new byte[K4os.Compression.LZ4.LZ4Codec.MaximumOutputSize(1 << 20)];
                Logger.LogInfo("alloc test: 已常驻分配 " + ((_allocKeep1.Length + _allocKeep2.Length) / 1024) + "KB");
            }
            ReplayBridge.Init();
            ReplayPatches.DisableList = (PatchDisable.Value ?? "").Split(',');
            _harmony = new Harmony(Guid);
            if (NoPatches.Value) { Logger.LogWarning("patch: 已禁用全部 Harmony 补丁（诊断）"); }
            else try { ReplayPatches.Install(_harmony); }
            catch (Exception e) { Logger.LogError("replay: harmony install failed: " + e); }

            if (DeepProfile.Value)
            {
                try { ReplayDeepProfiler.Install(_harmony); }
                catch (Exception e) { Logger.LogError("deep profiler failed: " + e); }
            }

            gameObject.AddComponent<ReplayHotkeys>();
            StartCoroutine(FrameEndMarker());
            Logger.LogInfo("Casualties: Replay " + Version + " loaded (replays: " + ReplayPaths.Dir
                + ", build=" + BuildStamp() + ")");
        }

        /// <summary>构建标识：DLL 自己的写入时间。换着 DLL 测的时候，日志里第一行就能确认跑的是哪一版。</summary>
        static string BuildStamp()
        {
            try { return System.IO.File.GetLastWriteTime(typeof(ReplayPlugin).Assembly.Location).ToString("MM-dd HH:mm:ss"); }
            catch { return "?"; }
        }

        // ---- FPS 监控：录制中 / 停止后各记一段，用来对比 ----
        int _fpsFrames;
        int _slowFrames;
        float _windowTimeStart;
        long _benchAccumNs;
        int _benchCount;
        float _windowRealStart;
        float _fpsNext;
        float _fpsSmooth = 60f;
        float _watchUntil = -1f;

        void UpdateFps()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > 0f) _fpsSmooth = Mathf.Lerp(_fpsSmooth, 1f / dt, 0.05f);
            if (dt > 0.0167f) _slowFrames++;
            _fpsFrames++;

            float now = Time.unscaledTime;
            if (now < _fpsNext) return;
            if (_windowRealStart <= 0f) { _windowRealStart = Time.realtimeSinceStartup; _windowTimeStart = Time.time; }
            float realDt = Time.realtimeSinceStartup - _windowRealStart;
            float gameDt = Time.time - _windowTimeStart;
            _windowRealStart = Time.realtimeSinceStartup;
            _windowTimeStart = Time.time;
            string rate = " tRate=" + (realDt > 0.01f ? (gameDt / realDt).ToString("0.00") : "-")
                + " fixedDt=" + Time.fixedDeltaTime.ToString("0.000");
            _fpsNext = now + 2f;
            if (DeepProfile.Value) ReplayLog.Info(ReplayDeepProfiler.Report());
            if (!Diagnostics) return;   // 平时不刷 fps 行

            string tag = ReplayRecorder.IsRecording ? "REC" : (now < _watchUntil ? "POST" : "IDLE");
            if (tag == "IDLE" && _fpsFrames < 0) return;
            string our = _tickFrames > 0
                ? "  ourTickAvg=" + (_tickTotalMs / _tickFrames).ToString("0.00") + "ms ourTickMax=" + _tickMaxMs.ToString("0.00") + "ms"
                : "";
            string cap = " tfr=" + Application.targetFrameRate + " vsync=" + QualitySettings.vSyncCount
                + " capFr=" + Time.captureFramerate + " scale=" + Time.timeScale + " focus=" + Application.isFocused;
            string dtInfo = " dt=" + (Time.unscaledDeltaTime * 1000f).ToString("0.0") + "ms";
            string gap = " | " + ReplayGapProbe.Report();
            string gc = " gc0=" + System.GC.CollectionCount(0) + " gc2=" + System.GC.CollectionCount(2)
                + " mem=" + (System.GC.GetTotalMemory(false) / (1024 * 1024)) + "MB";
            ReplayLog.Info("fps: " + tag + " " + _fpsSmooth.ToString("0.0") + " slow=" + _slowFrames + "/" + _fpsFrames + dtInfo + cap + gap + gc + " phantom=" + (ReplayRecorder.IsRecording ? (ReplayRecorder.PhantomPaused ? "PAUSED" : "live") : "-") + our);
            _tickTotalMs = 0; _tickMaxMs = 0; _tickFrames = 0;
            _slowFrames = 0;
            _fpsFrames = 0;
        }

        static readonly System.Diagnostics.Stopwatch TickSw = new System.Diagnostics.Stopwatch();
        static double _tickTotalMs, _tickMaxMs;
        static Unity.Profiling.ProfilerRecorder _recScripts, _recRender, _recPhysics, _recGui;

        static void EnsureRecorders()
        {
            try
            {
                if (_recScripts.Valid) return;
                _recScripts = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Scripts, "BehaviourUpdate");
                _recRender = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Render, "Camera.Render");
                _recPhysics = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Physics, "Physics.Processing");
                _recGui = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Scripts, "GC.Collect");
            }
            catch { }
        }

        static string RecorderLine()
        {
            try
            {
                EnsureRecorders();
                double Ms(Unity.Profiling.ProfilerRecorder r) => r.Valid ? r.LastValue / 1000000.0 : -1;
                return "scripts=" + Ms(_recScripts).ToString("0.0") + "ms render=" + Ms(_recRender).ToString("0.0")
                    + "ms phys=" + Ms(_recPhysics).ToString("0.0") + "ms gccollect=" + Ms(_recGui).ToString("0.0") + "ms";
            }
            catch { return "recorders=?"; }
        }
        static float _nextSpikeLog;
        static double _lastTickMs;
        static readonly float[] _secAt = new float[9];
        static readonly string[] _secName = { "keys", "uiArt", "recTicks", "applyTicks", "pumpMisc", "mode", "tail", "" };
        static int _gc0, _gc1, _gc2;

        static string GcDelta()
        {
            try
            {
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                string s = "GC=+" + (g0 - _gc0) + "/+" + (g1 - _gc1) + "/+" + (g2 - _gc2)
                    + " mem=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB";
                _gc0 = g0; _gc1 = g1; _gc2 = g2;
                return s;
            }
            catch { return "GC=?"; }
        }
        static int _tickFrames;

        void Update()
        {
            try
            {
                if (ReplayRecorder.IsRecording) _watchUntil = Time.unscaledTime + 10f;
                UpdateFps();
                // 诊断：录制期间跳过我们的全部逻辑（但保留 fps 输出，否则看不到结果）
                if (SkipUpdateWhileRecording.Value && ReplayRecorder.IsRecording) return;

                // 上一帧如果卡了，此刻槽位里是"上一整帧"的完整分段（pluginUpdate→…→frameEnd）
                if (Time.unscaledDeltaTime > 0.12f)
                {
                    try
                    {
                        ReplayLog.Warn("帧线 " + ReplayGapProbe.FrameTimeline()
                            + " | 上一帧 TickSw=" + _lastTickMs.ToString("0.0") + "ms");
                    }
                    catch { }
                }
                ReplayGapProbe.Mark("pluginUpdate");
                if (ReplayPump.IsActive) EnsureRecorders();   // 早点建，LastValue 才有上一帧的值
                _updStartAt = Time.realtimeSinceStartup;
                _updG0 = GC.CollectionCount(0); _updG1 = GC.CollectionCount(1); _updG2 = GC.CollectionCount(2);
                TickSw.Restart();
                _secAt[0] = Time.realtimeSinceStartup;
                ReplayPatches.ReplayAchievementGuard.Enforce();   // 回放期间关掉成就解锁
                ReplaySettingsPage.TickRegister();       // 等 Locale 就绪再注册（标签语言才对；失败才退回插入式）
                ReplaySettingsPage.WrapFeedbackDelegate();
                ReplayConsoleCommand.Tick();   // 每帧尝试注册控制台命令（等 ConsoleScript 就绪）
                ReplayKeys.TickRegister();     // Locale 就绪后再把热键注册进设置页（标签才会是正确语言）
                _secAt[1] = Time.realtimeSinceStartup;
                ReplayUiAssets.TickGenArt();   // 抓加载界面那套 gen 素材
                ReplayUiAssets.TickFont();     // 随包字体：只做一次
                ReplayTracer.Tick();           // 弹道线过期清理（回放结束后也要跑）
                _secAt[2] = Time.realtimeSinceStartup;
                if (Diagnostics)
                {
                    ReplayDeathProbe.Tick();   // 诊断：死亡瞬间游戏做了什么
                    ReplayNearProbe.Tick();    // 诊断：附近新出现的脚本组件
                    ReplayNpcProbe.Tick();     // 诊断：守卫/商人的视觉状态（录制 vs 回放）
                }
                ReplayGuardPose.TickRecording();   // 守卫姿势本地补录（模组同步只对有真实客户端的会话生效）
                ReplayLights.Tick();             // 灯光状态本地补录（Light2D 颜色/强度）
                ReplayCrystals.Tick();           // 水晶精灵染色本地补录（SetColor 里的本地随机）
                ReplayCrystalsApply.Tick();      // 回放端：按层缓存的水晶颜色，换层/定期补写
                ReplayRagdollRecord.Tick();      // 布娃娃肢体姿态补录（模组 SyncGroup3 对假客户端不开）
                ReplayTraders.Tick();            // 商人库存/好感补发（原本只在玩家开店时才发）
                ReplayGenRecorder.Tick();        // 生成事件：generatingWorld true→false 记一条
                ReplayDupeProbe.Tick();          // 诊断：同位置重复建筑（固定结构反复刷）
                ReplayRagdollApply.Tick();       // 回放端：每帧把录下的肢体姿态写回去
                ReplayTradersApply.Tick();       // 回放端：商人状态延迟应用（商人晚加载时重试）
                _secAt[3] = Time.realtimeSinceStartup;

                ReplayWallholes.Tick();           // 背景墙装饰（wallholes）本地补录
                ReplayClimbables.Tick();          // 攀爬实体（绳子/藤蔓）本地补录
                ReplayView.Tick();                // 视角缩放（滚轮/肩键）+ 手柄按键
                _secAt[4] = Time.realtimeSinceStartup;
                ReplayRecorder.Tick();
                ReplayTransportTuning.Tick();   // 直连环境放宽断连超时
                ReplayPump.TickRestart();   // seek 重载场景后，等场景就绪再重新开始播放
                _secAt[5] = Time.realtimeSinceStartup;
                ReplayCulling.Tick();       // 实验：远处对象裁剪
                ReplayTransportProbe.Tick(); // 诊断：运行时给传输层 Update 计时
                TickManualGc();              // 调试：回放期手动分片 GC
                TickAllocProbe();            // 诊断：主线程分配速率
                TickLanguageChange();        // 语言切换时刷新设置/热键文字
                try { ReplayPadDiagram.Tick(); } catch { }   // 设置栏里塞入手柄示意图
                if (!SkipReplayModeTick) ReplayMode.Tick();
                _secAt[6] = Time.realtimeSinceStartup;
                ReplaySmoothing.Enabled = SmoothSlowMotion;
                ReplaySmoothing.Tick();     // 慢放时的曲线插帧（纯表现层）
                TryAutoStop();
            TryAutoRecord();
                ReplayDiag.Tick();
                _secAt[7] = Time.realtimeSinceStartup;
                TickSw.Stop();
                _lastTickMs = TickSw.Elapsed.TotalMilliseconds;
                ReplayGapProbe.Mark("pluginEnd");

                if (TickSw.Elapsed.TotalMilliseconds > 30.0)
                {
                    try
                    {
                        var sb2 = new System.Text.StringBuilder("updsec:");
                        for (int i = 1; i <= 7; i++)
                        {
                            if (_secAt[i] <= 0f) { sb2.Append(' ').Append(_secName[i - 1]).Append("=-"); continue; }
                            float prev = _secAt[i - 1] > 0f ? _secAt[i - 1] : _secAt[0];
                            sb2.Append(' ').Append(_secName[i - 1]).Append('=')
                               .Append(((_secAt[i] - prev) * 1000f).ToString("0.0"));
                            _secAt[i] = 0f;
                        }
                        _secAt[0] = 0f;
                        ReplayLog.Warn(sb2.ToString());
                    }
                    catch { }
                }

                // 卡顿归因：整帧超过 120ms 时，把"我们自己的 Update 占了多少"打出来。
                // 我们占得少 → 锅在模组/游戏侧；占得多 → 就在下面的调用里。
                if (Time.unscaledDeltaTime > 0.12f && Time.unscaledTime >= _nextSpikeLog)
                {
                    _nextSpikeLog = Time.unscaledTime + 1f;
                    string pos = "-";
                    try
                    {
                        uint ms0 = ReplayPump.PositionMs;
                        pos = (ms0 / 60000) + ":" + ((ms0 / 1000) % 60).ToString("00");
                    }
                    catch { }
                    ReplayLog.Warn("卡顿 " + Time.unscaledDeltaTime.ToString("0.00") + "s（本插件 Update "
                        + TickSw.Elapsed.TotalMilliseconds.ToString("0.0") + "ms，"
                        + (ReplayPump.IsActive ? "回放中 t=" + pos : "非回放")
                        + " 地形队列=" + ReplayPump.PendingTerrainHold + " 区块队列=" + ReplayPump.PendingChunks
                        + " 间隙=" + ReplayGapProbe.Report() + " 帧内=" + ReplayGapProbe.FrameTimeline()
                        + " " + GcDelta() + " " + RecorderLine()
                        + " bodyUpd=" + ReplayPatches.BodyUpdateTimer.SumMs.ToString("0.0") + "ms/"
                        + ReplayPatches.BodyUpdateTimer.Count + "个 " + ReplayPatches.GameUpdateTimer.Report() + "）");
                    ReplayPatches.BodyUpdateTimer.SumMs = 0; ReplayPatches.BodyUpdateTimer.Count = 0;
                }

                if (ReplayRecorder.IsRecording)
                {
                    double ms = TickSw.Elapsed.TotalMilliseconds;
                    _tickTotalMs += ms;
                    if (ms > _tickMaxMs) _tickMaxMs = ms;
                    _tickFrames++;
                }
            }
            catch (Exception e) { ReplayLog.Error("replay: update " + e); }
        }

        static float _updStartAt;
        static int _updG0, _updG1, _updG2;


        static void TickManualGc()
        {
            if (!ReplayPlugin.ManualGCInReplay || !ReplayPump.IsActive) return;
            try
            {
                UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Manual;
                // 每帧给 GC 1ms 时间片；分片版不会一次冻结整个堆
                UnityEngine.Scripting.GarbageCollector.CollectIncremental(1000000UL);
            }
            catch { }
        }


        static System.Reflection.MethodInfo _allocMethod;
        static bool _allocChecked;
        static long _allocLast;
        static float _allocNext;
        static float _gcWatchNext;

        /// <summary>诊断：主线程分配速率（Mono 的 GetAllocatedBytesForCurrentThread，有就每 2 秒打一条）。</summary>
        static long _allocBytesLast;

        static void TickAllocProbe()
        {
            try
            {
                if (!_allocChecked)
                {
                    _allocChecked = true;
                    _allocMethod = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    ReplayLog.Info("alloc: API " + (_allocMethod != null ? "可用" : "不可用"));
                }

                if (Time.unscaledTime < _gcWatchNext) return;
                _gcWatchNext = Time.unscaledTime + 5f;

                long heap = GC.GetTotalMemory(false);
                string extra = "";
                if (_allocMethod != null)
                {
                    try
                    {
                        long nowB = (long)_allocMethod.Invoke(null, null);
                        if (_allocBytesLast > 0) extra = " alloc=" + ((nowB - _allocBytesLast) / 1024) + "KB/5s";
                        _allocBytesLast = nowB;
                    }
                    catch (Exception e2) { extra = " allocErr=" + e2.GetType().Name; }
                }
                if (_allocLast > 0)
                    ReplayLog.Info("heap: +" + Math.Max(0, heap - _allocLast) / (1024 * 1024) + "MB/5s" + extra
                        + " mem=" + (heap / (1024 * 1024)) + "MB"
                        + (ReplayPump.IsActive ? "（回放中）" : ""));
                _allocLast = heap;
            }
            catch { }
        }


        /// <summary>实验开关：BepInEx/config/replay_exp.txt，每行 key=value。
        /// 用文件而不是 cfg，避免退出游戏时配置被重写丢掉。支持的 key：
        /// SkipReplayModeTick / SkipPumpTick / SkipNetDoUpdate / SkipLesClientUpdate /
        /// ManualGCNoCollect / ManualGCInReplay / SkipPeriodicTicks / DispatchSliceMs。</summary>
        static void LoadExperimentFile()
        {
            try
            {
                string path = System.IO.Path.Combine(Paths.ConfigPath, "replay_exp.txt");
                if (!System.IO.File.Exists(path)) return;
                foreach (var raw in System.IO.File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    bool on = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    switch (k)
                    {
                        case "SkipReplayModeTick": SkipReplayModeTick = on; break;
                        case "SkipPumpTick": SkipPumpTick = on; break;
                        case "SkipNetDoUpdate": SkipNetDoUpdate = on; break;
                        case "SkipLesClientUpdate": SkipLesClientUpdate = on; break;
                        case "ManualGCNoCollect": ManualGCNoCollect = on; break;
                        case "ManualGCInReplay": ManualGCInReplay = on; break;
                        case "SkipPeriodicTicks": SkipPeriodicTicks = on; break;
                        case "CullFarObjects": CullFarObjects = on; break;
                        case "PreloadReplayIntoMemory": PreloadReplayIntoMemory = on; break;
                        case "SkipNetAfterSec": { float f2; if (float.TryParse(v, out f2)) SkipNetAfterSec = f2; break; }
                        case "BlankRenderers": BlankRenderers = on; break;
                        case "DisableVisualClean": DisableVisualClean = on; break;
                        case "DispatchSliceMs": { float f; if (float.TryParse(v, out f)) DispatchSliceMs = f; break; }
                    }
                }
                ReplayLog.Info("exp: 已读取 replay_exp.txt");
            }
            catch (Exception e) { ReplayLog.Warn("exp: 读取失败 " + e.Message); }
        }


        static bool? _lastEnglish;
        static float _langForceAt = -1f;
        static bool _langSceneHooked;
        static float _langNext;
        static float _langDiagNext;

        /// <summary>检测界面语言变化，实时刷新设置页/热键页里已注册的文字。</summary>
        static void TickLanguageChange()
        {
            try
            {
                if (!_langSceneHooked)
                {
                    _langSceneHooked = true;
                    UnityEngine.SceneManagement.SceneManager.sceneLoaded += (sc, mode) => { _langForceAt = Time.unscaledTime + 0.8f; };
                }

                if (Time.unscaledTime < _langNext) return;
                _langNext = Time.unscaledTime + 1f;
                bool en = ReplayText.IsEnglish;

                // 诊断：切换期间每秒打印一次实际语言名
                string nm = "";
                try { nm = Locale.currentLangName ?? ""; } catch { }
                if (Time.unscaledTime >= _langDiagNext)
                {
                    _langDiagNext = Time.unscaledTime + 5f;
                    ReplayLog.Info("lang: name=" + nm + " en=" + en);
                }

                // 场景重载（切语言会触发）后强制刷新一次，不依赖 IsEnglish 是否翻转
                if (_langForceAt > 0f && Time.unscaledTime >= _langForceAt)
                {
                    _langForceAt = -1f;
                    ReplaySettingsPage.RefreshLanguage();
                    ReplayKeys.RefreshLanguage();
                    ReplayLog.Info("i18n: 场景重载后强制同步文字（name=" + nm + "）");
                }
                if (_lastEnglish == null) { _lastEnglish = en; return; }
                if (en == _lastEnglish.Value) return;
                _lastEnglish = en;
                ReplaySettingsPage.RefreshLanguage();
                ReplayKeys.RefreshLanguage();
                ReplayLog.Info("i18n: 语言切换为 " + (en ? "en" : "zh") + "，已刷新设置/热键文字");
            }
            catch { }
        }

        void LateUpdate()
        {
            ReplayGapProbe.Mark("lateUpdate");

            // 卡顿窗口归因：从 Update 开始到 LateUpdate 之间，GC 有没有动过。
            try
            {
                float dt = Time.realtimeSinceStartup - _updStartAt;
                if (dt > 0.1f)
                {
                    int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                    if (g0 != _updG0 || g1 != _updG1 || g2 != _updG2)
                        ReplayLog.Warn("帧内 GC " + (dt * 1000f).ToString("0") + "ms GC=+"
                            + (g0 - _updG0) + "/+" + (g1 - _updG1) + "/+" + (g2 - _updG2)
                            + " mem=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB");
                }
            }
            catch { }
        }

        System.Collections.IEnumerator FrameEndMarker()
        {
            while (true)
            {
                yield return new WaitForEndOfFrame();
                ReplayGapProbe.Mark("frameEnd");
            }
        }

        static float _leftWorldAt;

        /// <summary>
        /// 离开这一局（"保存并退出"/回菜单）后自动收尾：把录像正常结束掉。
        /// 以前只在 OnApplicationQuit 里 Stop，玩家回到菜单以后录制还在继续，
        /// 文件要等整个游戏退出才闭合；期间换层/开新局的数据会混进同一个文件。
        ///
        /// 判定（两个条件同时满足，持续 2 秒）：
        ///   ① 场景离开 SampleScene；
        ///   ② **网络会话已经结束**（`Net.IsRunning == false`）。
        /// 只看场景不够：换层同样会短暂卸载场景，2 秒的窗口在慢机器上会被误判；
        /// 而换层时会话一直是活的，加了这条就不会误切。
        /// </summary>
        void TryAutoStop()
        {
            if (!ReplayRecorder.IsRecording) { _leftWorldAt = 0f; return; }
            if (!ReplayRecorder.SawWorld) return;

            string scene = "";
            try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name; } catch { }

            bool sessionAlive = false;
            try { sessionAlive = Net.IsRunning; } catch { }

            bool left = !string.Equals(scene, "SampleScene", StringComparison.OrdinalIgnoreCase) && !sessionAlive;
            if (!left) { _leftWorldAt = 0f; return; }

            if (_leftWorldAt <= 0f) { _leftWorldAt = Time.unscaledTime; return; }
            if (Time.unscaledTime - _leftWorldAt < 2f) return;

            _leftWorldAt = 0f;
            ReplayLog.Info("recorder: 会话已结束（场景=" + scene + "），自动收尾录像");
            try
            {
                ReplayRecorder.Stop();
                _autoRecordDone = false;   // 回菜单后再开局要能重新武装
            }
            catch (Exception e) { ReplayLog.Warn("recorder: 自动收尾失败 " + e.Message); }
        }

        void TryAutoRecord()
        {
            // 重新装填：① 重新进入主机状态 ② 离开世界且没在录
            //    两者都算"新的一局"，否则录过一次之后换一局不会再自动开始
            try
            {
                bool isServer = Net.IsServer;
                bool inWorld = WorldGeneration.world != null && WorldGeneration.world.worldExists;

                if (isServer && !_wasServer) { _autoRecordDone = false; ReplayLog.Info("recorder: 进入主机状态，重新武装自动录制"); }
                if (!inWorld && !ReplayRecorder.IsRecording && _autoRecordDone)
                {
                    _autoRecordDone = false;
                    ReplayLog.Info("recorder: 已离开世界，下一局可再次自动录制");
                }
                _wasServer = isServer;
            }
            catch { }

            if (!AutoRecord.Value || _autoRecordDone || ReplayRecorder.IsRecording) return;

            // 回放期间不自动录制：回放不是"真在玩"，录下来只会得到一份全是回放数据的垃圾文件
            //（实测 042918：回放时自动开录，10 秒才 109 条记录）。手动 F5 仍然可以录。
            if (ReplayPump.IsActive)
            {
                if (!_autoSkipLogged) { _autoSkipLogged = true; ReplayLog.Info("recorder: 回放中，跳过自动录制"); }
                return;
            }
            _autoSkipLogged = false;

            if (Time.unscaledTime < _nextAutoRecordTry) return;
            _nextAutoRecordTry = Time.unscaledTime + 2f;

            // 关键：世界生成之前就要开始录，否则 StartGameAnnouncement / 种子公告 / 换层这些
            // "引导包"全都会漏掉，回放端就没有世界可承载。
            if (!Net.IsServer) return;

            // 阶段一不要求 LES 就绪：先把文件和广播流开起来，
            // 幽灵玩家等 ServerEntityManager 出现再挂（见 ReplayRecorder.Tick）。
            bool ok = ReplayRecorder.Start();
            if (ok) { _autoRecordDone = true; ReplayLog.Info("recorder: 自动录制已启动"); }
            else ReplayLog.Warn("recorder: 自动录制启动失败");
        }

        void OnApplicationQuit()
        {
            if (ReplayRecorder.IsRecording) ReplayRecorder.Stop();
        }

        /// <summary>
        /// 启动时打印依赖版本与 CCL API 可用性。
        /// 我们跟随 Together 的版本走（CCL 随模组一起升级），
        /// 这一行能区分"是游戏/模组变了"还是"我们自己的代码坏了"。
        /// </summary>
        static void LogDependencies()
        {
            try
            {
                string together = AsmVersion(typeof(Net).Assembly);
                string ccl = "missing";
                bool hasConsole = false, hasOptions = false;

                try
                {
                    ccl = AsmVersion(typeof(CUCoreLib.Registries.ConsoleCommandRegistry).Assembly);
                    hasConsole = System.Linq.Enumerable.Any(
                        typeof(CUCoreLib.Registries.ConsoleCommandRegistry).GetMethods(),
                        m => m.Name == "Register"
                            && m.GetParameters().Length >= 3
                            && m.GetParameters()[0].ParameterType == typeof(string)
                            && m.GetParameters()[1].ParameterType == typeof(string));
                    hasOptions = typeof(CUCoreLib.Registries.ModOptionsRegistry)
                        .GetMethod("Register", new[] { typeof(CUCoreLib.Data.ModOptionDefinition) }) != null;
                }
                catch { }

                ReplayLog.Info("deps: game=" + Application.version + " together=" + together + " ccl=" + ccl
                    + " consoleApi=" + (hasConsole ? "ok" : "missing")
                    + " optionsApi=" + (hasOptions ? "ok" : "missing"));
            }
            catch (Exception e) { ReplayLog.Warn("deps: " + e.Message); }
        }

        static string AsmVersion(System.Reflection.Assembly asm)
        {
            try
            {
                var v = asm.GetName().Version;
                return v != null ? v.ToString() : "?";
            }
            catch { return "?"; }
        }
    }
}
