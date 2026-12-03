using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 录制钩子 —— 全部打在"带 NetDataWriter 的那一层"。
    ///
    /// 为什么不是 Net.Server_SendToClients：
    /// Server_SendToClientsVeryReliable 在 Steam 环境下会直接调用 TransportSteamworks，
    /// 完全绕过 Net 的那层封装。而 Span 参数又没法传给 Harmony 补丁方法。
    /// 所以这里覆盖所有"收 NetDataWriter 的发送入口"：
    ///   Server_SendTo(DeliveryMethod, NetDataWriter, knetid)
    ///   Server_SendToClients(DeliveryMethod, NetDataWriter, knetid / IReadOnlyList<ScavPlayer> / IEnumerable<knetid>)
    ///   Server_SendToClientsVeryReliable(NetDataWriter, IEnumerable<knetid>)
    /// 同一条消息可能经过两三层，用"内容 + 时间窗"去重。
    /// </summary>
    internal static class ReplayPatches
    {
        internal static readonly List<string> Installed = new List<string>();

        /// <summary>诊断：记录前 10 次发送调用（哪个补丁在跑、消息 id）。</summary>
        internal static int _sendLogs;
        internal static void LogSend(string tag, NetDataWriter w)
        {
            if (w == null || w.Length <= 0) return;
            if (_sendLogs++ >= 10) return;
            ReplayLog.Info("send: " + tag + " id=" + w.Data[0] + " len=" + w.Length);
        }
        internal static string[] DisableList = new string[0];

        static bool Disabled(string name)
        {
            foreach (var d in DisableList)
                if (d != null && d.Trim().Length > 0 && string.Equals(d.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        static Type Strip(Type t) => t.IsByRef ? (t.GetElementType() ?? t) : t;
        static bool IsByRefValue(Type t) => t.IsByRef && t.GetElementType() != null && t.GetElementType().IsValueType;
        static bool IsByRefRef(Type t) => t.IsByRef && t.GetElementType() != null && !t.GetElementType().IsValueType;

        static MethodBase Find(string name, Func<ParameterInfo[], bool> shape)
        {
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(Net)))
            {
                if (m.Name != name) continue;
                if (shape(m.GetParameters())) return m;
            }
            return null;
        }

        static bool HasWriterAt(ParameterInfo[] ps, int index, int count)
            => ps.Length == count && Strip(ps[index].ParameterType) == typeof(NetDataWriter);

        // ---- 单播：带 knetid，能拿到收件人 ----
        [HarmonyPatch]
        /// <summary>记录设置页当前标签，语言切换后用它重建页面（CCL 的条目文字是建页时读的）。</summary>
        [HarmonyPatch(typeof(SettingsMenu), "SelectTab", new Type[] { typeof(Setting.SettingCategory) })]
        internal static class ReplaySettingsTabTracker
        {
            static void Postfix(Setting.SettingCategory category) => CurrentCategory = category;
        }

        internal static Setting.SettingCategory? CurrentCategory;


        /// <summary>诊断：回放里 R 健康面板第二次打不开时，记录被哪一条早退拦下。</summary>
        [HarmonyPatch(typeof(PlayerCamera), "ToggleWoundView")]

        /// <summary>诊断：R 按下时是否真的进了 HandleInput、搜索框是否抢焦点。</summary>
        [HarmonyPatch(typeof(PlayerCamera), "HandleInput")]
        internal static class ReplayRKeyProbe
        {
            static int _n;
            static void Prefix(PlayerCamera __instance)
            {
                try
                {
                    if (!ReplayPump.IsActive || _n >= 30) return;
                    KeyCode rk = KeyBinds.GetBind("woundview");
                    if (!Input.GetKeyDown(rk) && !Input.GetKeyDown(KeyCode.R)) return;
                    _n++;
                    string focus = "-";
                    try { focus = __instance.recipeFilterField != null && __instance.recipeFilterField.isFocused ? "field" : "none"; } catch { }
                    var wv = __instance.woundView;
                    ReplayLog.Info("rkey: bind=" + rk + " R=" + Input.GetKeyDown(KeyCode.R)
                        + " focus=" + focus + " open=" + (wv != null && wv.activeSelf)
                        + " uiOpen=" + ReplayPlugin.UiOpen);
                }
                catch { }
            }
        }

        internal static class ReplayWoundViewProbe
        {
            static int _logs;

            static void Prefix(PlayerCamera __instance, bool sound)
            {
                try
                {
                    if (!ReplayPump.IsActive || _logs >= 20) return;
                    _logs++;
                    var b = __instance != null ? __instance.body : null;
                    var wv = __instance != null ? __instance.woundView : null;
                    ReplayLog.Info("woundview: alive=" + (b != null && b.alive) + " conscious=" + (b != null && b.conscious)
                        + " open=" + (wv != null && wv.activeSelf)
                        + " isShell=" + (b != null && ReplayMode.IsShellBody(b))
                        + " cutscene=" + (WorldGeneration.world != null && WorldGeneration.world.cutsceneActive)
                        + " radial=" + __instance.radialOpen
                        + " crafting=" + (__instance.craftingPanel != null && __instance.craftingPanel.activeSelf)
                        + " mainView=" + (__instance.mainView != null && __instance.mainView.activeSelf));
                }
                catch { }
            }

            static void Postfix(PlayerCamera __instance)
            {
                try
                {
                    if (!ReplayPump.IsActive || _logs >= 40) return;
                    var wv = __instance != null ? __instance.woundView : null;
                    ReplayLog.Info("woundview-result: open=" + (wv != null && wv.activeSelf));
                }
                catch { }
            }
        }

        /// <summary>记下 Talk(lines, limb) 的 limb，供 &lt;limb&gt; 替换用（感染/残废台词是特定部位）。</summary>
        [HarmonyPatch(typeof(Talker), "Talk", new Type[] { typeof(System.Collections.Generic.List<string>), typeof(Limb), typeof(bool), typeof(bool) })]
        internal static class ReplayTalkerLimbHint
        {
            static void Prefix(Talker __instance, Limb limb)
            {
                try { if (limb != null) ReplayTalkerRecord.RememberLimb(__instance, limb); } catch { }
            }
        }

        internal static class Unicast
        {
            static MethodBase TargetMethod() => Find("Server_SendTo", ps =>
                HasWriterAt(ps, 1, 3) && IsByRefValue(ps[2].ParameterType));

            static bool Prefix(object[] __args)
            {
                if (__args == null || __args.Length < 3) return true;
                ushort id = __args[2] is knetid k ? (ushort)k : (ushort)0;

                if ((ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded))
                {
                    var w = __args[1] as NetDataWriter;
                    if (w != null && w.Length > 0)
                        ReplayRecorder.OnServerPacket(w.Data, w.Length, (byte)id, false);
                }

                // 假客户端没有真实 transport，真的发出去会抛异常 → 直接跳过发送
                if (ReplayPlugin.InjectFakeClient && id == ReplayPlugin.FakeClientId) return false;
                return true;
            }
        }

        // ---- 广播：单个 knetid ----
        [HarmonyPatch]
        internal static class BroadcastSingle
        {
            static MethodBase TargetMethod() => Find("Server_SendToClients", ps =>
                HasWriterAt(ps, 1, 3) && IsByRefValue(ps[2].ParameterType));

            static bool Prefix(object[] __args)
            {
                if (__args == null || __args.Length < 3) return true;
                ushort id = __args[2] is knetid k ? (ushort)k : (ushort)0;

                if ((ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded))
                {
                    var w0 = __args[1] as NetDataWriter;
                    if (w0 != null && w0.Length > 0)
                        ReplayRecorder.OnServerPacket(w0.Data, w0.Length, 0, true);
                }

                if (ReplayPlugin.InjectFakeClient && id == ReplayPlugin.FakeClientId) return false;
                return true;
            }
        }

        // ---- 广播：IEnumerable<knetid> ----
        [HarmonyPatch]
        internal static class BroadcastMany
        {
            static MethodBase TargetMethod() => Find("Server_SendToClients", ps =>
                HasWriterAt(ps, 1, 3) && IsByRefRef(ps[2].ParameterType));

            static bool Prefix(object[] __args)
            {
                if (__args == null || __args.Length < 3) return true;

                if ((ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded))
                {
                    var w0 = __args[1] as NetDataWriter;
                    LogSend("broadcast-many", w0);
                    if (w0 != null && w0.Length > 0)
                        ReplayRecorder.OnServerPacket(w0.Data, w0.Length, 0, true);
                }

                // 假客户端只是"录一份"，绝不能真的发出去。
                // 能就地移除的就移除；移除后空了就整条跳过。
                if (ReplayPlugin.InjectFakeClient && __args[2] is System.Collections.IEnumerable list)
                {
                    if (list is System.Collections.IList ilist)
                    {
                        for (int i = ilist.Count - 1; i >= 0; i--)
                            if (ilist[i] is knetid kk && (ushort)kk == ReplayPlugin.FakeClientId)
                                ilist.RemoveAt(i);
                        if (ilist.Count == 0) return false;
                        return true;
                    }

                    // 非 IList（IEnumerable / IReadOnlyList）没法就地改：重建一份去掉假 id 的列表。
                    // 关键：只"数"不改会让假 id 一起交给 transport → UNKNOWN PLAYER → 整轮广播抛异常，
                    // 真玩家因此收不到包，10 秒后超时掉线（见 HANDOVER 6.14）。
                    var keep = new List<knetid>();
                    foreach (var v in list)
                    {
                        if (!(v is knetid k)) continue;
                        if (ReplayPlugin.InjectFakeClient && (ushort)k == ReplayPlugin.FakeClientId) continue;
                        keep.Add(k);
                    }
                    if (keep.Count == 0) return false;
                    __args[2] = keep;
                }
                return true;
            }
        }

        // ---- 广播：单个 knetid（只有一个收件人时走这条）----
        [HarmonyPatch]
        internal static class BroadcastToId
        {
            static MethodBase TargetMethod() => Find("Server_SendToClients", ps =>
                HasWriterAt(ps, 1, 3) && IsByRefValue(ps[2].ParameterType));

            static bool Prefix(object[] __args)
            {
                if (__args == null || __args.Length < 3) return true;

                if (ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded)
                {
                    var w = __args[1] as NetDataWriter;
                    LogSend("broadcast-id", w);
                    if (w != null && w.Length > 0)
                        ReplayRecorder.OnServerPacket(w.Data, w.Length, 0, true);
                }

                // 发给假客户端的这份只录不发
                if (ReplayPlugin.InjectFakeClient && __args[2] is knetid k && (ushort)k == ReplayPlugin.FakeClientId)
                    return false;
                return true;
            }
        }

        // ---- 广播：IReadOnlyList<ScavPlayer> ----
        [HarmonyPatch]
        internal static class BroadcastPlayers
        {
            static MethodBase TargetMethod() => Find("Server_SendToClients", ps =>
                HasWriterAt(ps, 1, 3) && ps[2].ParameterType.Name.Contains("IReadOnlyList"));

            static void Prefix(object[] __args)
            {
                if (!(ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded) || __args == null || __args.Length < 3) return;
                var w = __args[1] as NetDataWriter;
                if (w == null || w.Length <= 0) return;
                LogSend("broadcast-players", w);
                ReplayRecorder.OnServerPacket(w.Data, w.Length, 0, true);
            }
        }

        // ---- VeryReliable（StartGameAnnouncement 走这条）----
        [HarmonyPatch]
        internal static class VeryReliable
        {
            static MethodBase TargetMethod() => Find("Server_SendToClientsVeryReliable", ps =>
                HasWriterAt(ps, 0, 2));

            static bool Prefix(object[] __args)
            {
                if (__args == null || __args.Length < 2) return true;

                if ((ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded))
                {
                    var w0 = __args[0] as NetDataWriter;
                    LogSend("very-reliable", w0);
                    if (w0 != null && w0.Length > 0)
                        ReplayRecorder.OnServerPacket(w0.Data, w0.Length, 0, true);
                }

                if (ReplayPlugin.InjectFakeClient && __args[1] is System.Collections.IEnumerable list)
                {
                    var keep = new List<knetid>();
                    foreach (var v in list)
                    {
                        if (!(v is knetid k)) continue;
                        if ((ushort)k == ReplayPlugin.FakeClientId) continue;
                        keep.Add(k);
                    }
                    if (keep.Count == 0) return false;
                    __args[1] = keep;
                }
                return true;
            }
        }

        // ---- 每 tick 把幽灵顶成 RequestBaseline ----
        [HarmonyPatch]
        internal static class LogicTick
        {
            static MethodBase TargetMethod()
            {
                var m = AccessTools.Method(typeof(LiteEntitySystem.ServerEntityManager), "OnLogicTick");
                if (m == null) ReplayLog.Error("patch: 找不到 ServerEntityManager.OnLogicTick");
                return m;
            }
            static void Prefix() => ReplayRecorder.OnBeforeServerTick();
        }

        /// <summary>
        /// 回放期间禁止解锁成就。
        ///
        /// 原版只在"玩家打了作弊指令"时置 `SteamManager.disableAchievements`（见 `ConsoleScript.CheckForCheats`）。
        /// 回放既不是作弊指令也不是正常游玩，但它会把录像里的所有事件重放一遍
        /// （击杀 Thornback、通关、各种条件成就），于是**看录像也能刷成就**。
        /// 这里在回放期间临时把该标志置真，结束后还原（不惩罚玩家）。
        /// </summary>
        internal static class ReplayAchievementGuard
        {
            static readonly System.Reflection.FieldInfo Field =
                typeof(SteamManager).GetField("disableAchievements",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            static bool Get() { try { return Field != null && (bool)Field.GetValue(null); } catch { return false; } }
            static void Set(bool v) { try { Field?.SetValue(null, v); } catch { } }

            static bool _saved, _prev, _logged;

            /// <summary>玩家自己用了作弊指令（原版 CheckForCheats 被调用）——那种情况不能替他把惩罚还原。</summary>
            internal static bool PlayerCheated;

            internal static bool DisabledNow { get { try { return Field != null && (bool)Field.GetValue(null); } catch { return false; } } }
            internal static int BlockedCount;

            [HarmonyPatch(typeof(ConsoleScript), "CheckForCheats")]
            internal static class CheatWatch
            {
                static void Prefix() { PlayerCheated = true; ReplayLog.Info("replay: 检测到玩家作弊指令（成就会保持关闭）"); }
            }

            /// <summary>
            /// **不再改写 `SteamManager.disableAchievements`。**
            ///
            /// 早先版本在回放期间把它置真、结束再还原，看起来很干净，但 Together 会把这个字段
            /// 当成"本局作弊了"的可信标记：
            ///   - `AchievementBreakSync.Server_Broadcast` 会把它广播给**联机大厅里的所有人**；
            ///   - `SavesystemPatch` 会把它写进存档头（`CHEATED`），之后每次读档都禁用成就；
            ///   - `SaveSystem.TryLoadGame` 读到 `cheatedSave` 就置真并弹警告。
            /// 换句话说：只要在联机时看一次录像，队友和存档都会被打上"作弊"烙印——比原 bug 更糟。
            ///
            /// 所以只保留"拦截解锁调用"这一层（不改任何状态，退出回放无副作用）。
            /// </summary>
            public static void Enforce()
            {
                // 故意留空：历史上这里改过 disableAchievements，见上面的说明。
            }

            /// <summary>
            /// 游戏/模组正常的解锁入口。回放中拦下并**打日志**——这条日志就是验证手段：
            /// 哪怕成就早就拿满、Steam 那边不会再变，只要看得到 "拦截成就尝试 X"，
            /// 就说明这条路径确实被挡住了（不然它会直接进 UnlockAchievement）。
            /// </summary>
            [HarmonyPatch(typeof(SteamManager), "TryUnlockAchievement")]
            internal static class BlockTryUnlock
            {
                static bool Prefix(string type)
                {
                    if (!ReplayPump.IsActive) return true;
                    BlockedCount++;
                    ReplayLog.Info("replay: 拦截成就尝试 " + type + "（回放中不解锁）");
                    return false;
                }
            }

            /// <summary>直接调 `UnlockAchievement` 的路径不看标志位，单独拦一道。</summary>
            [HarmonyPatch(typeof(SteamManager), "UnlockAchievement")]
            internal static class BlockDirectUnlock
            {
                static bool Prefix(string type)
                {
                    if (!ReplayPump.IsActive) return true;
                    ReplayLog.Info("replay: 拦截成就解锁 " + type + "（直接调用路径）");
                    return false;
                }
            }
        }

        /// <summary>
        /// 结局（第 11 层）会强制自毁"有芯片"的玩家：
        /// `ConcurrentEndings` 里 `if (ScientistDead && !LocalChipDetonateStarted) PlayerCamera.main.StartSelfDestruct()`。
        /// 回放里的空壳是假玩家，被这条规则炸掉之后就没有本地身体了（镜头/观战全废）。
        /// 两个入口都拦：StartSelfDestruct（不让播）+ IsUnchipped（让 chipped 分支直接跳过空壳）。
        /// </summary>
        [HarmonyPatch]
        internal static class ReplayEndingGuard
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(PlayerCamera), "StartSelfDestruct");
            static bool Prepare() => TargetMethod() != null;

            static bool Prefix()
            {
                if (!ReplayPump.IsActive) return true;
                ReplayLog.Info("replay: 跳过本地自毁序列（结局固定会炸 chipped 玩家，空壳不参与）");
                return false;
            }
        }

        /// <summary>回放中把本地空壳当"无芯片"看待，结局 / 任务 / 随行判定都不会点名它。</summary>
        [HarmonyPatch(typeof(ScavPlayer), nameof(ScavPlayer.IsUnchipped))]
        internal static class ShellUnchipped
        {
            static void Postfix(ScavPlayer __instance, ref bool __result)
            {
                if (__result || __instance == null) return;
                try
                {
                    if (ReplayPump.IsActive && __instance == ScavPlayer.LocalPlayer) __result = true;
                }
                catch { }
            }
        }

        /// <summary>
        /// 假身不跑 `Body.HandleVisuals`：这个函数每帧根据身体状态/物种把
        /// `radGlow`（Light2D）的强度写回去，我们关一次它写一次，所以会一直发光。
        /// 直接把整段视觉更新跳掉，比反复关灯稳。
        /// </summary>
        [HarmonyPatch(typeof(Body), "HandleVisuals")]
        internal static class ShellVisualsBlock
        {
            static bool Prefix(Body __instance)
            {
                try
                {
                    if (ReplayPump.IsActive && ReplayMode.IsShell(__instance)) return false;
                }
                catch { }
                return true;
            }
        }

        /// <summary>
        /// 假身不跑 `Body.HandleBody`：这一层是身体的模拟（体温、血压、饥饿、意识、疼痛…），
        /// 回放里假身根本不该参与模拟 —— 不跳过的话玩家面板上会看到它在"体温上升/掉血"，
        /// 甚至被喂食、摔伤。跳过之后它就是一个纯粹的位置锚点。
        /// </summary>
        [HarmonyPatch(typeof(Body), "HandleBody")]
        internal static class ShellBodyFreeze
        {
            static bool Prefix(Body __instance)
            {
                try
                {
                    // 自由漫游时**放行**：游戏的 noclip 靠 `Body.HandleBody` 从输入组件算出 `moveDir`，
                    // 挡住它 moveDir 就永远是 0，WASD 推不动假身。状态由 ResetShellState 每帧拉回默认。
                    if (ReplayPump.IsActive && ReplayMode.IsShell(__instance) && !ReplayMode.FreeWalk) return false;
                }
                catch { }
                return true;
            }
        }

        /// <summary>
        /// 视野（视线）半径跟随相机缩放。
        ///
        /// 原版 <c>PlayerCamera.HandleLineOfSight</c> 把射线长度写死成 50 格，而 <c>VisionMask</c>
        /// 再把每个命中点往外扩 <c>farDistance = 50</c> 连成一张黑色网格。默认视野（ortho 22.5，
        /// 半对角 ≈ 46 格）刚好被它盖住；相机一拉远，可见范围整圈越过这条线，屏幕上就出现
        /// 「以玩家为中心、跟屏幕一起走」的黑框——那不是区块、不是 UI，是视线网格。
        ///
        /// 这里在相机确实拉远时替原版跑同一套射线，只把距离换成按视野半对角算；
        /// 默认视野（want ≤ 55）仍然交还原版，并把 <c>farDistance</c> 还原成 50。
        /// </summary>
        [HarmonyPatch(typeof(PlayerCamera), "HandleLineOfSight")]
        internal static class VisionFollowZoom
        {
            /// <summary>原版写死的射线长度 / VisionMask 外扩距离。</summary>
            const float VanillaDistance = 50f;

            // 原版方法开头那段"声音炮警告"用的是私有字段，反射读写
            static readonly FieldInfo WarnTime = AccessTools.Field(typeof(PlayerCamera), "soundCannonWarnTime");
            static readonly FieldInfo WarnPos = AccessTools.Field(typeof(PlayerCamera), "soundCannonPos");
            static int _logs;

            static bool Prefix(PlayerCamera __instance)
            {
                try
                {
                    var cam = Camera.main;
                    var world = WorldGeneration.world;
                    if (cam == null || world == null || __instance == null) return true;
                    if (__instance.body == null || __instance.LOSHole == null) return true;
                    // 视线系统关着时原版还有"炮塔警告淡出"，整段交还原版
                    if (!WorldGeneration.lineOfSightEnabled) return true;

                    // 视野半对角 + 10% 余量：默认 22.5/16:9 ≈ 50.5（交还原版），拉到 45 ≈ 100
                    float halfDiag = cam.orthographicSize * Mathf.Sqrt(1f + cam.aspect * cam.aspect);
                    float want = Mathf.Clamp(halfDiag * 1.1f, VanillaDistance, 400f);

                    if (want <= VanillaDistance + 5f)
                    {
                        var vm0 = __instance.LOSHole.GetComponent<VisionMask>();
                        if (vm0 != null && !Mathf.Approximately(vm0.farDistance, VanillaDistance))
                            vm0.farDistance = VanillaDistance;
                        return true;
                    }

                    var vm = __instance.LOSHole.GetComponent<VisionMask>();
                    if (vm == null) return true;   // 没有 VisionMask 实例（回放里见过）→ 交还原版

                    SoundCannonWarn(__instance);

                    float res = Mathf.Max(8f, PlayerCamera.lineOfSightRes);
                    Vector2 origin = __instance.body.transform.position;
                    var list = new List<Vector2>();
                    for (int i = 0; i < (int)res; i++)
                    {
                        float f = (float)i / res * Mathf.PI * 2f;
                        Vector2 end = origin + new Vector2(Mathf.Cos(f), Mathf.Sin(f)) * want;
                        Vector2 hit = end;
                        Vector2 entry;
                        float dist;
                        if (world.Linecast(origin, end, out entry, out dist)) hit = entry;
                        if (list.Count > 0 && list[list.Count - 1] == hit) continue;
                        list.Add(hit);
                    }

                    vm.farDistance = want;
                    vm.UpdateMask(origin, list);

                    if (_logs++ < 6)
                        ReplayLog.Info("replay: 视野半径 " + want.ToString("0")
                            + "（ortho=" + cam.orthographicSize.ToString("0.0")
                            + " aspect=" + cam.aspect.ToString("0.00") + "，原版 " + VanillaDistance + "）");
                    return false;
                }
                catch { return true; }   // 出错就退回原版，别把视线系统搞死
            }

            /// <summary>原版方法开头那段"声音炮警告"（淡出 + 指方向），照抄，字段私有只能反射。</summary>
            static void SoundCannonWarn(PlayerCamera pc)
            {
                try
                {
                    float t = (WarnTime != null ? (float)WarnTime.GetValue(pc) : 0f) - Time.deltaTime;
                    if (WarnTime != null) WarnTime.SetValue(pc, t);
                    var sprite = pc.soundCannonWarn;
                    if (sprite == null) return;
                    if (t > 0f)
                    {
                        float r = t * 0.2f;
                        sprite.color = Color.Lerp(sprite.color,
                            new Color(1f, r, r, 0.3f + (1f - t * 0.2f) * 0.7f), Time.deltaTime * 8f);
                        Vector2 pos = WarnPos != null ? (Vector2)WarnPos.GetValue(pc) : Vector2.zero;
                        Vector2 dir = (pos - (Vector2)pc.body.transform.position).normalized;
                        sprite.transform.eulerAngles = new Vector3(0f, 0f, Vector2.SignedAngle(Vector2.down, dir));
                    }
                    else
                    {
                        sprite.color = Color.Lerp(sprite.color, Color.clear, Time.deltaTime * 8f);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// 诊断：LiteNetLib 断开连接时把真实原因写进我们的日志。
        /// 模组自己的 `OnPeerDisconnected` 只在 `log.l` 里打，很多时候看不到；
        /// 10 秒一掉正好等于 NetManager.DisconnectTimeout=10000，所以需要 Reason
        /// （Timeout / ConnectionFailed / RemoteConnectionClose）来判断是网络还是协议。
        /// </summary>
        [HarmonyPatch]
        internal static class PeerDisconnectLog
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.TransportLiteNetLib");
                if (t == null) return null;
                // 显式接口实现：元数据里叫 "INetEventListener.OnPeerDisconnected"，不能按短名找
                foreach (var m in AccessTools.GetDeclaredMethods(t))
                    if (m.Name.EndsWith("OnPeerDisconnected", StringComparison.Ordinal)) return m;
                return null;
            }
            static bool Prepare() => TargetMethod() != null;

            static void Postfix(object[] __args)
            {
                try
                {
                    var peer = __args != null && __args.Length > 0 ? __args[0] : null;
                    string id = "?";
                    try { id = (peer?.GetType().GetProperty("Id")?.GetValue(peer) ?? "?").ToString(); } catch { }

                    // DisconnectInfo 是个结构体，ToString() 不会显示字段，得逐个读
                    string reason = "?", sock = "?", extra = "-";
                    if (__args != null && __args.Length > 1 && __args[1] != null)
                    {
                        var t = __args[1].GetType();
                        try { reason = (t.GetField("Reason")?.GetValue(__args[1]) ?? "?").ToString(); } catch { }
                        try { sock = (t.GetField("SocketErrorCode")?.GetValue(__args[1]) ?? "?").ToString(); } catch { }
                        try
                        {
                            var ad = t.GetField("AdditionalData")?.GetValue(__args[1]);
                            if (ad != null) extra = (ad.GetType().GetProperty("RawData")?.GetValue(ad) as byte[])?.Length.ToString() ?? "0";
                        }
                        catch { }
                    }

                    ReplayLog.Warn("transport: 对端断开 peer=" + id + " reason=" + reason + " sock=" + sock + " extraLen=" + extra);
                }
                catch { }
            }
        }

        /// <summary>回放期间禁止游戏自己 ShutdownReset。</summary>
        [HarmonyPatch(typeof(Net), "ShutdownReset", new Type[0])]
        internal static class ShutdownGuard
        {
            static void Postfix() { ReplayPump.OnNetShutdown(); }
            static bool Prefix() => !ReplayPump.IsActive;
        }

            // ---- 方块改动：直接盯 WorldGeneration.SetBlock ----
        [HarmonyPatch(typeof(WorldGeneration), nameof(WorldGeneration.SetBlock), new[] { typeof(Vector2Int), typeof(ushort) })]
        internal static class BlockWatch
        {
            static void Prefix(Vector2Int pos, ushort block)
            {
                if (!(ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded)) return;
                if (!SharedMain.LocalWorldIsGenerated) return;
                ReplayRecorder.RecordBlock(pos.x, pos.y, block);
            }
        }

    // ---- 方块改动：抄 FlushChangedBlocks 的队列 ----
        [HarmonyPatch]
        internal static class BlockFlush
        {
            // 只解析一次：TypeByName 会全程序集扫描，放在每帧执行的补丁里是灾难
            static System.Collections.IList _list;

            static System.Collections.IList GetList()
            {
                if (_list != null) return _list;
                try
                {
                    var t = AccessTools.TypeByName("Together.WorldGeneration_SetBlock_MultiplayerPatch");
                    _list = t?.GetField("changedBlocks", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as System.Collections.IList;
                }
                catch { }
                return _list;
            }

            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.WorldGeneration_SetBlock_MultiplayerPatch");
                var m = t?.GetMethod("FlushChangedBlocks", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (m == null) ReplayLog.Error("patch: 找不到 FlushChangedBlocks");
                return m;
            }

            static void Prefix()
            {
                if (!(ReplayRecorder.IsRecording || ReplayRecorder.BootstrapNeeded)) return;
                try
                {
                    var list = GetList();
                    if (list != null && list.Count > 0) ReplayRecorder.RecordBlockChanges(list);
                }
                catch (Exception e) { ReplayLog.Warn("patch blockflush: " + e.Message); }
            }
        }

        /// <summary>POV 只读观看时屏蔽移动输入（轴 + 按住键 + 鼠标）。</summary>
        /// <summary>
        /// 回放期间屏蔽 mod 的游戏内 HUD 绘制。
        /// _GUI_DoGeneralMPGui 里会读 Multiplayer.rules（回放早期为 null → 每帧 NRE），
        /// 还会把 Spectator 相机跟随清成 null（导致观战视角被反复重置）。
        /// </summary>
        [HarmonyPatch]
        internal static class GuiBlock
        {
            static MethodBase TargetMethod()
            {
                var t = typeof(UIInGame);
                return t.GetMethod("_GUI_DoInGameUI", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                    ?? t.GetMethod("_GUI_DoMPUserInterface", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix() => !ReplayPump.IsActive;
        }

        /// <summary>
        /// 回放期间停用 MP mod 的粒子优化器（BodyViewParticles）。
        /// 它用"本地玩家所在区块"做裁剪，而回放里本地玩家是停在出生点的空壳，
        /// 会把录像里所有身体的粒子（血滴、水滴）全部 Stop 掉。
        /// </summary>
        [HarmonyPatch]
        internal static class BodyParticlesPatch
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.BodyViewParticles");
                return t?.GetMethod("Tick", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix() => !ReplayPump.IsActive;
        }

        /// <summary>
        /// 主机自己的攻击不会产生转播消息（排除列表里没有接收者），
        /// 所以这里直接在本地攻击成功时记一条挥爪事件，回放时用它播动画。
        /// </summary>
        [HarmonyPatch]
        internal static class AttackSwingRecord
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(Body), "Attack");

            static int _dbg;

            static bool Prepare() => TargetMethod() != null;

            /// <summary>
            /// 这次攻击实际生成的特效预制体名。只在刚抓到过（150ms 内）才认，
            /// 免得把上一次攻击、甚至旁边蜘蛛的 ClawAnim 张冠李戴过来。
            /// </summary>
            internal static string FreshFx()
            {
                if (string.IsNullOrEmpty(LastFx)) return null;
                if (LastFxTime < 0f) return null;
                if (Time.unscaledTime - LastFxTime > 0.15f) return null;
                return LastFx;
            }

            /// <summary>最近一次攻击用的特效预制体名（ClawAnim / 各种武器特效）。</summary>
            internal static int _fxLogs;
            internal static int _swingLogs;
            internal static string LastFx;
            internal static bool LastMelee;
            internal static float LastFxTime = -1f;

            static void Prefix(Body __instance, AttackInfo atk)
            {
                try
                {
                    var lp0 = ScavPlayer.LocalPlayer;
                    if (lp0 == null || lp0.body != __instance) return;
                    FxWindow.Open();
                    if (atk == null || atk.attackAnim == null) { LastFx = null; return; }
                    LastFx = atk.attackAnim.name;
                    LastFxTime = Time.unscaledTime;
                    LastMelee = atk.unarmed || atk.attackAnim.name == "ClawAnim";

                    // 记录"游戏想要的姿势"（gun=true 表示持枪/切割器类）
                    if (ReplayRecorder.IsRecording && lp0.body.armsAnimator != null)
                    {
                        try
                        {
                            bool g = lp0.body.armsAnimator.GetBool("gun");
                            float ang = lp0.body.armsAnimator.GetFloat("gunangle");
                            ReplayRecorder.Pose(g, ang, lp0.body.transform.position);
                        }
                        catch { }
                    }

                    if (_fxLogs < 5) { _fxLogs++; ReplayLog.Info("attack: 特效预制体 " + LastFx); }
                }
                catch { }
            }

            static void Postfix(Body __instance, bool __result)
            {
                // 只有真的挥出去了才记（Prefix 会被每帧调用，不能在那里记）
                if (__result && LastMelee && ReplayRecorder.IsRecording)
                {
                    try
                    {
                        var lp1 = ScavPlayer.LocalPlayer;
                        if (lp1 != null && lp1.body == __instance && lp1.body != null)
                        {
                            var held1 = lp1.body.GetItem(lp1.body.handSlot);
                            if (_swingLogs < 8)
                            {
                                _swingLogs++;
                                ReplayLog.Info("swingdbg: handSlot=" + lp1.body.handSlot
                                    + " item=" + (held1 == null ? "null" : held1.name)
                                    + " gun=" + (held1 != null && held1.GetComponent<GunScript>() != null));
                            }
                            if (held1 == null || held1.GetComponent<GunScript>() == null)
                                ReplayRecorder.SwingLocal(LastFx);
                        }
                    }
                    catch { }
                }

                if (_dbg < 3)
                {
                    _dbg++;
                    string who = "?";
                    try { var l = ScavPlayer.LocalPlayer; who = (l == null ? "null" : (l.body == __instance ? "local" : "other")); } catch { }
                    ReplayLog.Info("attack: Postfix 触发 result=" + __result + " who=" + who + " rec=" + ReplayRecorder.IsRecording);
                }

                if (!__result || !ReplayRecorder.IsRecording) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body != __instance) return;

                    // 反查 clientId（ScavPlayer.Id 在不同版本里名字不同，走字典更稳）
                    byte id = 0;
                    bool found = false;
                    foreach (var kv in ScavPlayer.ClientIdToPlayerDict)
                    {
                        if (kv.Value != lp) continue;
                        id = (byte)kv.Key;
                        found = true;
                        break;
                    }
                    if (!found) return;          // 主机的 clientId 可能就是 0，不能用 0 判断失败
                    // 这里以前不带特效名：徒手走 SwingLocal 还能带上 ClawAnim，
                    // 但"持械（非枪）"直接掉下来，录出来全是无名挥击 → 回放只剩手臂动画、没有特效。
                    ReplayRecorder.Swing(id, FreshFx());
                }
                catch { }
            }
        }

        /// <summary>诊断：攻击窗口内记录本地玩家身上的动画状态名与粒子系统名，用来找枪械的开闭膛动画/特效。</summary>
        [HarmonyPatch]
        internal static class FxProbe
        {
            static int _animLogs, _partLogs;
            static readonly List<int> _recentPsId = new List<int>();
            static readonly List<float> _recentPsAt = new List<float>();

            static IEnumerable<MethodBase> TargetMethods()
            {
                var a = AccessTools.Method(typeof(UnityEngine.Animator), "Play", new[] { typeof(string), typeof(int), typeof(float) });
                if (a != null) yield return a;

                // 粒子的 Play 有多个重载（Play() / Play(bool) / Play(bool,bool)…），
                // 之前只挂了无参版，凡是调用 Play(withChildren) 的效果（血、碎屑、对象池）全都漏录。
                foreach (var m in typeof(UnityEngine.ParticleSystem).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    if (m.Name != "Play" || m.IsGenericMethodDefinition) continue;
                    yield return m;
                }
            }

            static bool Prepare()
            {
                foreach (var m in TargetMethods()) if (m != null) return true;
                return false;
            }

            static void Postfix(object __instance, MethodBase __originalMethod, object[] __args)
            {
                try
                {
                    bool inAttackWindow = Time.unscaledTime <= FxWindow.Until;

                    if (__originalMethod.DeclaringType == typeof(UnityEngine.Animator))
                    {
                        if (!inAttackWindow) return;
                        if (!ReplayPlugin.Diagnostics) return;
                        if (_animLogs >= 20 || __args == null || __args.Length == 0) return;
                        string state = __args[0] as string;
                        if (string.IsNullOrEmpty(state)) return;
                        var lp = ScavPlayer.LocalPlayer;
                        if (lp == null || lp.body == null || lp.body.armsAnimator != (Animator)__instance) return;
                        _animLogs++;
                        ReplayLog.Info("fxprobe: 本地玩家动画 " + state);
                    }
                    else if (__originalMethod.DeclaringType == typeof(UnityEngine.ParticleSystem))
                    {
                        var ps = __instance as UnityEngine.ParticleSystem;
                        if (ps == null || ps.gameObject == null) return;
                        var lp2 = ScavPlayer.LocalPlayer;
                        if (lp2 == null || lp2.body == null) return;
                        float d = Vector3.Distance(ps.transform.position, lp2.body.transform.position);
                        // 粒子没有实体同步兜底，范围放宽到 60m（守卫/怪离玩家常常二三十米）
                        if (d > 60f) return;

                        if (ReplayPlugin.Diagnostics && _partLogs < 20) { _partLogs++; ReplayLog.Info("fxprobe: 附近粒子 " + ps.gameObject.name + " d=" + d.ToString("0.0")); }
                        if (!ReplayRecorder.IsRecording) return;

                        // 循环粒子（WallDust / TeslaMini 这类常驻效果）每次 Play 都记会刷爆录像，
                        // 而且它们本来就在场景里持续播放，回放端不需要重建。
                        try { if (ps.main.loop) return; } catch { }

                        // 同一个粒子对象 0.2s 内只记一次（Play 可能会被多帧/多路径调用）
                        int pid = ps.GetInstanceID();
                        float nowP = Time.unscaledTime;
                        // 精度优先：只挡"同一帧被多条路径重复调用"（50ms 内），
                        // 连发武器 0.1s 一发也必须各记一条，不能抽稀。
                        for (int pi2 = 0; pi2 < _recentPsId.Count; pi2++)
                            if (_recentPsId[pi2] == pid && nowP - _recentPsAt[pi2] < 0.05f) return;
                        _recentPsId.Add(pid); _recentPsAt.Add(nowP);
                        if (_recentPsId.Count > 64) { _recentPsId.RemoveAt(0); _recentPsAt.RemoveAt(0); }

                        ReplayRecorder.Fx(ps.gameObject.name, ps.transform.position);
                    }
                }
                catch { }
            }
        }

        /// <summary>诊断：玩家附近 LineRenderer 被设置端点 = 可能在画弹道/光束。</summary>
        [HarmonyPatch]
        internal static class LineFxProbe
        {
            static int _logs;

            static MethodBase TargetMethod()
            {
                try { return AccessTools.Method(typeof(UnityEngine.LineRenderer), "SetPosition", new[] { typeof(int), typeof(Vector3) }); }
                catch { return null; }
            }

            static bool Prepare() => TargetMethod() != null;

            static void Postfix(UnityEngine.LineRenderer __instance)
            {
                try
                {
                    if (_logs >= 15) return;
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null || __instance == null) return;
                    float d = Vector3.Distance(__instance.transform.position, lp.body.transform.position);
                    if (d > 30f) return;
                    _logs++;
                    ReplayLog.Info("lineprobe: " + __instance.gameObject.name + " d=" + d.ToString("0.0")
                        + " enabled=" + __instance.enabled + " pos=" + __instance.transform.position.ToString("0.0"));
                }
                catch { }
            }
        }

        [HarmonyPatch]
        internal static class LineSetPositionsProbe
        {
            static int _logs;
            static MethodBase TargetMethod()
            {
                try { return AccessTools.Method(typeof(UnityEngine.LineRenderer), "SetPositions", new[] { typeof(Vector3[]) }); }
                catch { return null; }
            }
            static bool Prepare() => TargetMethod() != null;
            static void Postfix(UnityEngine.LineRenderer __instance)
            {
                if (_logs >= 10 || __instance == null) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null) return;
                    if (Vector3.Distance(__instance.transform.position, lp.body.transform.position) > 30f) return;
                    _logs++;
                    ReplayLog.Info("lineprobe2: " + __instance.gameObject.name + " enabled=" + __instance.enabled);
                }
                catch { }
            }
        }

        [HarmonyPatch]
        internal static class SpriteEnableProbe
        {
            static int _logs;
            static MethodBase TargetMethod()
            {
                try { return AccessTools.PropertySetter(typeof(UnityEngine.SpriteRenderer), "enabled"); }
                catch { return null; }
            }
            static bool Prepare() => TargetMethod() != null;
            static void Postfix(UnityEngine.SpriteRenderer __instance, bool value)
            {
                if (!value || _logs >= 12 || __instance == null) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null) return;
                    if (Vector3.Distance(__instance.transform.position, lp.body.transform.position) > 20f) return;
                    _logs++;
                    var sp = __instance.sprite != null ? __instance.sprite.name : "(null)";
                    ReplayLog.Info("spriteprobe: " + __instance.gameObject.name + " sprite=" + sp);
                }
                catch { }
            }
        }

        /// <summary>
        /// 模组每次重建广播列表都会 Clear() 再填真实玩家，我们注入的假客户端会被冲掉，
        /// 导致"除主机外所有客户端"的消息（守卫姿势、台词转播、聊天、音效…）根本发不出来。
        /// 在重建方法后立刻补回假 id。
        /// </summary>
        [HarmonyPatch]
        internal static class SpecialPlayerListPatch
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.ServerMain");
                return t?.GetMethod("_UpdateSpecialPlayerLists",
                    BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }

            static bool Prepare() => TargetMethod() != null && ReplayPlugin.InjectFakeClient;

            static void Postfix()
            {
                if (!ReplayPlugin.InjectFakeClient) return;
                if (!ReplayRecorder.IsRecording && !ReplayRecorder.BootstrapNeeded) return;
                try { ReplayBridge.EnsureFakeClient(ReplayPlugin.FakeClientId); } catch { }
            }
        }

        /// <summary>
        /// 录制血迹生成。血迹是独立 Instantiate 的贴花（HumanBlood / blockbloodhuman / wallbloodhuman），
        /// 空手、近战、枪击、爆炸都会走这条，所以单独记事件。
        ///
        /// 注意：Unity 的 Instantiate 多个重载之间会互相转发，挂全部重载时同一次生成
        /// 会触发 2~3 次回调，但每次拿到的 __result 是同一个对象，
        /// 所以按实例 id 去重即可——霰弹枪同帧生成的多发弹丸是不同对象，不会被误合并。
        /// </summary>
        [HarmonyPatch]
        internal static class BloodSpawnRecord
        {
            static readonly List<int> _ids = new List<int>();
            static readonly List<float> _at = new List<float>();

            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var m in typeof(UnityEngine.Object).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (m.Name != "Instantiate" || m.IsGenericMethodDefinition) continue;
                    yield return m;
                }
            }

            static bool Prepare()
            {
                foreach (var _ in TargetMethods()) return true;
                return false;
            }

            static void Postfix(UnityEngine.Object __result)
            {
                try
                {
                    if (!ReplayRecorder.IsRecording || __result == null) return;
                    string n = __result.name;
                    if (string.IsNullOrEmpty(n)) return;
                    if (n.IndexOf("blood", System.StringComparison.OrdinalIgnoreCase) < 0) return;

                    string baseName = n.Replace(" (Clone)", "").Replace("(Clone)", "").Trim();
                    Vector2 p;
                    if (__result is GameObject bgo) p = bgo.transform.position;
                    else if (__result is Component bco) p = bco.transform.position;
                    else return;
                    int objId = __result.GetInstanceID();
                    float now = Time.unscaledTime;

                    for (int i = 0; i < _ids.Count; i++)
                    {
                        if (now - _at[i] > 1f) continue;
                        if (_ids[i] == objId) return;      // 同一次生成被多个重载重复回调
                    }

                    _ids.Add(objId); _at.Add(now);
                    if (_ids.Count > 128) { _ids.RemoveAt(0); _at.RemoveAt(0); }

                    ReplayRecorder.Blood(p, baseName);
                }
                catch { }
            }
        }


        /// <summary>
        /// 相机云台（假身）不吃左键攻击：只拦假身自己，不拦输入——
        /// 鼠标点击照常给 UI / 交互用，真实身体也不受影响。
        /// </summary>
        [HarmonyPatch]
        internal static class ShellNoAttack
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var a = AccessTools.Method(typeof(Body), "Attack",
                    new[] { typeof(AttackInfo), typeof(int) });
                if (a != null) yield return a;
                var u = AccessTools.Method(typeof(Body), "UseItemInHand");
                if (u != null) yield return u;
                var d = AccessTools.Method(typeof(Body), "DoUnarmedAttack");
                if (d != null) yield return d;
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static bool Prefix(Body __instance)
            {
                return !ReplayMode.IsShellBody(__instance);
            }
        }


        /// <summary>假身（相机云台）不许说话：Talker.Talk 的所有重载直接跳过。</summary>
        [HarmonyPatch]
        internal static class ShellNoTalk
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var m in typeof(Talker).GetMethods(
                             System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                             | System.Reflection.BindingFlags.NonPublic))
                {
                    if (m.Name == "Talk") yield return m;
                }
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static bool Prefix(Talker __instance)
            {
                try { return !ReplayMode.IsShellBody(__instance != null ? __instance.body : null); }
                catch { return true; }
            }
        }


        /// <summary>诊断：回放里身体出生/站立时，它身上 SpriteRenderer 的开/关数量。</summary>
        [HarmonyPatch(typeof(Body), "Start")]
        internal static class BodySpawnRenderProbe
        {
            static void Postfix(Body __instance)
            {
                try
                {
                    if (!ReplayPump.IsActive || __instance == null) return;
                    int tot = 0, on = 0, nul = 0;
                    foreach (var sr in __instance.GetComponentsInChildren<SpriteRenderer>(true))
                    {
                        if (sr == null) continue;
                        tot++;
                        if (sr.enabled) on++;
                        if (sr.sprite == null) nul++;
                    }
                    string nm = "?";
                    try { nm = ScavPlayer.BodyToPlayerDict != null && __instance != null ? __instance.name : nm; } catch { }
                    ReplayLog.Info("replay: 身体出生渲染 " + nm + "#" + __instance.GetInstanceID()
                        + " ct=" + __instance.charType + " 渲染器=" + tot + " 开=" + on + " 空sprite=" + nul);
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(Body), "Stand")]
        internal static class BodyStandRenderProbe
        {
            static void Postfix(Body __instance)
            {
                try
                {
                    if (!ReplayPump.IsActive || __instance == null) return;
                    int tot = 0, on = 0;
                    foreach (var sr in __instance.GetComponentsInChildren<SpriteRenderer>(true))
                    {
                        if (sr == null) continue;
                        tot++;
                        if (sr.enabled) on++;
                    }
                    ReplayLog.Info("replay: 身体站立后渲染 " + __instance.name + "#" + __instance.GetInstanceID()
                        + " 渲染器=" + tot + " 开=" + on);
                }
                catch { }
            }
        }


        /// <summary>诊断：谁在强制 GC.Collect（回调堆栈打出来，限频 5 秒一条）。</summary>
        [HarmonyPatch]
        internal static class GcCollectProbe
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var a = AccessTools.Method(typeof(System.GC), "Collect", new Type[0]);
                if (a != null) yield return a;
                var b = AccessTools.Method(typeof(System.GC), "Collect", new[] { typeof(int) });
                if (b != null) yield return b;
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static float _next;

            static void Prefix()
            {
                try
                {
                    if (Time.unscaledTime < _next) return;
                    _next = Time.unscaledTime + 5f;
                    var st = new System.Diagnostics.StackTrace(2, false);
                    var sb = new System.Text.StringBuilder("gc: 强制 GC.Collect 来源");
                    int n = 0;
                    for (int i = 0; i < st.FrameCount && n < 6; i++)
                    {
                        var m = st.GetFrame(i)?.GetMethod();
                        if (m == null) continue;
                        sb.Append(" <- ").Append(m.DeclaringType != null ? m.DeclaringType.Name : "?").Append('.').Append(m.Name);
                        n++;
                    }
                    ReplayLog.Warn(sb.ToString());
                }
                catch { }
            }
        }


        /// <summary>诊断：统计每帧所有 Body.Update 的总耗时（卡顿时看是不是“实体洪流”）。</summary>
        [HarmonyPatch(typeof(Body), "Update")]
        internal static class BodyUpdateTimer
        {
            internal static double SumMs;
            internal static int Count;
            static double _t0;

            [HarmonyPrefix]
            static void Prefix() { _t0 = Time.realtimeSinceStartup; }

            [HarmonyPostfix]
            static void Postfix()
            {
                SumMs += (Time.realtimeSinceStartup - _t0) * 1000.0;
                Count++;
            }
        }


        /// <summary>诊断：按类名统计 Update 耗时（二分排查卡顿用，卡顿时打印耗时最高的几类）。</summary>
        [HarmonyPatch]
        internal static class GameUpdateTimer
        {
            internal static readonly System.Collections.Generic.Dictionary<string, double> Ms =
                new System.Collections.Generic.Dictionary<string, double>(StringComparer.Ordinal);
            internal static readonly System.Collections.Generic.Dictionary<string, int> Cnt =
                new System.Collections.Generic.Dictionary<string, int>(StringComparer.Ordinal);
            internal static readonly System.Collections.Generic.Dictionary<string, double> Max =
                new System.Collections.Generic.Dictionary<string, double>(StringComparer.Ordinal);

            static readonly System.Collections.Generic.List<double> _stack = new System.Collections.Generic.List<double>();

            static readonly string[] Names =
            {
                "GuardScript", "TurretScript", "BuildingEntity", "Item", "Limb", "PlayerCamera",
                "WorldGeneration", "ScavPlayer", "NetBody", "MoodleManager", "CrystalBehaviour",
                "LightItem", "MusicManager", "ParticleSystem", "GuardHost", "Talker", "TraderScript",
            };

            static IEnumerable<MethodBase> TargetMethods()
            {
                // 全量：Assembly-CSharp 里所有自己声明 Update() 的类（排除本插件）
                // 不止 Assembly-CSharp：模组插件本身也是 MonoBehaviour（BepInEx BaseUnityPlugin），
                // 它们的 Update 在另一个程序集里，之前没被计时。
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int ai = 0; ai < asms.Length; ai++)
                {
                    var asm = asms[ai];
                    if (asm == null) continue;
                    var an = asm.GetName().Name ?? "";
                    if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib")
                        || an.StartsWith("netstandard") || an.StartsWith("Mono.") || an.StartsWith("0Harmony")) continue;
                    Type[] types = null;
                    try { types = asm.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException rtle)
                    {
                        // 模组程序集可能有依赖缺失的类型：GetTypes 整体抛异常时，用能加载的那部分
                        types = rtle.Types;
                    }
                    catch { continue; }
                    for (int i = 0; i < types.Length; i++)
                    {
                        var t = types[i];
                        if (t == null || !t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
                        var ns = t.Namespace ?? "";
                        if (ns.StartsWith("Together.Replay", StringComparison.Ordinal)) continue;
                        if (t.Name.StartsWith("<")) continue;
                        MethodInfo m = null;
                        try
                        {
                            m = t.GetMethod("Update",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                                | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly,
                                null, Type.EmptyTypes, null);
                        }
                        catch { }
                        if (m == null || m.ReturnType != typeof(void)) continue;
                        yield return m;
                    }
                }
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static void Prefix()
            {
                try { _stack.Add(Time.realtimeSinceStartup); } catch { }
            }

            static void Postfix(MethodBase __originalMethod)
            {
                try
                {
                    if (_stack.Count == 0) return;
                    double t0 = _stack[_stack.Count - 1];
                    _stack.RemoveAt(_stack.Count - 1);
                    string key = __originalMethod != null && __originalMethod.DeclaringType != null
                        ? __originalMethod.DeclaringType.Name : "?";
                    double ms = (Time.realtimeSinceStartup - t0) * 1000.0;
                    double cur; Ms.TryGetValue(key, out cur); Ms[key] = cur + ms;
                    int c; Cnt.TryGetValue(key, out c); Cnt[key] = c + 1;
                    double mx; Max.TryGetValue(key, out mx); if (ms > mx) Max[key] = ms;
                }
                catch { }
            }

            internal static string Report()
            {
                try
                {
                    var list = new System.Collections.Generic.List<string>(Max.Keys);
                    list.Sort((a, b) => { double x, y; Max.TryGetValue(a, out x); Max.TryGetValue(b, out y); return y.CompareTo(x); });
                    var sb = new System.Text.StringBuilder("updMax:");
                    int n = 0;
                    foreach (var k in list)
                    {
                        if (n++ >= 5) break;
                        double mx; Max.TryGetValue(k, out mx);
                        int c; Cnt.TryGetValue(k, out c);
                        double sum; Ms.TryGetValue(k, out sum);
                        sb.Append(' ').Append(k).Append("=max").Append(mx.ToString("0.0")).Append("ms/sum")
                          .Append(sum.ToString("0.0")).Append("ms/").Append(c).Append('次');
                    }
                    Ms.Clear(); Cnt.Clear(); Max.Clear();
                    return sb.ToString();
                }
                catch { return "upd:?"; }
            }
        }


        /// <summary>调试：回放期间跳过液体模拟/渲染（验证 2 秒卡顿是否来自液体）。</summary>
        [HarmonyPatch]
        internal static class FluidSkipProbe
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var t = typeof(FluidManager);
                var u = AccessTools.Method(t, "Update");
                if (u != null) yield return u;
                var f = AccessTools.Method(t, "FixedUpdate");
                if (f != null) yield return f;
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static bool Prefix()
            {
                return !(ReplayPlugin.DisableFluidInReplay && ReplayPump.IsActive);
            }
        }

        /// <summary>调试：回放期间跳过 ChunkScript 的 Update（验证 2 秒卡顿是否来自瓦片/区块）。</summary>
        [HarmonyPatch]
        internal static class ChunkScriptSkipProbe
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(ChunkScript), "Update");

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix()
            {
                return !(ReplayPlugin.DisableChunkScriptInReplay && ReplayPump.IsActive);
            }
        }


        /// <summary>调试：回放期让模组的“远程布娃娃”补丁失效（强制走原版 FixedUpdate）。</summary>
        [HarmonyPatch]
        internal static class ModRemoteRagdollOff
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.Body_FixedUpdate_RemoteRagdoll");
                return t == null ? null : AccessTools.Method(t, "Prefix");
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix(ref bool __result)
            {
                if (ReplayPlugin.DisableModRemoteRagdoll && ReplayPump.IsActive)
                {
                    __result = true;   // 让原版 FixedUpdate 正常跑
                    return false;      // 跳过模组那段
                }
                return true;
            }
        }


        /// <summary>诊断：模组 Net.DoUpdate（含 Transport.Update 与 LES 更新）单次超过 30ms 时记一条。</summary>
        [HarmonyPatch]
        internal static class ModNetUpdateTimer
        {
            internal static double TransportMs, LesMs, ServerMs, FlushMs;
            static bool __skip => ReplayPlugin.SkipNetDoUpdate && ReplayPump.IsActive;

            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.Net");
                return t == null ? null : AccessTools.Method(t, "DoUpdate");
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix(out double __state)
            {
                __state = Time.realtimeSinceStartup;
                if (ReplayPlugin.SkipNetAfterSec > 0f && ReplayPump.IsActive
                    && ReplayPump.PositionMs >= (uint)(ReplayPlugin.SkipNetAfterSec * 1000f))
                {
                    if (!__cutLogged)
                    {
                        __cutLogged = true;
                        ReplayLog.Warn("net: 已在回放 t=" + ReplayPlugin.SkipNetAfterSec + "s 掐断 Net.DoUpdate");
                    }
                    return false;
                }
                return !__skip;
            }

            static bool __cutLogged;

            static void Postfix(double __state)
            {
                try
                {
                    double ms = (Time.realtimeSinceStartup - __state) * 1000.0;
                    if (ms > 30.0)
                    {
                        ReplayLog.Warn("net: DoUpdate=" + ms.ToString("0.0") + "ms"
                            + " transport=" + TransportMs.ToString("0.0")
                            + " les=" + LesMs.ToString("0.0")
                            + " server=" + ServerMs.ToString("0.0"));
                    }
                    TransportMs = LesMs = ServerMs = 0;
                }
                catch { }
            }
        }

        /// <summary>诊断：模组 2 秒一次的 ScavMultiplayer.Update2s 耗时。</summary>
        [HarmonyPatch]
        internal static class ModUpdate2sTimer
        {
            static MethodBase TargetMethod()
            {
                // 5.5.6 里这个 partial class 的名字是 Together.Multiplayer（旧版曾叫 ScavMultiplayer）
                var t = AccessTools.TypeByName("Together.Multiplayer") ?? AccessTools.TypeByName("Together.ScavMultiplayer");
                return t == null ? null : AccessTools.Method(t, "Update2s");
            }

            static bool Prepare() => TargetMethod() != null;

            static void Prefix(out double __state) { __state = Time.realtimeSinceStartup; }

            static void Postfix(double __state)
            {
                try
                {
                    double ms = (Time.realtimeSinceStartup - __state) * 1000.0;
                    if (ms > 5.0) ReplayLog.Warn("net: Update2s " + ms.ToString("0.0") + "ms");
                }
                catch { }
            }
        }


        /// <summary>诊断：把 Net.DoUpdate 拆开——传输层 vs LES 客户端管理器，各自超过 20ms 记一条。</summary>
        [HarmonyPatch]
        internal static class NetSubStepTimer
        {
            static readonly string[] Names =
            {
                "Together.TransportLiteNetLib", "Together.TransportSteamworks",
                "LiteEntitySystem.ClientEntityManager",
            };

            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in Names)
                {
                    Type t = null;
                    try { t = AccessTools.TypeByName(n); } catch { }
                    if (t == null) continue;
                    MethodBase m = null;
                    try { m = AccessTools.Method(t, "Update", new Type[0]); } catch { }
                    if (m != null) yield return m;
                    // 显式接口实现（TransportLiteNetLib 是 "NetTransportBase.Update"），
                    // 以及 Steam 的 UpdateOneSecond
                    MethodInfo[] all = null;
                    try { all = t.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly); } catch { }
                    if (all != null)
                    {
                        foreach (var mm in all)
                        {
                            if (mm == null || mm.GetParameters().Length != 0) continue;
                            if (mm.Name == "Update" || mm.Name.EndsWith(".Update") || mm.Name == "UpdateOneSecond")
                                yield return mm;
                        }
                    }
                }
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static bool Prefix(MethodBase __originalMethod, out double __state)
            {
                __state = Time.realtimeSinceStartup;
                if (ReplayPlugin.SkipLesClientUpdate && ReplayPump.IsActive
                    && __originalMethod != null && __originalMethod.DeclaringType != null
                    && __originalMethod.DeclaringType.Name == "ClientEntityManager")
                    return false;
                return true;
            }

            static void Postfix(MethodBase __originalMethod, double __state)
            {
                try
                {
                    double ms = (Time.realtimeSinceStartup - __state) * 1000.0;
                    string n = __originalMethod != null && __originalMethod.DeclaringType != null
                        ? __originalMethod.DeclaringType.Name : "?";
                    if (n == "ClientEntityManager") ModNetUpdateTimer.LesMs = ms;
                    else ModNetUpdateTimer.ServerMs = ms;
                }
                catch { }
            }
        }


        // 2026-12-01 晚：回放期禁用世界悬浮提示的补丁已撤（用户要求恢复功能）。
        // 代价是第一次弹出提示时 GlobalDark 会重排一次 TMP 扭曲文本（单帧 ~96ms），属一次性开销。

        /// <summary>诊断：录制期间都实例化了哪些预制体（找守卫血效的名字）。</summary>
        [HarmonyPatch]
        internal static class InstantiateNameProbe
        {
            static readonly HashSet<string> _seen = new HashSet<string>();

            /// <summary>所有 Instantiate 重载（prefab / prefab+pos / prefab+pos+rot / parent…）。</summary>
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var m in typeof(UnityEngine.Object).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (m.Name != "Instantiate" || m.IsGenericMethodDefinition) continue;
                    yield return m;
                }
            }

            static bool Prepare()
            {
                foreach (var _ in TargetMethods()) return true;
                return false;
            }

            static void Postfix(UnityEngine.Object __result)
            {
                try
                {
                    if (!ReplayRecorder.IsRecording || __result == null) return;
                    if (_seen.Count >= 60) return;
                    string n = __result.name;
                    if (string.IsNullOrEmpty(n)) return;
                    if (_seen.Add(n)) ReplayLog.Info("inst: " + n);
                }
                catch { }
            }
        }

        /// <summary>诊断：守卫的姿势同步到底有没有被发出来（AfterSim → Publish）。</summary>
        [HarmonyPatch]
        internal static class GuardPublishProbePatch
        {
            static int _logs;
            static int _after;

            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.GuardHost");
                return t == null ? null : AccessTools.Method(t, "Publish");
            }

            static bool Prepare() => TargetMethod() != null;

            static void Postfix(object[] __args)
            {
                if (_logs++ >= 8) return;
                bool hasSync = false;
                try
                {
                    var go = __args != null && __args.Length > 0 && __args[0] is Component c ? c.gameObject : null;
                    if (go != null)
                    {
                        var reg = AccessTools.TypeByName("Together.NetObjectRegistry");
                        var mi = reg == null ? null : AccessTools.Method(reg, "TryGetSyncInfo");
                        if (mi != null)
                        {
                            var callArgs = new object[] { go, null };
                            hasSync = (bool)mi.Invoke(null, callArgs);
                        }
                    }
                }
                catch { }
                ReplayLog.Info("guardpub: Publish 被调用 rec=" + ReplayRecorder.IsRecording
                    + " recipients=" + Recipients() + " syncInfo=" + hasSync);
            }

            internal static int Recipients()
            {
                try
                {
                    var sm = AccessTools.TypeByName("Together.ServerMain");
                    var p = sm?.GetProperty("AllClientIdsExceptHost",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    var list = p?.GetValue(null) as System.Collections.IList;
                    if (list != null) return list.Count;
                }
                catch { }
                return -1;
            }

            /// <summary>AfterSim 有没有在跑（Publish 的上一层）。</summary>
            [HarmonyPatch]
            internal static class AfterSimProbe
            {
                static MethodBase TargetMethod()
                {
                    var t = AccessTools.TypeByName("Together.GuardHost");
                    return t == null ? null : AccessTools.Method(t, "AfterSim");
                }

                static bool Prepare() => TargetMethod() != null;

                static void Postfix()
                {
                    if (_after++ >= 4) return;
                    ReplayLog.Info("guardpub: AfterSim 被调用 rec=" + ReplayRecorder.IsRecording + " recipients=" + Recipients());
                }
            }
        }

        /// <summary>诊断：谁在什么时候说了什么（判断台词有没有被录进去）。</summary>
        [HarmonyPatch]
        internal static class TalkProbePatch
        {
            static int _logs;

            /// <summary>所有"要说话"的入口都挂：Talk / TalkDelayed / PromptTalk / PromptTraderResponse / SayWakeUp。</summary>
            static IEnumerable<MethodBase> TargetMethods()
            {
                var list = new List<MethodBase>();
                try
                {
                    foreach (var m in AccessTools.GetDeclaredMethods(typeof(Talker)))
                    {
                        string n = m.Name;
                        if (n == "Talk" || n == "TalkDelayed" || n == "PromptTalk"
                            || n == "PromptTraderResponse" || n == "SayWakeUp" || n == "TalkGlass")
                            list.Add(m);
                    }
                }
                catch { }
                return list;
            }

            static bool Prepare()
            {
                foreach (var _ in TargetMethods()) return true;
                return false;
            }

            static void Postfix(MethodBase __originalMethod, object[] __args)
            {
                if (_logs >= 12) return;
                _logs++;
                string txt = "";
                if (__args != null)
                    foreach (var a in __args)
                        if (a is string s) { txt = s; break; }
                if (txt.Length > 36) txt = txt.Substring(0, 36);
                ReplayLog.Info("talk: rec=" + ReplayRecorder.IsRecording + " rep=" + ReplayPump.IsActive
                    + " " + __originalMethod.Name + " text=" + txt);
            }
        }

        /// <summary>录制：战斗音乐（蜘蛛进入战斗时播放）。</summary>
        [HarmonyPatch]
        internal static class ThreatMusicRecord
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(SpiderHandler), "PlayThreatMusic");
            static bool Prepare() => TargetMethod() != null;

            static void Postfix(SpiderHandler __instance)
            {
                if (!ReplayRecorder.IsRecording || __instance == null) return;
                try { ReplayRecorder.ThreatMusic((Vector2)__instance.transform.position, __instance.droneToPlay); } catch { }
            }
        }

        /// <summary>录制：播放背景音乐。</summary>
        [HarmonyPatch]
        internal static class MusicPlayRecord
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(MusicManager), "PlaySong", new[] { typeof(AudioClip) });
            static bool Prepare() => TargetMethod() != null;

            static void Postfix(AudioClip __0)
            {
                if (!ReplayRecorder.IsRecording || __0 == null) return;
                try { ReplayRecorder.Music(__0.name); } catch { }
            }
        }



        /// <summary>录制：停歌 / 停 drone（`ElderThornbackBehaviour.OnDestroy` 那种"成就音效掐掉所有音乐"）。</summary>
        [HarmonyPatch]
        internal static class MusicControlRecord
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var stop = AccessTools.Method(typeof(MusicManager), "StopSong");
                if (stop != null) yield return stop;
                var drone = AccessTools.Method(typeof(MusicManager), "StopDrone", new[] { typeof(int) });
                if (drone != null) yield return drone;
                var startDrone = AccessTools.Method(typeof(MusicManager), "StartDrone", new[] { typeof(int) });
                if (startDrone != null) yield return startDrone;
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static void Postfix(MethodBase __originalMethod, object[] __args)
            {
                if (!ReplayRecorder.IsRecording || __originalMethod == null) return;
                try
                {
                    if (__originalMethod.Name == "StopSong") { ReplayRecorder.MusicStop(); return; }
                    if (__originalMethod.Name == "StopDrone" && __args != null && __args.Length > 0 && __args[0] is int idx)
                        ReplayRecorder.DroneStop(idx);
                    else if (__originalMethod.Name == "StartDrone" && __args != null && __args.Length > 0 && __args[0] is int idx2)
                        ReplayRecorder.DroneStart(idx2);
                }
                catch { }
            }
        }

        /// <summary>录制：守卫近战（含 tesla 电击特效）。协程挂不住，所以只记开始位置，回放端重播同一段。</summary>
        [HarmonyPatch]
        internal static class GuardMeleeRecord
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(GuardScript), "MeleeAttack");
            static bool Prepare() => TargetMethod() != null;

            static void Postfix(GuardScript __instance)
            {
                if (!ReplayRecorder.IsRecording || __instance == null) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    var pos = (Vector2)__instance.transform.position;
                    if (lp != null && lp.body != null
                        && Vector2.Distance(pos, lp.body.transform.position) > 60f) return;
                    int theme = 0;
                    try { if (PlayerCamera.main != null) theme = PlayerCamera.main.currentThreatTheme; } catch { }
                    ReplayRecorder.GuardMelee(pos, theme);
                }
                catch { }
            }
        }

        /// <summary>诊断：怪物死亡时记下它播的动画。</summary>
        [HarmonyPatch]
        internal static class GuardDeathProbePatch
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(GuardScript), "Die");
            static bool Prepare() => TargetMethod() != null;

            static void Prefix(GuardScript __instance) => ReplayDeathProbe.NoteDeath(__instance);
        }

        /// <summary>
        /// 玩偶的吱吱声有两个来源，必须分开对待：
        ///
        ///   ① `PlushScript.OnCollisionEnter2D` → `Squeak()`   ← 本地物理，回放端自己会响，**不录**
        ///   ② `Item.SetupItems` 里注册的"使用"委托 → `Squeak()` ← 玩家操作，回放里没人按，**必须录**
        ///
        /// 所以标记只打在 ①（碰撞）上，不能打在 `Squeak` 本身——否则玩家捏玩偶那一声就丢了。
        /// </summary>
        [HarmonyPatch]
        internal static class PlushSqueakFilter
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(PlushScript), "OnCollisionEnter2D");
            static bool Prepare() => TargetMethod() != null;

            static void Prefix() { SoundRecordPatch.InLocalPhysicsSound = true; }
            static void Postfix() { SoundRecordPatch.InLocalPhysicsSound = false; }
        }

        /// <summary>录制：游戏播的每个音效都记一条（名字 + 位置），回放时重播。</summary>
        [HarmonyPatch]
        internal static class SoundRecordPatch
        {
            static MethodBase TargetMethod()
            {
                foreach (var m in typeof(Sound).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    var ps = m.GetParameters();
                    if (m.Name != "Play" || ps.Length != 9) continue;
                    if (ps[0].ParameterType != typeof(string)) continue;
                    return m;
                }
                return null;
            }

            static bool Prepare() => TargetMethod() != null;

            // 字符串重载 = "原始资源路径"（它内部会 Resources.Load("Sounds/" + clip)）。
            // 它还会再调一次 AudioClip 重载，所以我们用 Prefix/Postfix 夹住这段时间，
            // 让里面的 AudioClip 重载别另写一条——否则同一个音效会记两条，
            // 且裸 clip 名（不带 music/ 之类路径）回放时加载不出来。
            static bool _inStringCall;
            static float _stringCallAt = -1f;

            internal static bool InStringCall
            {
                get
                {
                    if (!_inStringCall) return false;
                    if (Time.realtimeSinceStartup - _stringCallAt > 0.05f) { _inStringCall = false; return false; }
                    return true;
                }
            }

            static void Prefix() { _inStringCall = true; _stringCallAt = Time.realtimeSinceStartup; }

            static void Postfix(object[] __args)
            {
                _inStringCall = false;
                if (__args == null || __args.Length < 9) return;
                var clip = __args[0] as string;
                if (clip == null) return;
                Record(clip, (Vector2)__args[1], (bool)__args[2],
                       (bool)__args[7], (bool)__args[8], (float)__args[5], (float)__args[6]);
            }

            static int _globalLogs;
            static bool _lastIs2D;

            // 由本地物理/AI 触发、回放端会自行重现的声音：不录（否则双响）
            internal static bool InLocalPhysicsSound;
            static Vector2 _lastPos;
            static float _lastAt = -1f;

            internal static void Record(string clip, Vector2 pos, bool is2D,
                                        bool noReverb = false, bool ignoreMixer = false,
                                        float volume = 1f, float pitch = 1f, float clipLength = -1f)
            {
                if (!ReplayRecorder.IsRecording) return;
                if (InLocalPhysicsSound) return;   // 玩偶那种：回放端物理自己会响
                try
                {
                    // 同一次 Sound.Play 会被"字符串重载"和"AudioClip 重载"各命中一次，
                    // 名字还不一样（music/thornbackDefeat vs thornbackDefeat），
                    // 结果回放里同一个音效叠着放两遍。这里按"同一位置 + 同一帧"合并。
                    float nowS = Time.unscaledTime;
                    if (_lastAt >= 0f && nowS - _lastAt < 0.005f
                        && Vector2.Distance(pos, _lastPos) < 0.01f && is2D == _lastIs2D)
                        return;
                    _lastAt = nowS; _lastPos = pos; _lastIs2D = is2D;
                    // 全局（2D）音效：坐标是占位值，绝不能拿它做距离过滤
                    if (is2D)
                    {
                        if (_globalLogs++ < 12)
                            ReplayLog.Info("sound: 全局音效 " + clip + (ignoreMixer ? " (ignoreMixer)" : ""));
                        ReplayRecorder.SoundEvent(clip, pos, true, noReverb, ignoreMixer, volume, pitch, clipLength);
                        return;
                    }

                    // 原版行为严格遵守 + 精度优先：不做任何距离过滤。
                    // 原版 Sound.Play 对全世界的声音都会播，衰减由 AudioSource 自己算；
                    // 我们要是按距离丢，远处的爆炸/枪声就等于被我们"改没了"。
                    ReplayRecorder.SoundEvent(clip, pos, false, noReverb, ignoreMixer, volume, pitch, clipLength);
                }
                catch { }
            }
        }

        /// <summary>音效也可能走 AudioClip 重载（枪声就是），同样记下来。</summary>
        [HarmonyPatch]
        internal static class SoundRecordClipPatch
        {
            static MethodBase TargetMethod()
            {
                foreach (var m in typeof(Sound).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    var ps = m.GetParameters();
                    if (m.Name != "Play" || ps.Length != 9) continue;
                    if (ps[0].ParameterType != typeof(AudioClip)) continue;
                    return m;
                }
                return null;
            }

            static bool Prepare() => TargetMethod() != null;

            static void Postfix(object[] __args)
            {
                if (__args == null || __args.Length < 9) return;
                var clip = __args[0] as AudioClip;
                if (clip == null) return;
                // 这是字符串重载内部的那次调用：交给外层记录（外层带资源路径）
                if (SoundRecordPatch.InStringCall) return;
                SoundRecordPatch.Record(clip.name, (Vector2)__args[1], (bool)__args[2],
                                        (bool)__args[7], (bool)__args[8], (float)__args[5], (float)__args[6],
                                        clip.length);
            }
        }

        /// <summary>回放时：拿枪的身体不许播挥爪（游戏是直接 Play("ArmsSwing")，绕过状态机）。</summary>
        [HarmonyPatch]
        internal static class BlockClawOnGun
        {
            static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(UnityEngine.Animator), "Play",
                    new[] { typeof(string), typeof(int), typeof(float) });
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix(UnityEngine.Animator __instance, string stateName)
            {
                if (!ReplayPump.IsActive) return true;
                if (stateName != "ArmsSwing") return true;

                try
                {
                    foreach (var kv in ScavPlayer.BodyToPlayerDict)
                    {
                        var bd = kv.Value != null ? kv.Value.body : null;
                        if (bd == null || bd.armsAnimator != __instance) continue;

                        var held = bd.GetItem(bd.handSlot);
                        if (held != null && held.GetComponent<GunScript>() != null) return false;
                        break;
                    }
                }
                catch { }
                return true;
            }
        }

        /// <summary>枪械开火：记下枪口位置和方向，回放时自己画弹道。</summary>
        [HarmonyPatch]
        internal static class GunFireRecord
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(GunScript), "Fire", new[] { typeof(bool) });

            static bool Prepare() => TargetMethod() != null;

            static int _shotLogs;

            static string heldName(GunScript g)
            {
                try { return g != null ? g.gameObject.name : "?"; } catch { return "?"; }
            }

            static void Postfix(GunScript __instance)
            {
                if (!ReplayRecorder.IsRecording || __instance == null) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null) return;

                    Vector2 barrel = __instance.barrel != null
                        ? (Vector2)__instance.barrel.position
                        : (Vector2)__instance.transform.position;

                    if (Vector2.Distance(barrel, lp.body.transform.position) > 8f) return;

                    Vector2 look = lp.body.targetLookPos;
                    Vector2 dir = look - barrel;
                    if (dir.sqrMagnitude < 0.0001f) dir = lp.body.isRight ? Vector2.right : Vector2.left;
                    AttackSwingRecord.LastMelee = false;   // 开枪不是近战，别再记挥爪
                    int pellets = 1;
                    float spread = 0f;
                    try { pellets = __instance.shotsPerFire; } catch { }
                    try { spread = __instance.verticalSpread; } catch { }

                    // shotsPerFire 对霰弹枪是 0，按武器名兜底
                    if (pellets <= 0)
                    {
                        string wn = __instance.gameObject.name.ToLowerInvariant();
                        pellets = wn.Contains("shotgun") || wn.Contains("scatter") ? 3 : 1;   // 霰弹是 3 颗
                    }
                    if (spread <= 0.01f) spread = 3f;

                    if (_shotLogs < 8)
                    {
                        _shotLogs++;
                        ReplayLog.Info("shot: 弹丸=" + pellets + " 散布=" + spread.ToString("0.00")
                            + " 距离=" + Vector2.Distance(barrel, lp.body.transform.position).ToString("0.0")
                            + " 武器=" + (heldName(__instance)));
                    }

                    ReplayRecorder.Shot(barrel, dir.normalized, pellets, spread);
                }
                catch { }
            }
        }

        /// <summary>诊断：开枪时打印本地玩家手臂 Animator 的层结构（找枪械的覆盖层）。</summary>
        [HarmonyPatch]
        internal static class AnimLayerProbe
        {
            static int _logs;
            static bool _dumped;

            static MethodBase TargetMethod() => AccessTools.Method(typeof(GunScript), "Fire", new[] { typeof(bool) });
            static bool Prepare() => TargetMethod() != null;

            static void Postfix()
            {
                if (_dumped) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null) return;
                    _dumped = true;

                    var body = lp.body;
                    var an = body.armsAnimator;
                    var root = an != null ? an.transform.root : body.transform.root;

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("== 根物体 " + root.name + " ==");
                    var all = root.GetComponentsInChildren<Animator>(true);
                    sb.AppendLine("Animator 数量: " + all.Length);

                    foreach (var a in all)
                    {
                        if (a == null) continue;
                        sb.AppendLine();
                        sb.AppendLine("--- " + Path(a.transform) + " ---");
                        sb.AppendLine("  layers=" + a.layerCount);

                        for (int i = 0; i < a.layerCount; i++)
                        {
                            var st = a.GetCurrentAnimatorStateInfo(i);
                            string ln = "?";
                            try { ln = a.GetLayerName(i); } catch { }
                            sb.AppendLine("  layer " + i + " name=" + ln
                                + " weight=" + a.GetLayerWeight(i).ToString("0.00")
                                + " curState=" + st.shortNameHash
                                + " len=" + st.length.ToString("0.00"));
                        }

                        // 所有可用动作（关键：能直接看到后坐叫什么）
                        var ctrl = a.runtimeAnimatorController;
                        if (ctrl != null && ctrl.animationClips != null)
                        {
                            sb.AppendLine("  clips(" + ctrl.animationClips.Length + "):");
                            foreach (var c in ctrl.animationClips)
                                if (c != null) sb.AppendLine("    " + c.name + "  " + c.length.ToString("0.00") + "s");
                        }

                        // 当前参数
                        try
                        {
                            var ps = a.parameters;
                            var names = new System.Text.StringBuilder();
                            foreach (var p2 in ps) names.Append(p2.name).Append(" ");
                            sb.AppendLine("  params: " + names);
                        }
                        catch { }
                    }

                    // 手上物品
                    try
                    {
                        var item = body.GetItem(body.handSlot);
                        if (item != null)
                        {
                            sb.AppendLine();
                            sb.AppendLine("== 手上物品 " + item.name + " ==");
                            foreach (var tr in item.GetComponentsInChildren<Transform>(true))
                                sb.AppendLine("  " + Path(tr));
                        }
                    }
                    catch { }

                    var outPath = System.IO.Path.Combine(
                        System.IO.Path.GetDirectoryName(typeof(ReplayPatches).Assembly.Location),
                        "replay_anim.txt");
                    System.IO.File.WriteAllText(outPath, sb.ToString());
                    ReplayLog.Info("anim: 已导出 " + outPath);
                }
                catch (Exception e) { ReplayLog.Warn("anim: 导出失败 " + e.Message); }
            }

            static string Path(Transform t)
            {
                var s = t.name;
                int guard = 0;
                while (t.parent != null && guard++ < 6) { t = t.parent; s = t.name + "/" + s; }
                return s;
            }
        }

        /// <summary>攻击后的一小段时间窗口：这期间被 Instantiate 的预制体就是攻击特效。</summary>
        internal static class FxWindow
        {
            public static float Until;
            public static string Captured;
            public static int Logs;

            public static void Open()
            {
                Until = Time.unscaledTime + 0.15f;
                Captured = null;
            }
        }

        [HarmonyPatch]
        internal static class InstantiateFxWatch
        {
            static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(UnityEngine.Object), "Instantiate",
                    new[] { typeof(UnityEngine.Object) });
            }

            static bool Prepare() => TargetMethod() != null;

            static int _capLogs, _capCount;
            static readonly Dictionary<string, float> _capLast = new Dictionary<string, float>();

            static void Postfix(UnityEngine.Object original, UnityEngine.Object __result)
            {
                try
                {
                    if (original == null || __result == null) return;
                    if (!(original is GameObject)) return;
                    string n = original.name;
                    if (string.IsNullOrEmpty(n)) return;
                    if (n.StartsWith("Body") || n.StartsWith("Limb")) return;

                    // ① 攻击窗口内：记下"这一刀用的是哪个特效预制体"，给挥爪事件带名字
                    if (Time.unscaledTime <= FxWindow.Until)
                    {
                        FxWindow.Captured = n;
                        AttackSwingRecord.LastFx = n;
                        AttackSwingRecord.LastFxTime = Time.unscaledTime;
                        if (FxWindow.Logs < 8) { FxWindow.Logs++; ReplayLog.Info("fx: 攻击窗口内生成 " + n); }
                    }

                    // ② 通用捕获：凡是实例化出来、且"看着像特效"的物体，
                    //    按"名字 + 世界坐标"记一条（和粒子走同一条回放通道）。
                    //    死亡特效、攻击特效、碎屑、尘土大都是 Instantiate 出来的。
                    if (!ReplayRecorder.IsRecording) return;
                    if (!CaptureAll) return;
                    var go = __result as GameObject;
                    var tf = go != null ? go.transform : (__result as Component)?.transform;
                    if (tf == null) return;

                    bool visual = go != null && (go.GetComponent<ParticleSystem>() != null
                                                 || go.GetComponent<Animator>() != null
                                                 || go.GetComponent<SpriteRenderer>() != null);
                    if (!visual) return;

                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null) return;
                    Vector2 pos = tf.position;
                    if (Vector2.Distance(pos, lp.body.transform.position) > 80f) return;

                    float now = Time.unscaledTime;
                    if (_capLast.TryGetValue(n, out float lastT) && now - lastT < 0.02f) return;
                    _capLast[n] = now;
                    if (_capLast.Count > 512) _capLast.Clear();

                    ReplayRecorder.Fx(n, pos);
                    if (_capLogs++ < 12) ReplayLog.Info("fxcap: 生成 " + n + " @" + pos.x.ToString("0") + "," + pos.y.ToString("0"));
                }
                catch { }
            }
        }

        /// <summary>通用特效/动画捕获开关（[Recording] CaptureAllEffects）。</summary>
        internal static bool CaptureAll = true;

        /// <summary>
        /// 录制：任何 Animator.Play(string, …) 都记一条（名字 + 位置 + 层）。
        /// 表现层调用网络里没有，死亡/攻击动画只能本地补录。
        /// </summary>
        [HarmonyPatch]
        internal static class AnimStateRecord
        {
            static readonly List<MethodBase> _targets = new List<MethodBase>();
            static readonly Dictionary<long, float> _last = new Dictionary<long, float>();
            static int _logs, _drops;

            static IEnumerable<MethodBase> TargetMethods()
            {
                _targets.Clear();
                foreach (var m in typeof(UnityEngine.Animator).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    if (m.Name != "Play") continue;
                    var ps = m.GetParameters();
                    if (ps.Length < 1 || ps[0].ParameterType != typeof(string)) continue;
                    _targets.Add(m);
                    yield return m;
                }
            }

            static bool Prepare() { foreach (var _ in TargetMethods()) return true; return false; }

            static void Postfix(Animator __instance, object[] __args)
            {
                if (!CaptureAll || !ReplayRecorder.IsRecording) return;
                try
                {
                    if (__instance == null || __args == null || __args.Length == 0) return;
                    string __0 = __args[0] as string;
                    if (string.IsNullOrEmpty(__0)) return;
                    int layer = 0;
                    if (__args.Length > 1 && __args[1] is int l) layer = l;

                    // 同一个 Animator 同一状态 100ms 内只记一次（Play 常被每帧重复调用）
                    long key = ((long)__instance.GetInstanceID() << 20) ^ (uint)__0.GetHashCode() ^ layer;
                    float now = Time.unscaledTime;
                    if (_last.TryGetValue(key, out float t) && now - t < 0.1f) return;
                    _last[key] = now;
                    if (_last.Count > 2048) _last.Clear();

                    var lp = ScavPlayer.LocalPlayer;
                    Vector2 pos = __instance.transform.position;
                    if (lp != null && lp.body != null
                        && Vector2.Distance(pos, lp.body.transform.position) > 80f) return;

                    ReplayRecorder.AnimState(pos, layer, __0);
                    if (_logs++ < 12) ReplayLog.Info("animrec: " + __0 + " @" + pos.x.ToString("0") + "," + pos.y.ToString("0"));
                }
                catch { }
            }
        }

        /// <summary>
        /// 最稳的挂点：直接监听本地玩家手臂动画。无论攻击走哪条输入路径，
        /// 只要播了 "ArmsSwing" 就记一条挥爪事件。
        /// </summary>
        [HarmonyPatch]
        internal static class SwingAnimRecord
        {
            static float _lastRecord = -1f;
            static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(UnityEngine.Animator), "Play",
                    new[] { typeof(string), typeof(int), typeof(float) });
            }

            static bool Prepare() => TargetMethod() != null;

            static int _dbg;

            static void Postfix(Animator __instance, string stateName)
            {
                if (stateName != "ArmsSwing") return;

                if (_dbg < 5)
                {
                    _dbg++;
                    string info = "lp=";
                    try
                    {
                        var l0 = ScavPlayer.LocalPlayer;
                        info += (l0 == null ? "null" : "ok");
                        info += " body=" + (l0 == null || l0.body == null ? "null" : "ok");
                        info += " animMatch=" + (l0 != null && l0.body != null && l0.body.armsAnimator == __instance);
                        info += " dict=" + ScavPlayer.ClientIdToPlayerDict.Count;
                    }
                    catch (Exception e) { info += "err " + e.Message; }
                    ReplayLog.Info("swing: ArmsSwing 播放 rec=" + ReplayRecorder.IsRecording + " " + info);
                }

                if (!ReplayRecorder.IsRecording) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body == null) return;
                    if (lp.body.armsAnimator != __instance) return;

                    byte id = 0;
                    bool found = false;
                    foreach (var kv in ScavPlayer.ClientIdToPlayerDict)
                    {
                        if (kv.Value != lp) continue;
                        id = (byte)kv.Key;
                        found = true;
                        break;
                    }
                    if (!found) return;

                    // 同一挥爪会被多次 Play 触发，60ms 内只记一次
                    float now = Time.unscaledTime;
                    if (now - _lastRecord < 0.02f) return;   // 只挡同一帧的重复 Play
                    _lastRecord = now;

                    // 手里是枪就不记挥爪（枪械射击也会调 Body.Attack，动画同名）
                    var held = lp.body.GetItem(lp.body.handSlot);
                    if (held != null && held.GetComponent<GunScript>() != null) return;

                    if (!AttackSwingRecord.LastMelee) return;
                    if (Time.unscaledTime - AttackSwingRecord.LastFxTime > 0.12f) return;

                    string fx = AttackSwingRecord.LastFx;
                    ReplayRecorder.Swing(id, fx);
                }
                catch { }
            }
        }

        /// <summary>玩家按左键的入口（空手 → DoUnarmedAttack，否则用物品）。挂这里最稳。</summary>
        [HarmonyPatch]
        internal static class AttackInputRecord
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(Body), "UseItemInHand");

            static bool Prepare() => TargetMethod() != null;

            static void Prefix(Body __instance)
            {
                try
                {
                    var lp0 = ScavPlayer.LocalPlayer;
                    if (lp0 != null && lp0.body == __instance)
                    {
                        FxWindow.Open();
                        AttackSwingRecord.LastFx = null;   // 新一次攻击，别沿用上一刀的特效
                        AttackSwingRecord.LastFxTime = -1f;
                    }
                }
                catch { }
            }

            static void Postfix(Body __instance)
            {
                if (!ReplayRecorder.IsRecording) return;
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    if (lp == null || lp.body != __instance) return;

                    // 持枪时这一下是"开枪"，已经由 GunFireRecord 记成弹道/枪口焰，
                    // 再记一条挥爪会在回放里多播一次动作（虽然 BlockClawOnGun 会拦住，但没必要留脏数据）。
                    var heldItem = __instance.GetItem(__instance.handSlot);
                    if (heldItem != null && heldItem.GetComponent<GunScript>() != null) return;

                    byte id = 0;
                    bool found = false;
                    foreach (var kv in ScavPlayer.ClientIdToPlayerDict)
                    {
                        if (kv.Value != lp) continue;
                        id = (byte)kv.Key;
                        found = true;
                        break;
                    }
                    if (!found) return;          // 主机的 clientId 可能就是 0，不能用 0 判断失败
                    ReplayRecorder.Swing(id, AttackSwingRecord.FreshFx());
                }
                catch { }
            }
        }

        /// <summary>
        /// 把假客户端塞进"除这个客户端和主机之外"的列表。
        /// 这类消息（攻击转播、特效转播…）在两人局里列表是空的，主机侧根本看不到；
        /// 加进去之后我们的发送钩子就能录到，回放时别人的动作/特效才会出现。
        /// </summary>
        [HarmonyPatch]
        internal static class ExceptListPatch
        {
            static MethodBase TargetMethod()
            {
                return AccessTools.Method(typeof(ServerMain), "GetListOfClientIdsExceptThisAndHost",
                    new[] { typeof(knetid) });
            }

            static bool Prepare() => TargetMethod() != null && ReplayPlugin.InjectFakeClient;

            static void Postfix(ref System.Collections.Generic.List<knetid> __result)
            {
                if (__result == null) return;
                if (!ReplayRecorder.IsRecording && !ReplayRecorder.BootstrapNeeded) return;
                try
                {
                    var fake = (knetid)Activator.CreateInstance(typeof(knetid), ReplayPlugin.FakeClientId);
                    if (!__result.Contains(fake)) __result.Add(fake);
                }
                catch { }
            }
        }

        /// <summary>回放时跳过输入采集：CollectInput 会把硬件输入写进网络输入包，跳过它就没有移动输入。</summary>
        [HarmonyPatch]
        internal static class InputBlockCollect
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.PlayerInputPacket");
                return t == null ? null : AccessTools.Method(t, "CollectInput");
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix() => !ReplayPlugin.InputBlocked;
        }

        [HarmonyPatch]
        internal static class InputBlockAxis
        {
            static int _stickLogs;
            static void LogStick(float x, float y)
            {
                if (_stickLogs++ % 180 != 0) return;
                ReplayLog.Info("replay: 摇杆注入 X=" + x.ToString("0.00") + " Y=" + y.ToString("0.00")
                    + " 漫游=" + ReplayMode.FreeWalk);
            }

            static IEnumerable<MethodBase> TargetMethods()
            {
                var t = typeof(UnityEngine.Input);
                var a = t.GetMethod("GetAxis", new[] { typeof(string) });
                var b = t.GetMethod("GetAxisRaw", new[] { typeof(string) });
                if (a != null) yield return a;
                if (b != null) yield return b;
            }

            static bool Prefix(string __0, ref float __result)
            {
                // 自由漫游：把左摇杆喂给游戏自己的 noclip（它读的就是这两个轴）
                if (ReplayMode.FreeWalk && __0 != null)
                {
                    float x, y;
                    if (ReplayPadHid.TryStick(out x, out y))
                    {
                        if (__0 == "Horizontal") { __result = x; LogStick(x, y); return false; }
                        if (__0 == "Vertical") { __result = y; return false; }
                    }
                }
                if (!ReplayPlugin.InputBlocked && !ReplayPlugin.UiOpen) return true;
                __result = 0f;
                return false;
            }
        }

        /// <summary>
        /// 光箱 / 剪辑器打开时，屏蔽游戏的鼠标按键。
        /// 我们自己的 IMGUI 用 Event.current，不受影响；游戏世界不会再被点击触发。
        /// </summary>
        [HarmonyPatch]
        internal static class InputBlockUiMouse
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var t = typeof(UnityEngine.Input);
                foreach (var n in new[] { "GetMouseButton", "GetMouseButtonDown", "GetMouseButtonUp" })
                {
                    var m = t.GetMethod(n, new[] { typeof(int) });
                    if (m != null) yield return m;
                }
            }

            static bool Prefix(ref bool __result)
            {
                if (!ReplayPlugin.UiOpen) return true;
                __result = false;
                return false;
            }
        }

        /// <summary>
        /// 鼠标位置**不屏蔽**（2026-11-29 用户要求：只屏蔽运动，鼠标和其他操作照常）。
        /// 以前这里把 mousePosition 钉在屏幕中心，导致回放里没法瞄准/点 UI。
        /// </summary>

        [HarmonyPatch]
        internal static class InputBlockKeys
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var t = typeof(UnityEngine.Input);
                var k = t.GetMethod("GetKey", new[] { typeof(KeyCode) });
                var kd = t.GetMethod("GetKeyDown", new[] { typeof(KeyCode) });
                var ku = t.GetMethod("GetKeyUp", new[] { typeof(KeyCode) });
                var m = t.GetMethod("GetMouseButton", new[] { typeof(int) });
                var md = t.GetMethod("GetMouseButtonDown", new[] { typeof(int) });
                if (k != null) yield return k;
                if (kd != null) yield return kd;
                if (ku != null) yield return ku;
                if (m != null) yield return m;
                if (md != null) yield return md;
            }

            static bool Prefix(MethodBase __originalMethod, object[] __args, ref bool __result)
            {
                // 我们的面板开着时，只吞掉 ESC（避免游戏弹出菜单盖在面板下面）。
                // 其它键一律放行，免得影响正常操作。
                if (ReplayPlugin.UiOpen && __args != null && __args.Length == 1
                    && __args[0] is KeyCode ek && ek == KeyCode.Escape)
                {
                    __result = false;
                    return false;
                }

                // 2026-12-02：回放期间手柄按键**只归我们用**。游戏自己也读手柄（角色跳跃/攻击等），
                // 不挡的话按 A/B/X/Y 会同时触发角色动作。键盘/鼠标仍然一律放行（只屏蔽运动的老规矩不变）。
                if (__args != null && __args.Length == 1 && __args[0] is KeyCode jk
                    && (int)jk >= (int)KeyCode.JoystickButton0 && (int)jk <= (int)KeyCode.Joystick8Button19
                    && ReplayView.ShouldBlockPadKey((int)jk - (int)KeyCode.JoystickButton0))
                {
                    __result = false;
                    return false;
                }

                // 2026-11-29 用户要求：**只屏蔽运动**。键盘/鼠标一律放行，
                // 运动由 InputBlockAxis（GetAxis）和 InputBlockCollect（输入包）挡住。
                return true;
            }
        }

        /// <summary>回放时在屏幕材质算完之后强写参数（排查黑暗遮罩用；5.5.6 里方法可能改名，找不到就跳过）。</summary>
        [HarmonyPatch]
        internal static class ScreenShaderOverride
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(PlayerCamera), "HandleScreenShaders");
            static bool Prepare() => TargetMethod() != null;
            static void Postfix(PlayerCamera __instance) { ReplayView.ApplyScreenOverrides(__instance); }
        }

        /// <summary>诊断：游戏写完屏幕参数后读一次，判断"没写"还是"写到别处"（默认不装）。</summary>
        [HarmonyPatch]
        internal static class ReplayScreenPassProbe
        {
            static MethodBase TargetMethod() => AccessTools.Method(typeof(PlayerCamera), "HandleScreenShaders");
            static bool Prepare() => TargetMethod() != null;
            static float _next;

            static void Postfix(PlayerCamera __instance)
            {
                try
                {
                    if (!ReplayPump.IsActive) return;
                    if (Time.unscaledTime < _next) return;
                    _next = Time.unscaledTime + 2f;
                    var t = typeof(PlayerCamera);
                    var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    var mat = t.GetField("mainScreenPass", bf)?.GetValue(__instance) as Material;
                    string s2 = "mat=null";
                    if (mat != null) s2 = mat.name + " _Pain=" + mat.GetFloat("_Pain").ToString("0.000");
                    var pf = t.GetField("painSmooth", bf);
                    float ps = pf != null ? (float)pf.GetValue(__instance) : -1f;
                    ReplayLog.Info("screenpass: after HandleScreenShaders " + s2 + " painSmooth=" + ps.ToString("0.0")
                        + " bodyAvgPain=" + (__instance.body != null ? __instance.body.averagePain.ToString("0.0") : "-"));
                }
                catch { }
            }
        }

        /// <summary>开锁等小游戏开始时会把手部精灵赋给 MinigameBase：这时抓一份（设置页的手柄面板要用）。</summary>
        /// <summary>回放里所有身体都没有 NetBody，模组会判 HealthTargetGone 并每帧关掉伤口面板，
        /// 所以只要回放活跃就拦下它的 CloseHealthPanel（我们自己直接改 GameObject 开关）。</summary>
        [HarmonyPatch]
        internal static class HealthCloseBlock
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.PlayerCamera_ToggleWoundView_MultiplayerPatch");
                return t != null ? AccessTools.Method(t, "CloseHealthPanel") : null;
            }
            static bool Prepare() => TargetMethod() != null;
            static bool Prefix() => !ReplayPump.IsActive;
        }

        [HarmonyPatch]
        internal static class MinigameHandCapture
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("MinigameBase");
                return t == null ? null : AccessTools.Method(t, "UpdateHandSprite");
            }
            static bool Prepare() => TargetMethod() != null;
            static void Postfix(Component __instance) { CaptureShown(__instance); }

            /// <summary>读 handSprite（UI Image）当前的 sprite + handClicking，交给资源层缓存。</summary>
            static void CaptureShown(Component c)
            {
                try
                {
                    var bfs = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    var t = c.GetType();
                    object img = null; bool clicking = false;
                    for (var ty = t; ty != null && (img == null); ty = ty.BaseType)
                    {
                        var fi = ty.GetField("handSprite", bfs);
                        if (fi != null) img = fi.GetValue(c);
                    }
                    for (var ty = t; ty != null; ty = ty.BaseType)
                    {
                        var fc = ty.GetField("handClicking", bfs);
                        if (fc != null) { clicking = fc.GetValue(c) is bool b && b; break; }
                    }
                    var image = img as UnityEngine.UI.Image;
                    if (image == null) return;

                    Sprite[] pool = null;
                    for (var ty = t; ty != null; ty = ty.BaseType)
                    {
                        var fp = ty.GetField("handSprites", bfs) ?? ty.GetField("handSpritesFurless", bfs);
                        if (fp != null) { pool = fp.GetValue(c) as Sprite[]; if (pool != null) break; }
                    }
                    ReplayUiAssets.CaptureHandShown(image.sprite, clicking, pool, image.rectTransform != null ? image.rectTransform.pivot : default(Vector2));

                    // 整套导出一次（NKL 2026-12-04 要挑形态用）：普通版 + 无毛版都倒出来
                    if (pool != null && pool.Length > 0)
                    {
                        ReplayUiAssets.DumpHandPool(pool, "pool");
                        for (var ty2 = t; ty2 != null; ty2 = ty2.BaseType)
                        {
                            var ff = ty2.GetField("handSpritesFurless", bfs);
                            var fl = ty2.GetField("handSprites", bfs);
                            var fur = (ff != null ? ff.GetValue(c) as Sprite[] : null);
                            var norm = (fl != null ? fl.GetValue(c) as Sprite[] : null);
                            if (fur != null) ReplayUiAssets.DumpHandPool(fur, "furless");
                            if (norm != null) ReplayUiAssets.DumpHandPool(norm, "normal");
                            break;
                        }
                    }
                }
                catch { }
            }
        }

        [HarmonyPatch]
        internal static class ChunkSleepPause
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var t = AccessTools.TypeByName("Together.ChunkSleep");
                if (t == null) yield break;
                foreach (var n in new[] { "Tick", "LateFly" })
                {
                    var m = AccessTools.Method(t, n);
                    if (m != null) yield return m;
                }
            }
            static bool Prepare() => AccessTools.TypeByName("Together.ChunkSleep") != null;
            static bool Prefix() => !ReplayView.SuppressChunkSleep;
        }

        /// <summary>纯诊断用途的补丁：默认不安装，开 Debug/Diagnostics 才挂。</summary>
        static readonly HashSet<string> _probes = new HashSet<string>
        {
            "line-fx-probe", "line-positions-probe", "sprite-probe", "instantiate-name-probe",
            "guard-publish-probe", "guard-aftersim-probe", "talk-probe",
            "guard-death-probe", "destroy-probe", "anim-layers",
            // 2026-12-01 查卡顿时加的一批：game-update-timer 会给 Assembly-CSharp 里**所有** Update 挂计时，
            // 每帧几千次调用都要进一次字典，属于"诊断用的重税"。默认不装，需要时开 Debug/Diagnostics。
            "game-update-timer", "body-update-timer", "gc-collect-probe",
            "fluid-skip-probe", "chunkscript-skip-probe", "mod-remote-ragdoll-off",
            "mod-net-update-timer", "mod-update2s-timer", "net-substep-timer",
            "woundview-probe", "rkey-probe", "screen-pass-probe", "climbables-debug",
        };

        static bool IsProbe(string name) => _probes.Contains(name);

        /// <summary>
        /// 回放里**禁止炮塔自己开火**：我们有补跑的世界生成，场景里的 TurretScript.Update 会真的
        /// 对附近的录像玩家开火——射线命中后会 SendMessage 给被打中的东西（放建筑、引商人敌对），
        /// 还会掉建筑耐久。录下来的射击由 `ReplayTracer` 单独重放，所以这里直接冻住自动开火逻辑。
        /// </summary>
        /// <summary>
        /// 换层时模组会执行 `WorldGeneration.RegenerateWorld`（整图重建）。实测单帧 12 秒，
        /// 回放里就是那次"假死"。打开 Playback/SkipRegenerateWorld 后直接跳过，
        /// 靠录像里录好的地形块把新层铺出来。
        /// </summary>
        [HarmonyPatch]
        internal static class SkipRegenWorld
        {
            static int _logs;

            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.ClientMain");
                return t == null ? null : AccessTools.Method(t, "ClientReceiver__Announce_RegenerateWorld");
            }

            static bool Prepare() => TargetMethod() != null;

            static bool Prefix()
            {
                try
                {
                    if (!ReplayPump.IsActive) return true;
                    // 按 5.5.5 的顺序：换层重建交给客户端自己跑（它会等新种子 58）。
                    // 只有配置显式打开时才跳过。
                    if (!ReplayPlugin.SkipRegenerateWorld) return true;
                    if (_logs++ < 5)
                        ReplayLog.Info("replay: 跳过 RegenerateWorld（换层整图重建，避免 12 秒假死）");
                    return false;
                }
                catch { }
                return true;
            }
        }

        /// <summary>
        /// 回放里商人会"打相机"：它把我们的本地假身当成真玩家，去 Threaten/攻击，
        /// 而假身只是个云台。商人的真实状态由模组同步，本地不该再生成敌意。
        /// 这里在回放期把 `TraderScript.Threaten()` 拦掉（只拦"转敌对"这个动作）。
        /// </summary>
                /// <summary>
        /// 商人"见面"逻辑会给 hostility 加值（IL 里看到：手里有 gun 时 `hostility += 50`）。
        /// 回放里假身是云台，不该触发"会面"，否则商人直接转敌对并开始近战。
        /// </summary>
        [HarmonyPatch(typeof(TraderScript), "MeetPlayer")]
        internal static class TraderMeetGuard
        {
            static int _logs;

            static bool Prefix()
            {
                try
                {
                    if (!ReplayPump.IsActive) return true;
                    if (_logs++ < 3) ReplayLog.Info("replay: 拦下商人 MeetPlayer（避免假身触发 hostility）");
                    return false;
                }
                catch { }
                return true;
            }
        }

        [HarmonyPatch(typeof(TraderScript), "Threaten")]
        internal static class TraderThreatenGuard
        {
            static int _logs;

            static bool Prefix()
            {
                try
                {
                    if (!ReplayPump.IsActive) return true;
                    if (_logs++ < 5) ReplayLog.Info("replay: 拦下商人转敌对（Threaten）");
                    return false;
                }
                catch { }
                return true;
            }
        }

        /// <summary>
        /// 回放里炮塔射击来自模组同步：`CeilingTurretHostSim.ApplyRemote(...)` → `TurretScript.Shoot`。
        /// 在它执行期间置 `ReplayTracer.InShot`：
        ///   · `TurretShotGuard` 放行这一枪（曳光/枪声由原版 Shoot 产生）
        ///   · `SendMessage` / 建筑掉血 被屏蔽（不再凭空放建筑、不再引商人敌对）
        /// 用 Prefix/Postfix 包住，Live 下不改变任何行为。
        /// </summary>
        [HarmonyPatch]
        internal static class TurretRemoteApplyScope
        {
            static MethodBase TargetMethod()
            {
                var t = AccessTools.TypeByName("Together.CeilingTurretHostSim");
                return t == null ? null : AccessTools.Method(t, "ApplyRemote");
            }

            static bool Prepare() => TargetMethod() != null;

            static bool _prev;

            static void Prefix()
            {
                try
                {
                    _prev = ReplayTracer.InShot;
                    if (ReplayPump.IsActive) ReplayTracer.InShot = true;
                }
                catch { }
            }

            static void Postfix()
            {
                try { ReplayTracer.InShot = _prev; } catch { }
            }
        }

        /// <summary>只放行我们自己重放的射击（`ReplayTracer.InShot`），别的一律不射。</summary>
        [HarmonyPatch(typeof(TurretScript), "Shoot")]
        internal static class TurretShotGuard
        {
            static bool Prefix()
            {
                try { if (ReplayPump.IsActive && !ReplayTracer.InShot) return false; } catch { }
                return true;
            }
        }

        /// <summary>重放的射击不许通过 SendMessage 触发命中对象的逻辑（放建筑/商人敌对等）。</summary>
        [HarmonyPatch]
        internal static class ShotSendMessageGuard
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var m in typeof(UnityEngine.GameObject).GetMethods())
                    if (m.Name == "SendMessage") yield return m;
            }

            static bool Prefix()
            {
                try { if (ReplayTracer.InShot) return false; } catch { }
                return true;
            }
        }

        /// <summary>重放的射击不改建筑耐久（结构伤害本来就是 0，这里彻底挡住）。</summary>
        [HarmonyPatch(typeof(BuildingEntity), "set_health")]
        internal static class ShotBuildingHealthGuard
        {
            static bool Prefix()
            {
                try { if (ReplayTracer.InShot) return false; } catch { }
                return true;
            }
        }

        /// <summary>
        /// 诊断：世界生成的各阶段协程有没有被创建/调度。
        /// 用来对比 live 和回放到底少了哪一步（训练场的房子/灯是在这些阶段里摆的）。
        /// </summary>
        [HarmonyPatch]
        internal static class GenProbe
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var t = typeof(WorldGeneration);
                string[] names =
                {
                    "GenerateWorld", "InstantiateWorld", "WorldPreprocess", "WorldGenerateTerrain", "WorldGenerateWorldBorders",
                    "WorldCreateBackground", "WorldPlaceEntities", "WorldGenerateStructures", "WorldPlaceChip",
                    "WorldPlacePlayer", "FinishWorldGeneration", "GenerateLifePods", "GenerateCollapsedPods",
                    "GenerateDropCapsules", "PlaceCrystals", "DistributeMiniBarrels",
                };
                foreach (var n in names)
                {
                    MethodBase m = null;
                    try { m = AccessTools.Method(t, n); } catch { }
                    if (m != null) yield return m;
                }
            }

            static void Prefix(MethodBase __originalMethod)
            {
                try
                {
                    ReplayLog.Info("gen: " + __originalMethod.Name + " 被创建");
                    if (__originalMethod.Name == "WorldPlaceEntities")
                        ReplayMode.DumpGenState(WorldGeneration.world,
                            "gen: 生成状态[" + (ReplayPump.IsActive ? "回放" : "live") + "]");
                }
                catch { }
            }
        }

        /// <summary>
        /// 深度诊断：给 WorldGeneration 的生成类协程（GenerateWorld/InstantiateWorld/RegenerateWorld/
        /// WorldCreateBackground/FinishWorldGeneration/WorldPlacePlayer）的 MoveNext 打点，
        /// 打印它们当前停在哪个 state（<n>1__state），用来定位“只生成了中间一块”到底卡在哪一步。
        /// </summary>
        [HarmonyPatch]
        internal static class CoroutineProbe
        {
            static readonly System.Collections.Generic.List<MethodBase> _targets =
                new System.Collections.Generic.List<MethodBase>();
            static readonly System.Collections.Generic.Dictionary<string, int> _lastState =
                new System.Collections.Generic.Dictionary<string, int>();
            static readonly System.Collections.Generic.Dictionary<string, int> _logs =
                new System.Collections.Generic.Dictionary<string, int>();
            static readonly System.Reflection.FieldInfo _stateField = null;

            static System.Reflection.FieldInfo StateFieldFor(Type t)
            {
                return t.GetField("<>1__state", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }

            static IEnumerable<MethodBase> TargetMethods()
            {
                string[] wanted = { "Patched_GenerateWorld", "GenerateWorld", "InstantiateWorld", "RegenerateWorld",
                    "WorldCreateBackground", "FinishWorldGeneration", "WorldPlacePlayer",
                    "WorldPreprocess", "WorldGenerateTerrain" };
                var all = new System.Collections.Generic.List<Type>(typeof(WorldGeneration).GetNestedTypes(
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
                try
                {
                    var wmp = AccessTools.TypeByName("Together.WorldMP");
                    if (wmp != null)
                        all.AddRange(wmp.GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
                }
                catch { }
                foreach (var t in all)
                {
                    string n = t.Name;
                    bool hit = false;
                    foreach (var w in wanted) if (n.IndexOf(w, StringComparison.Ordinal) >= 0) { hit = true; break; }
                    if (!hit) continue;
                    var m = t.GetMethod("MoveNext", System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                        null, Type.EmptyTypes, null);
                    if (m != null) _targets.Add(m);
                }
                return _targets;
            }

            static readonly System.Collections.Generic.Dictionary<string, int> _calls =
                new System.Collections.Generic.Dictionary<string, int>();

            static void Prefix(object __instance)
            {
                try
                {
                    if (!ReplayPump.IsActive || __instance == null) return;
                    var t = __instance.GetType();
                    var f = StateFieldFor(t);
                    if (f == null) return;
                    int state = (int)f.GetValue(__instance);
                    string key = t.Name;

                    int calls;
                    _calls.TryGetValue(key, out calls);
                    calls++;
                    _calls[key] = calls;

                    int lastState;
                    bool stateChanged = !_lastState.TryGetValue(key, out lastState) || lastState != state;
                    if (stateChanged) _lastState[key] = state;

                    int logged;
                    _logs.TryGetValue(key, out logged);
                    // 前 6 次调用 + 之后每 200 次 + 每次 state 变化，都打；用来判断协程是不是还在被推进
                    bool log = calls <= 60 || calls % 200 == 0 || (stateChanged && logged < 90);
                    if (!log) return;
                    _logs[key] = logged + 1;
                    ReplayLog.Info("replay: 协程 " + key + " 调用#" + calls + " state=" + state);
                }
                catch { }
            }

            /// <summary>协程结束（MoveNext 返回 false）或抛异常时各打一条，确认它是“跑完”还是“炸了/失联”。</summary>
            static void Postfix(object __instance, ref bool __result)
            {
                try
                {
                    if (!ReplayPump.IsActive || __instance == null) return;
                    if (!__result)
                    {
                        string key = __instance.GetType().Name;
                        int c; _logs.TryGetValue("done:" + key, out c);
                        if (c < 6)
                        {
                            _logs["done:" + key] = c + 1;
                            ReplayLog.Info("replay: 协程 " + key + " 结束");
                        }
                    }
                }
                catch { }
            }

            static Exception Finalizer(object __instance, Exception __exception)
            {
                try
                {
                    if (__exception != null && ReplayPump.IsActive && __instance != null)
                    {
                        string key = __instance.GetType().Name;
                        int c; _logs.TryGetValue("exc:" + key, out c);
                        if (c < 3)
                        {
                            _logs["exc:" + key] = c + 1;
                            ReplayLog.Warn("replay: 协程 " + key + " 抛异常：" + __exception.GetType().Name + " " + __exception.Message);
                        }
                    }
                }
                catch { }
                return __exception;
            }
        }
        /// <summary>
        /// 诊断：开局生成协程在 `Apply()` / `_InvokeOnSceneChangeOrWorldStartGenerate()` /
        /// 反编译入口 `GenerateWorld(object)` 这三处的前后打点，确认它到底在哪一步之后失联。
        /// 只打日志，不改任何行为。
        /// </summary>
        [HarmonyPatch]
        internal static class GenFlowProbe
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                var list = new List<MethodBase>();
                void Add(Type t, string name)
                {
                    if (t == null) return;
                    var m = AccessTools.Method(t, name);
                    if (m != null) list.Add(m);
                }
                Add(AccessTools.TypeByName("Together.LastBeforeGenerationState"), "Apply");
                Add(AccessTools.TypeByName("Together.Multiplayer"), "_InvokeOnSceneChangeOrWorldStartGenerate");
                Add(AccessTools.TypeByName("Together.WorldGeneration_GenerateWorld_MultiplayerPatch"), "GenerateWorld");
                return list;
            }

            static readonly Dictionary<string, int> _counts = new Dictionary<string, int>();

            static void Prefix(MethodBase __originalMethod)
            {
                try
                {
                    if (!ReplayPump.IsActive) return;
                    string k = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name;
                    int c; _counts.TryGetValue(k, out c);
                    if (c++ < 6) ReplayLog.Info("replay: 生成流程 -> " + k);
                    _counts[k] = c;
                }
                catch { }
            }

            static void Postfix(MethodBase __originalMethod)
            {
                try
                {
                    if (!ReplayPump.IsActive) return;
                    string k = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name;
                    int c; _counts.TryGetValue("ok:" + k, out c);
                    if (c++ < 6) ReplayLog.Info("replay: 生成流程 <- " + k);
                    _counts["ok:" + k] = c;
                }
                catch { }
            }

            static Exception Finalizer(MethodBase __originalMethod, Exception __exception)
            {
                try
                {
                    if (__exception != null && ReplayPump.IsActive)
                    {
                        string k = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name;
                        int c; _counts.TryGetValue("exc:" + k, out c);
                        if (c < 3)
                        {
                            _counts["exc:" + k] = c + 1;
                            ReplayLog.Warn("replay: 生成流程 " + k + " 抛异常：" + __exception.GetType().Name + " " + __exception.Message);
                        }
                    }
                }
                catch { }
                return __exception;
            }
        }
        /// <summary>
        /// 诊断：`WorldGeneration.UpdateAmbientLight` 每秒打一次它实际读到的设置/计算结果。
        /// 用来判断"环境光被改回 0"到底是它算出来的，还是别人写的。
        /// </summary>
        [HarmonyPatch(typeof(WorldGeneration), "UpdateAmbientLight")]
        internal static class AmbientProbe
        {
            static float _next;

            /// <summary>
            /// 每 2 秒打印环境光的完整状态（live 和回放都打）：强度/类型/blend/颜色/所在场景，
            /// 外加相机是否同一套。用来对比"正常游玩"和"回放"到底哪里不一样。
            /// </summary>
            static void Postfix(WorldGeneration __instance)
            {
                // 这个探针每 2 秒会把场景里所有 Light2D/LightItem/SyncRegistry 扫一遍，
                // 在几千盏灯的图里就是"隔一秒卡一下"的来源之一。默认关闭，只有开 Diagnostics 才跑。
                if (!ReplayPlugin.Diagnostics) return;
                if (Time.unscaledTime < _next) return;
                _next = Time.unscaledTime + 5f;
                try
                {
                    int setting = -1;
                    try
                    {
                        object v;
                        if (WorldGeneration.runSettings != null && WorldGeneration.runSettings.TryGetValue("ambientlight", out v) && v != null)
                            setting = System.Convert.ToInt32(v);
                    }
                    catch { }

                    string amb = "-";
                    try
                    {
                        var w = WorldGeneration.world;
                        var al = w != null ? w.ambientLight : null;
                        if (al != null)
                        {
                            amb = al.name + "#" + al.GetInstanceID()
                                + " 强度=" + al.intensity.ToString("0.000")
                                + " 类型=" + al.lightType
                                + " blend=" + al.blendStyleIndex
                                + " 色=(" + al.color.r.ToString("0.00") + "," + al.color.g.ToString("0.00") + "," + al.color.b.ToString("0.00") + ")"
                                + " 开=" + (al.enabled ? 1 : 0)
                                + " 场景=" + (al.gameObject.scene.IsValid() ? al.gameObject.scene.name : "-")
                                + " 世界场景=" + (w.gameObject.scene.IsValid() ? w.gameObject.scene.name : "-");
                        }
                    }
                    catch { }

                    string cam = "-";
                    try
                    {
                        var c = PlayerCamera.main;
                        if (c != null) cam = "cam#" + c.GetInstanceID() + "@" + ((Vector2)c.transform.position).ToString("0.0")
                            + " ortho=" + (c.GetComponent<Camera>() != null ? c.GetComponent<Camera>().orthographicSize.ToString("0.0") : "-");
                    }
                    catch { }

                    // 场景光源盘点（live 和回放都打，用来对比"灯到底在不在"）
                    int ltotal = 0, lglob = 0, lpoint = 0, lpointOn = 0, llamps = 0;
                    var offsb = new System.Text.StringBuilder();
                    try
                    {
                        foreach (var l in Resources.FindObjectsOfTypeAll<UnityEngine.Rendering.Universal.Light2D>())
                        {
                            if (l == null || l.gameObject == null || !l.gameObject.scene.IsValid()) continue;
                            ltotal++;
                            if (l.lightType == UnityEngine.Rendering.Universal.Light2D.LightType.Global) lglob++;
                            else
                            {
                                lpoint++;
                                if (l.enabled && l.intensity > 0.001f) lpointOn++;
                                else if (offsb.Length < 400)
                                    offsb.Append(l.gameObject.name).Append(l.enabled ? "(强度0)" : "(关)").Append(" ");
                            }
                        }
                        foreach (var li in Resources.FindObjectsOfTypeAll<LightItem>())
                        {
                            if (li == null || li.gameObject == null || !li.gameObject.scene.IsValid()) continue;
                            llamps++;
                        }
                    }
                    catch { }

                    // 对象同步表：建筑/物品的 SyncInfo 有没有进到客户端注册表
                    int regTotal = 0, regBuild = 0, regItem = 0;
                    try
                    {
                        foreach (var kv in Together.NetObjectRegistry.SyncRegistry)
                        {
                            regTotal++;
                            var go = kv.Key;
                            if (go == null) continue;
                            if (go.TryGetComponent<BuildingEntity>(out _)) regBuild++;
                            else if (go.TryGetComponent<Item>(out _)) regItem++;
                        }
                    }
                    catch { }

                    ReplayLog.Info("dbg: 环境光 " + (ReplayPump.IsActive ? "回放" : "live")
                        + " setting=" + setting + " | " + amb + " | " + cam
                        + " | 灯: 总=" + ltotal + " 全局=" + lglob + " 点=" + lpoint + "(亮=" + lpointOn + ") 灯物件=" + llamps
                        + " | 灭的: " + (offsb.Length > 0 ? offsb.ToString().Trim() : "无")
                        + " | 同步表: 总=" + regTotal + " 建筑=" + regBuild + " 物品=" + regItem);
                }
                catch { }
            }
        }

        internal static void Install(Harmony harmony)
        {
            var targets = new (Type type, string name)[]
            {
                (typeof(Unicast), "unicast"),
                (typeof(BroadcastSingle), "broadcast-single"),
                (typeof(BroadcastMany), "broadcast-many"),
                (typeof(BroadcastPlayers), "broadcast-players"),
                (typeof(BroadcastToId), "broadcast-id"),
                (typeof(VeryReliable), "very-reliable"),
                (typeof(LogicTick), "logictick"),
                (typeof(ShutdownGuard), "shutdown-guard"),
                (typeof(BlockFlush), "block-flush"),
                (typeof(BlockWatch), "block-watch"),
                (typeof(GuiBlock), "gui-block"),
                (typeof(ExceptListPatch), "except-list"),
                (typeof(SpecialPlayerListPatch), "special-lists"),
                (typeof(BodyParticlesPatch), "body-particles"),
                (typeof(InputBlockUiMouse), "input-block-ui-mouse"),
                (typeof(AttackSwingRecord), "attack-swing"),
                (typeof(AttackInputRecord), "attack-input"),
                (typeof(InstantiateFxWatch), "instantiate-fx"),
                (typeof(AnimStateRecord), "anim-state"),
                (typeof(FxProbe), "fx-probe"),
                (typeof(LineFxProbe), "line-fx-probe"),
                (typeof(LineSetPositionsProbe), "line-positions-probe"),
                (typeof(SpriteEnableProbe), "sprite-probe"),
                (typeof(GunFireRecord), "gun-fire"),
                (typeof(BlockClawOnGun), "block-claw-on-gun"),
                (typeof(BloodSpawnRecord), "blood-spawn"),
                (typeof(ShellNoAttack), "shell-no-attack"),
                (typeof(ShellNoTalk), "shell-no-talk"),
                (typeof(ScreenShaderOverride), "screen-shader-override"),
                (typeof(ReplayScreenPassProbe), "screen-pass-probe"),
                (typeof(MinigameHandCapture), "minigame-hand-capture"),
                (typeof(HealthCloseBlock), "health-close-block"),
                (typeof(ChunkSleepPause), "chunksleep-pause"),
                (typeof(GcCollectProbe), "gc-collect-probe"),
                (typeof(BodyUpdateTimer), "body-update-timer"),
                (typeof(GameUpdateTimer), "game-update-timer"),
                (typeof(FluidSkipProbe), "fluid-skip-probe"),
                (typeof(ChunkScriptSkipProbe), "chunkscript-skip-probe"),
                (typeof(ModRemoteRagdollOff), "mod-remote-ragdoll-off"),
                (typeof(ModNetUpdateTimer), "mod-net-update-timer"),
                (typeof(ModUpdate2sTimer), "mod-update2s-timer"),
                (typeof(NetSubStepTimer), "net-substep-timer"),
                (typeof(ReplayWoundViewProbe), "woundview-probe"),
                (typeof(ReplayRKeyProbe), "rkey-probe"),
                (typeof(ReplayTalkerLimbHint), "talker-limb-hint"),
                (typeof(ReplaySettingsTabTracker), "settings-tab-tracker"),
                (typeof(TalkerForcePatch), "talker-force"),
                (typeof(TalkerTalkRecord), "talker-talk"),
                (typeof(GuardMeleeRecord), "guard-melee"),
                (typeof(ThreatMusicRecord), "threat-music"),
                (typeof(MusicPlayRecord), "music-play"),
                (typeof(MusicControlRecord), "music-ctl"),
                (typeof(ChatLogFilterPatch), "chat-log-filter"),
                (typeof(InstantiateNameProbe), "instantiate-name-probe"),
                (typeof(GuardPublishProbePatch), "guard-publish-probe"),
                (typeof(GuardPublishProbePatch.AfterSimProbe), "guard-aftersim-probe"),
                (typeof(TalkProbePatch), "talk-probe"),
                (typeof(GuardDeathProbePatch), "guard-death-probe"),
                (typeof(DestroyProbe), "destroy-probe"),
                (typeof(ReplayAchievementGuard.CheatWatch), "cheat-watch"),
                (typeof(ReplayAchievementGuard.BlockTryUnlock), "achievement-try-block"),
                (typeof(ReplayAchievementGuard.BlockDirectUnlock), "achievement-block"),
                (typeof(PeerDisconnectLog), "peer-disconnect-log"),
                (typeof(ShellVisualsBlock), "shell-visuals-block"),
                (typeof(ReplayOnscreenTalkPatch), "replay-onscreen-talk"),
                (typeof(ShellBodyFreeze), "shell-body-freeze"),
                (typeof(ReplayEndingGuard), "replay-ending-guard"),
                (typeof(ShellUnchipped), "shell-unchipped"),
                (typeof(SoundRecordPatch), "sound-record"),
                (typeof(PlushSqueakFilter), "plush-squeak-filter"),
                (typeof(SoundRecordClipPatch), "sound-record-clip"),
                (typeof(AnimLayerProbe), "anim-layers"),
                (typeof(InputBlockCollect), "input-block-collect"),
                (typeof(InputBlockAxis), "input-block-axis"),
                (typeof(InputBlockKeys), "input-block-keys"),
                (typeof(VisionFollowZoom), "vision-follow-zoom"),
            };

            foreach (var (type, name) in targets)
            {
                if (Disabled(name)) { ReplayLog.Info("patch: 跳过 " + name); continue; }
                if (!ReplayPlugin.Diagnostics && IsProbe(name)) continue;   // 诊断补丁默认不装
                try { harmony.PatchAll(type); Installed.Add(name); }
                catch (Exception e) { ReplayLog.Error("patch " + name + " failed: " + e.Message); }
            }

            if (!Disabled("turret-guards"))
            {
                // 每个补丁单独 try：一个类出错不能把整组（商人/炮塔保护）都拖下水
                var guards = new (Type type, string name)[]
                {
                    (typeof(SkipRegenWorld), "skip-regen"),
                    // 诊断探针已禁用：它们 patch 了 InstantiateWorld/GenerateWorld 的 MoveNext，
                    // 和模组的 FixWorldBlocks 转译、GenerateWorld 前缀冲突，会让模组的生成补丁 IL Compile Error
                    // → 完全进不了世界。诊断到此为止，不再挂着。
                    (typeof(TraderMeetGuard), "trader-meet"),
                    (typeof(TraderThreatenGuard), "trader-threaten"),
                    (typeof(TurretRemoteApplyScope), "turret-remote"),
                    (typeof(TurretShotGuard), "turret-shot"),
                    (typeof(ShotSendMessageGuard), "shot-sendmessage"),
                    (typeof(ShotBuildingHealthGuard), "shot-building-health"),
                };
                foreach (var g in guards)
                {
                    try
                    {
                        harmony.PatchAll(g.type);
                    }
                    catch (Exception e)
                    {
                        ReplayLog.Error("patch " + g.name + " failed: " + e.Message);
                    }
                }
                Installed.Add("turret-guards");
            }

            if (!Disabled("gen-probe"))
            {
                try { harmony.PatchAll(typeof(GenProbe)); Installed.Add("gen-probe"); }
                catch (Exception e) { ReplayLog.Error("patch gen-probe failed: " + e.Message); }
            }

            if (!Disabled("ambient-probe"))
            {
                try { harmony.PatchAll(typeof(AmbientProbe)); Installed.Add("ambient-probe"); }
                catch (Exception e) { ReplayLog.Error("patch ambient-probe failed: " + e.Message); }
            }

            if (!Disabled("death-hook"))
            {
                try { ReplayDeathHook.Install(harmony); Installed.Add("death-hook"); }
                catch (Exception e) { ReplayLog.Error("patch death-hook failed: " + e.Message); }
            }

            ReplayLog.Info("patch: installed=" + string.Join(",", Installed));
        }
    }
}