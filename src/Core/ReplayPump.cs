using System.Collections.Generic;
using System;
using System.Reflection;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Together.Replay
{
    /// <summary>
    /// 回放推进器。
    /// 录像是"服务器 → 客户端"的完整消息序列，所以回放 = 用保存的字节重新走一遍
    /// Net.InvokeClientMessage(...)。客户端自己会把地形、实体、UI 都建起来。
    /// </summary>
    internal static class ReplayPump
    {
        public static bool IsActive { get; private set; }
        public static bool IsPaused { get; private set; }
        public static float Speed { get; private set; } = 1f;

        /// <summary>录像里记的环境光档位（0=黑 1=暗 2=亮）；-1 = 旧录像没记。</summary>
        public static int AmbientSetting = -1;

        /// <summary>录像里记的 fullbright 状态；null = 没记。</summary>
        public static bool? FullBright;
        public static uint DurationMs => _reader?.DurationMs ?? 0;
        public static uint PositionMs => (uint)Math.Min(_clockMs, 4294967295.0);

        /// <summary>诊断：当前积压（地形保持队列 / 区块补写队列）。</summary>
        public static int PendingTerrainHold { get { try { return _terrainHoldQueue.Count; } catch { return 0; } } }
        public static int PendingChunks { get { try { return _chunkResend != null ? _chunkResend.Count : 0; } catch { return 0; } } }

        /// <summary>当前录像的关键帧时间点（毫秒），供时间轴打标记用。</summary>
        public static System.Collections.Generic.List<long> KeyframeTimes
        {
            get
            {
                var list = new System.Collections.Generic.List<long>();
                try
                {
                    if (_reader != null)
                        foreach (var k in _reader.Keyframes) list.Add(k.TimeMs);
                }
                catch { }
                return list;
            }
        }

        /// <summary>当前回放位置对应的源 tick（用于显示/调试/跳转）。</summary>
        public static long PositionTicks => (long)_clockTicks;

        /// <summary>注入一条"强制观战"消息，让客户端自己进入观战模式（不生成身体的话更好）。</summary>
        public static void InjectForceSpectator()
        {
            try
            {
                var w = new NetDataWriter();
                w.Put((byte)NetmsgId.CLIENT_forcespectator);
                ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(w.Data));
                ReplayLog.Info("replay: 已注入 CLIENT_forcespectator");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 注入观战消息失败 " + e.Message); }
        }

        /// <summary>录像里第一个关键帧记录的随机状态（用于校验回放时的 Random 是否一致）。</summary>
        public static bool TryGetFirstKeyframeRandom(out int r0, out int r1, out int r2, out int r3)
        {
            r0 = r1 = r2 = r3 = 0;
            if (_reader == null || _reader.Keyframes.Count == 0) return false;
            var kf = _reader.Keyframes[0];
            if (!kf.HasRandom) return false;
            r0 = kf.R0; r1 = kf.R1; r2 = kf.R2; r3 = kf.R3;
            return true;
        }
        public static string Path { get; private set; } = "";

        public static int DispatchedChunks { get; private set; }
        public static int DispatchedLes { get; private set; }
        public static int DispatchedBroadcast { get; private set; }

        static ReplayReader _reader;
        static ReplayRecord _pending;
        static bool _hasPending;
        static double _clockTicks;
        static double _clockMs;
        // 摊平投递：录的时候同一帧写进去的记录（dt=0）不能又在回放的一帧里全灌进去。
        // 区块消息尤其重（每条都会触发 tilemap 更新），单独限得更狠。
        const int MaxDispatchPerFrame = 300;
        // 2026-12-01：查卡顿时从 48 降到 8，但真正的卡顿是素材扫描 + TypeByName（已修）。
        // 8 太保守，回放补写 1000 块要 2 秒；取 24，配合 4ms 时间片兜底。
        const int MaxChunksPerFrame = 24;

        static bool _netClientInited;

        /// <summary>Net 被 ShutdownReset 时会清空消息接收器表，下次回放必须重新初始化。</summary>
        public static void OnNetShutdown()
        {
            if (_netClientInited) ReplayLog.Info("replay: 检测到网络关闭，下次回放将重建接收器");
            _netClientInited = false;
        }

        /// <summary>最近一次"版本不匹配被拒绝"的完整提示（UI 用来弹红字）。</summary>
        public static string RefuseMessage;
        public static float RefuseUntil;

        public static bool Begin(string path)
        {
            if (IsActive) Stop("rebegin");
            try
            {
                _reader = new ReplayReader(path);
            }
            catch (Exception e)
            {
                ReplayLog.Error("replay: 打不开 " + path + " -> " + e.Message);
                return false;
            }

            // 版本不一致直接拒绝：5.5.5 给 SyncInfo/SyncBody 加了新的 SyncVar，实体状态长度变了，
            // 旧录像读下去只会得到"玩家/怪物全消失 + 报 Not enough data"的坏画面。
            if (!ReplayPlugin.AllowVersionMismatch && VersionMismatch(out var vmWhy))
            {
                string needMod = Meta("mod"), needGame = Meta("game"), needLes = Meta("les");
                string advice = ReplayText.IsEnglish
                    ? "This recording was made with Casualties: Together " + needMod
                      + " (game " + needGame + ", LES " + needLes + "); current is "
                      + ReplayVersion.ModVersion + " (game " + ReplayVersion.GameVersion
                      + ", LES " + ReplayVersion.LesVersion + "). "
                      + "Switch the multiplayer mod back to the recorded version to play it; "
                      + "or set Playback/AllowVersionMismatch=true in BepInEx/config/casualties.together.replay.cfg "
                      + "to force playback (entities may be missing or garbled)."
                    : "这段录像录制于 Casualties: Together " + needMod
                      + "（游戏 " + needGame + "，LES " + needLes + "）；当前是 "
                      + ReplayVersion.ModVersion + "（游戏 " + ReplayVersion.GameVersion
                      + "，LES " + ReplayVersion.LesVersion + "）。"
                      + "请把多人模组换回录制时的版本再播放；"
                      + "或在 BepInEx/config/casualties.together.replay.cfg 把 Playback/AllowVersionMismatch 设为 true 强行播放（会缺实体/错乱）。";
                ReplayLog.Error("replay: 录像版本不匹配，已拒绝播放。需要模组 " + needMod
                    + "（游戏 " + needGame + "，LES " + needLes + "），当前 " + ReplayVersion.ModVersion);
                ReplayLog.Warn("replay: " + advice);
                RefuseMessage = advice;
                RefuseUntil = Time.unscaledTime + 12f;
                try { ReplayRecordUi.SourceMismatch = vmWhy; } catch { }
                try
                {
                    ReplayRecordUi.SetStatus(ReplayText.IsEnglish
                        ? "Needs mod " + needMod + " (current " + ReplayVersion.ModVersion + "), playback refused"
                        : "需要模组 " + needMod + "（当前 " + ReplayVersion.ModVersion + "），已拒绝播放");
                }
                catch { }
                try { _reader.Dispose(); } catch { }
                _reader = null;
                Path = "";
                return false;
            }

            // v7.7 起录像里带 Fx[29] 生成事件（epoch/layer/生成起止），回放用状态机对齐；
            // 旧文件没有事件 → Enabled=false，退回原来的启发式。
            try { ReplayGenState.Enabled = _reader.MinorVersion >= 7; } catch { }

            // meta 的 bootstrap 字段历史上会骗人（录制端的静态标志没清），所以按内容判定。
            HasBootstrapRecord = ScanBootstrapRecord();
            try { ReplayLayerScan.Start(_reader != null ? _reader.Path : null); } catch { }
            if (!HasBootstrapRecord)
            {
                bool inWorldNow = false;
                try { var w0 = WorldGeneration.world; inWorldNow = w0 != null && w0.worldExists; } catch { }

                if (!inWorldNow)
                {
                    ReplayLog.Error("replay: 这个录像里没有世界引导（录制时没抓到「开局公告/世界种子」），"
                        + "从主菜单播不了 —— 客户端没有世界可建，只会在空场景里空转。"
                        + "请先进入一局游戏再播，或换一份带引导的录像。");
                    try { ReplayRecordUi.SetStatus("这个录像没有世界引导，无法从主菜单播放"); } catch { }
                    try { _reader.Dispose(); } catch { }
                    _reader = null;
                    Path = "";
                    return false;
                }
                ReplayLog.Warn("replay: 这个录像没有世界引导，只能用当前世界里已有的地形/实体播放（画面可能与录像不一致）");
            }

            Path = path;
            _chunkCache.Clear();
            ReplayClimbablesApply.Reset();
            InitialLoadDone = false;
            BackfillDone = 0;
            _initialHoldStart = 0f;
            _initialIdleAt = 0f;
            _chunkWorldRef = null;
            _chunkResend = null;
            _wasGenerating = false;
            _terrainHoldQueue.Clear();
            _terrainReady = false;
            _terrainHoldAt = 0f;
            StartedAtRealtime = Time.realtimeSinceStartup;
            DispatchedChunks = 0; DispatchedLes = 0; DispatchedBroadcast = 0;
            if (_reader.Meta.TryGetValue("sky", out var skyHex) && skyHex != "none" && skyHex.Length == 6)
            {
                try
                {
                    var col = new Color(
                        Convert.ToInt32(skyHex.Substring(0, 2), 16) / 255f,
                        Convert.ToInt32(skyHex.Substring(2, 2), 16) / 255f,
                        Convert.ToInt32(skyHex.Substring(4, 2), 16) / 255f, 1f);
                    float rain = 0f;
                    if (_reader.Meta.TryGetValue("rain", out var rs)) float.TryParse(rs, out rain);
                    ReplayMode.SetRecordedSky(col, rain);
                }
                catch { }
            }
            if (_reader.Meta.TryGetValue("biome", out var biomeStr) && int.TryParse(biomeStr, out var biomeVal))
            {
                ReplayMode.SetRecordedBiome(biomeVal);

                // 从"正在玩的第 5 层"直接开回放时，世界还停在现场；先把层号拨回录像开局层，
                // 否则客户端会用第 5 层的状态去生成第 0 层的地形。
                if (biomeVal >= 0)
                {
                    try
                    {
                        var w0 = WorldGeneration.world;
                        if (w0 != null && w0.worldExists && w0.biomeDepth != biomeVal)
                        {
                            ReplayLog.Info("replay: 开局层号重置 " + w0.biomeDepth + " -> " + biomeVal);
                            w0.biomeDepth = biomeVal;
                        }
                    }
                    catch { }
                }
            }

            // 环境光档位 / fullbright 是运行设置，不在场景数据里；不还原的话回放默认是全黑
            AmbientSetting = -1;
            if (_reader.Meta.TryGetValue("ambient", out var ambStr) && int.TryParse(ambStr, out var ambVal)) AmbientSetting = ambVal;
            FullBright = null;
            if (_reader.Meta.TryGetValue("fullbright", out var fbStr)) FullBright = fbStr == "1";

            _reader.Restart();
            _hasPending = false;
            _clockTicks = 0;
            _clockMs = 0;
            BootstrapDone = false;
            IsPaused = false;
            Speed = 1f;
            IsActive = true;

            // 回放不是真实对局：开播前把正在进行的录制停掉，别产出"回放内容的录像"
            if (ReplayRecorder.IsRecording)
            {
                ReplayLog.Info("replay: 开始回放，先停掉正在进行的录制");
                try { ReplayRecorder.Stop(); } catch (Exception ex) { ReplayLog.Warn("replay: 停止录制失败 " + ex.Message); }
            }

            ReplayMode.Enter();
            ReplaySpectator.ResetCamera();   // 跳转/重开：相机不能继续停在上一段录像的自由相机位置
            ReplayCrystalsApply.Reset();     // 上一段录像缓存的水晶颜色不能套到这一份上
            ReplayTradersApply.Reset();      // 商人状态缓存同样要清
            ReplayGenState.Reset();          // 生成状态机清空

            // 让 Net 以一个"已连接的客户端"身份启动，复用原版客户端管线。
            ReplayBridge.Init();
            if (!ReplayBridge.Ready)
            {
                ReplayLog.Error("replay: 反射桥没建起来，无法启动（见上面的 bridge: 日志）");
                IsActive = false;
                ReplayMode.Exit();
                return false;
            }

            try
            {
                // 重载场景后 Net 里还留着旧的 ClientEntityManager，再次初始化会抛
                // "EntityManager already exists!"。先彻底重置一次。
                if (ReplayBridge.ClientEntityManager != null)
                {
                    bool cleared = ReplayBridge.ClearClientManager();
                    ReplayLog.Info("replay: 清理残留 EntityManager " + (cleared ? "成功" : "失败"));
                    if (!cleared)
                    {
                        ReplayBridge.CallShutdownReset();
                        ReplayLog.Warn("replay: 回退到 ShutdownReset");
                    }
                    _netClientInited = false;   // 接收器表也一并重建
                }

                // 场景重载不一定清掉 ScavPlayer（有些是 DontDestroyOnLoad），
                // 不清就会每 seek 一次多出一对空壳玩家。
                // 注意：不能放在上面那个 if 里面——seek 前我们已经把 ClientEntityManager 销毁了，
                // 这里往往是 null，导致"只有第一次能清、之后全残留"。
                try
                {
                    int killed = ReplayBridge.DestroyAllPlayers();
                    if (killed > 0) ReplayLog.Info("replay: 清理残留玩家对象 " + killed + " 个");
                }
                catch (Exception e) { ReplayLog.Warn("replay: 清理残留玩家失败 " + e.Message); }

                ReplayBridge.SetType(Net.NetType.Client);
                ReplayBridge.SetTransport(new ReplayTransport());

                if (!_netClientInited)
                {
                    // _RegisterClientReceivers 用 Dictionary.Add：注册过了会抛异常，
                    // 但那种情况下接收器本来就在，继续跑即可，不能因此中断回放。
                    try
                    {
                        ReplayBridge.TransportCreated(Net.NetType.Client);
                        _netClientInited = true;
                        ReplayLog.Info("replay: 客户端接收器已注册");
                    }
                    catch (Exception e)
                    {
                        _netClientInited = true;
                        ReplayLog.Warn("replay: 接收器注册抛异常（可能已存在），继续：" + e.GetType().Name);
                    }
                }

                ReplayBridge.OnTransportConnected();
            }
            catch (Exception e)
            {
                ReplayLog.Error("replay: 初始化失败 " + e);
                Stop("init-failed");
                return false;
            }

            // 关键：改掉客户端 playerId（默认 0），否则会和录像里的主机玩家 id 撞车，
            // 游戏会把那具身体当成自机（HUD/输入/相机全部认它）。
            // playerId 要等 ClientEntityManager 建好才能改，放到 Tick 里重试
            _playerIdApplied = false;

            // 让客户端的仿真 tick 与录像里的服务端一致。
            // 注意：SetTickrate 会重建内部计时状态，值相同就别调（否则可能每帧 NRE）。
            int want = Math.Max(1, _reader.TickRate);
            int have = ReplayBridge.ClientTickrate;
            if (have != want)
            {
                if (ReplayBridge.SetClientTickrate((byte)want))
                    ReplayLog.Info("replay: 客户端 tickrate " + have + " -> " + want);
                else
                    ReplayLog.Warn("replay: 设置客户端 tickrate 失败，保持 " + have);
            }
            else
            {
                ReplayLog.Info("replay: 客户端 tickrate 已是 " + have + "，无需调整");
            }

            CheckCompatibility();

            // 自动跳过"大厅等待"：从第一条 开局公告/种子公告 附近开始播，
            // 复用静默快进机制（仍然会把引导消息投递一遍，只是不按真实时间等）。
            try
            {
                uint skip = ResolveGameStartMs();
                if (skip > 3000 && skip < _reader.DurationMs)
                {
                    _seeking = true;
                    _seekTargetMs = skip;
                    ReplayLog.Info("replay: 自动跳过开头等待，直接从 " + (skip / 1000) + "s 开始");
                }
            }
            catch { }

            ReplayMode.ScheduleDump(3f);
            ReplayLog.Info("replay: 开始播放 " + path + " 时长 " + (_reader.DurationMs / 1000)
                + "s  格式 " + _reader.FormatText + "  关键帧 " + _reader.Keyframes.Count);
            return true;
        }

        /// <summary>
        /// 版本兼容性检查：录像里的实体包是原始字节，游戏/mod/LES 版本变了就可能解析错位。
        /// 这里只警告，不阻止播放（地形和大部分状态通常仍然正确）。
        /// </summary>
        static void CheckCompatibility()
        {
            try
            {
                if (_reader == null) return;

                string rMod = Meta("mod"), rGame = Meta("game"), rLes = Meta("les");
                string cMod = ReplayVersion.ModVersion, cGame = ReplayVersion.GameVersion, cLes = ReplayVersion.LesVersion;

                var diffs = new System.Collections.Generic.List<string>();
                if (!string.IsNullOrEmpty(rMod) && rMod != cMod) diffs.Add("mod " + rMod + " -> " + cMod);
                if (!string.IsNullOrEmpty(rGame) && rGame != cGame) diffs.Add("game " + rGame + " -> " + cGame);
                if (!string.IsNullOrEmpty(rLes) && rLes != cLes) diffs.Add("les " + rLes + " -> " + cLes);

                if (diffs.Count == 0)
                {
                    ReplayLog.Info("replay: 版本一致 (mod=" + cMod + " game=" + cGame + " les=" + cLes + ")");
                    return;
                }

                string msg = "replay: 版本不一致 [" + string.Join(", ", diffs) + "] —— 实体/动画可能出现错位，地形与物品通常正常";
                ReplayLog.Warn(msg);
                try { ReplayRecordUi.SourceMismatch = string.Join(" / ", diffs); } catch { }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 版本检查失败 " + e.Message); }
        }

        /// <summary>meta 里的 mod/game/les 版本和当前不一致时返回 true，并给出差异说明。</summary>
        static bool VersionMismatch(out string why)
        {
            why = null;
            try
            {
                var d = new System.Collections.Generic.List<string>();
                string rMod = Meta("mod"), rGame = Meta("game"), rLes = Meta("les");
                if (!string.IsNullOrEmpty(rMod) && rMod != ReplayVersion.ModVersion)
                    d.Add("mod " + rMod + " -> " + ReplayVersion.ModVersion);
                if (!string.IsNullOrEmpty(rGame) && rGame != ReplayVersion.GameVersion)
                    d.Add("game " + rGame + " -> " + ReplayVersion.GameVersion);
                if (!string.IsNullOrEmpty(rLes) && rLes != ReplayVersion.LesVersion)
                    d.Add("les " + rLes + " -> " + ReplayVersion.LesVersion);
                if (d.Count == 0) return false;
                why = string.Join(", ", d);
                return true;
            }
            catch { return false; }
        }

        static string Meta(string key)
        {
            string v;
            return _reader.Meta.TryGetValue(key, out v) ? v : null;
        }

        /// <summary>这份录像里是否真的存在世界引导记录（开局公告 / 世界种子）。meta 不可信，按内容判定。</summary>
        public static bool HasBootstrapRecord { get; private set; }

        /// <summary>开局扫一遍文件，把背景墙装饰（Fx 19）存成状态——它不按时间事件重放。</summary>
        static void ScanWallholes()
        {
            _wallholesByBiome.Clear();
            _climbByBiome.Clear();
            if (_reader == null) return;
            try
            {
                _reader.Restart();
                int budget = 200000;
                while (budget-- > 0 && _reader.TryRead(out var r))
                {
                    if (r.Kind == ReplayKind.Fx && r.Length > 5 && r.Data != null)
                    {
                        // 状态类记录：开局扫一遍直接存下来，不依赖时间轴投递（投递路径上实测会丢）
                        if (r.Data[0] == 24 || r.Data[0] == 19)
                        {
                            int b = BitConverter.ToUInt16(r.Data, 3);
                            if (!_wallholesByBiome.ContainsKey(b))
                            {
                                _wallholesByBiome[b] = r.Data;
                                ReplayLog.Info("replay: 预读到背景墙装饰（层 " + b + "，t=" + (r.TimeMs / 1000) + "s，"
                                    + BitConverter.ToUInt16(r.Data, 1) + " 个）");
                            }
                        }
                        else if (r.Data[0] == 30)
                        {
                            int b = BitConverter.ToInt16(r.Data, 3);
                            if (!_climbByBiome.ContainsKey(b))
                            {
                                _climbByBiome[b] = r.Data;
                                ReplayLog.Info("replay: 预读到攀爬实体（层 " + b + "，t=" + (r.TimeMs / 1000) + "s，"
                                    + BitConverter.ToUInt16(r.Data, 1) + " 条）");
                            }
                        }
                    }
                    if (r.TimeMs > 900000) break;   // 换层后的墙洞/绳子可能在很后面，别再 120 秒截断
                }
            }
            catch { }
            finally { try { _reader.Restart(); } catch { } }
        }

        static bool ScanBootstrapRecord()
        {
            if (_reader == null) return false;
            try
            {
                _reader.Restart();

                // 扫描窗口：默认 30 秒，但如果录制是在"还没开局"的时候就开始的，
                // 开局公告要等开局才发（本机实测一份是 t=97.8s），必须按 gamestart_ms 放宽。
                // 之前写死 30 秒，导致这类"先挂机后开局"的录像被误判成"没有引导"。
                long window = 30000;
                string gs;
                if (_reader.Meta.TryGetValue("gamestart_ms", out gs) && long.TryParse(gs, out long gmv) && gmv > 0)
                    window = Math.Max(window, gmv + 15000);

                int budget = 2000000;
                while (budget-- > 0 && _reader.TryRead(out var r))
                {
                    if (r.TimeMs > window) break;
                    if (r.Kind != ReplayKind.Broadcast && r.Kind != ReplayKind.Unicast) continue;
                    if (r.Length <= 0 || r.Data == null) continue;
                    byte id = r.Data[0];
                    if (id == (byte)NetmsgId.StartGameAnnouncement || id == (byte)NetmsgId.GenerateWorld_SeedAnnounce)
                    {
                        ReplayLog.Info("replay: 引导记录在 t=" + (r.TimeMs / 1000.0).ToString("0.0") + "s（扫描窗口 "
                            + (window / 1000) + "s）");
                        return true;
                    }
                }
            }
            catch { }
            finally { try { _reader?.Restart(); } catch { } }
            return false;
        }

        /// <summary>第一条"开局/种子公告"的时间（毫秒）；找不到返回 0。</summary>
        static uint ResolveGameStartMs()
        {
            if (_reader == null) return 0;

            string s;
            if (_reader.Meta.TryGetValue("gamestart_ms", out s) && uint.TryParse(s, out uint meta) && meta > 0)
                return meta > 1000 ? meta - 1000 : meta;

            // 老文件没有 meta：从头扫一小段找公告
            try
            {
                _reader.Restart();
                uint found = 0;
                int budget = 300000;   // 最多扫 30 万条，防止超大文件全扫
                long savePos = _reader.PositionTicks;
                while (budget-- > 0 && _reader.TryRead(out var rec))
                {
                    if (rec.Kind != ReplayKind.Broadcast && rec.Kind != ReplayKind.Unicast) continue;
                    var data = rec.Data;
                    if (data == null || data.Length < 1) continue;
                    byte id = data[0];
                    if (id == (byte)NetmsgId.StartGameAnnouncement || id == (byte)NetmsgId.GenerateWorld_SeedAnnounce)
                    {
                        found = rec.TimeMs;
                        break;
                    }
                }
                _reader.SeekToTime(0);
                return found > 1000 ? found - 1000 : found;
            }
            catch { return 0; }
        }

        // 按层（biomeDepth）分别保存：换层后要用对应层的那份，取"最后一条"会把第 0 层的墙洞/绳子带到深层
        static readonly Dictionary<int, byte[]> _wallholesByBiome = new Dictionary<int, byte[]>();
        static readonly Dictionary<int, byte[]> _climbByBiome = new Dictionary<int, byte[]>();
        static bool _scanOnlyClimb;
        static int _climbLogs;
        static int _customFxLogs;
        static int _byte30Logs;

        /// <summary>换层/世界重建后按当前层重放攀爬实体。</summary>
        public static void ReapplyClimbablesForCurrentBiome()
        {
            try
            {
                var w = WorldGeneration.world;
                int cur = w != null ? w.biomeDepth : -1;
                byte[] cd;
                if (cur >= 0 && (cd = ReplayLayerScan.ClimbablesFor(cur)) != null)
                    ReplayClimbablesApply.Apply(cd);
            }
            catch { }
        }

        /// <summary>世界（重）建好后补一次背景墙装饰：它是状态，不是事件。</summary>
        public static void ReapplyWallholes()
        {
            try
            {
                var w = WorldGeneration.world;
                int cur = w != null ? w.biomeDepth : -1;
                byte[] data;
                if (cur >= 0 && (data = ReplayLayerScan.WallholesFor(cur)) != null)
                {
                    ReplayWallholesApply.Apply(data);
                    return;
                }
                // 当前层没有墙洞记录：清掉上一层留下的（避免第 0 层的洞铺到深层）
                ReplayWallholesApply.Apply(null);
            }
            catch { }
        }

        public static void Stop(string reason)
        {
            if (!IsActive) return;
            IsActive = false;
            ReplayMode.Exit();
            try { _reader?.Dispose(); } catch { }
            _reader = null;
            try { ReplayLayerScan.Stop(); } catch { }
            _hasPending = false;
            try { ReplayMusic.Clear(); } catch { }
            ReplayLog.Info("replay: 停止 (" + reason + ")");
        }

        static bool _seeking;
        static uint _seekTargetMs;
        static bool _restartPending;
        static float _restartNotBefore;
        static uint _restartTargetMs;
        static float _seekRequestedAt;
        static float _lastSceneLoadedAt = -1f;
        static bool _sceneHooked;

        static void HookSceneLoaded()
        {
            if (_sceneHooked) return;
            _sceneHooked = true;
            try
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += (s, m) =>
                {
                    _lastSceneLoadedAt = Time.realtimeSinceStartup;
                };
            }
            catch (Exception e) { ReplayLog.Warn("replay: 挂 sceneLoaded 失败 " + e.Message); }
        }


        /// <summary>关键引导消息（StartGameAnnouncement / 世界种子）是否已经投递过。</summary>
        public static bool BootstrapDone { get; private set; }

        /// <summary>本次播放开始时的 realtime（用于统计加载耗时）。</summary>
        public static float StartedAtRealtime { get; private set; }
        static bool _justAnnounced;

        static bool _waitingForWorld;
        static float _waitStarted;

        // 引导后先只投递“地形相关”记录（种子/区块/生成事件），其它记录排队，
        // 等第一批地形铺好再按顺序补发——避免“地形还没生成就开播”。
        static readonly System.Collections.Generic.List<ReplayRecord> _terrainHoldQueue =
            new System.Collections.Generic.List<ReplayRecord>();
        static bool _terrainReady;
        static float _terrainHoldAt;
        static bool _wasTerrainHold;
        static float _nextHealthCheck;

        /// <summary>引导消息投递完后，等客户端真正建出世界再继续，避免开头消息打进空场景。</summary>
        static bool _gateUsed;   // 只在开局等待一次；换层时的种子公告不能再拦

        static bool WorldGate()
        {
            if (!_waitingForWorld) return false;

            bool ready = false;
            try
            {
                var w = WorldGeneration.world;
                ready = w != null && w.worldExists;
            }
            catch { }

            float waited = Time.realtimeSinceStartup - _waitStarted;
            if (ready)
            {
                _waitingForWorld = false;
                _gateUsed = true;
                ReplayLog.Info("replay: 世界已就绪，继续投递（等待 " + waited.ToString("0.0") + "s）");
                return false;
            }
            if (waited > 45f)
            {
                _waitingForWorld = false;
                _gateUsed = true;
                ReplayLog.Warn("replay: 等世界就绪超时 45s，继续投递（可能丢帧）");
                return false;
            }
            return true;   // 继续等，不推进时钟
        }

        /// <summary>只投递地形/生成相关记录，其它记录排队；地形铺好（或超时）后放行。</summary>
        static void DrainTerrainUntilReady()
        {
            if (_terrainHoldAt <= 0f) _terrainHoldAt = Time.realtimeSinceStartup;

            // 生成状态机也要推进，否则缓冲批次永远等不到“生成结束”
            try { ReplayGenState.Tick(); } catch { }

            // 只处理"开局附近"这一小段（8 秒窗口），绝不能让地形块把时钟带到录像尾部——
            // 录像里整段都有区块快照，无限制地读会把整段直接跳完。
            float limit = (float)(_clockMs + 20000.0);   // 开局全量地形记录跨度约 8~14 秒，留 20 秒

            int budget = 400;
            // 时间片：这里以前一帧最多投递 400 条（地形+生成记录），实测单帧 150~220ms，
            // 表现就是开局阶段每隔一会儿卡一大下。摊到多帧。
            float __drainStart = Time.realtimeSinceStartup;
            while (budget-- > 0)
            {
                if ((Time.realtimeSinceStartup - __drainStart) * 1000f > Mathf.Max(2f, ReplayPlugin.DispatchSliceMs)) break;
                if (!_hasPending)
                {
                    if (!_reader.TryRead(out _pending)) { MarkTerrainReady(); return; }
                    _hasPending = true;
                }

                var rec = _pending;
                if (rec.TimeMs > limit) { MarkTerrainReady(); return; }   // 超出窗口：交给正常播放
                bool terrainish = rec.Kind == ReplayKind.Chunk
                    || (rec.Kind == ReplayKind.Fx && rec.Length >= 6 && rec.Data[0] == 29)
                    || (((rec.Kind == ReplayKind.Broadcast || rec.Kind == ReplayKind.Unicast) && rec.Length > 0)
                        && (rec.Data[0] == (byte)NetmsgId.GenerateWorld_SeedAnnounce
                            || rec.Data[0] == (byte)NetmsgId.CLIENT_Announce_RegenerateWorld
                            || rec.Data[0] == (byte)NetmsgId.CLIENT_Announce_LayerModifier
                            || rec.Data[0] == (byte)NetmsgId.StartGameAnnouncement));

                _hasPending = false;
                // 世界还没实例化时喂区块会被客户端丢弃（receiver 直接 return），先排队
                if (rec.Kind == ReplayKind.Chunk && !WorldReadyForChunks())
                {
                    var copy0 = new byte[rec.Length];
                    Array.Copy(rec.Data, copy0, rec.Length);
                    rec.Data = copy0;
                    _terrainHoldQueue.Add(rec);
                    continue;
                }
                if (terrainish)
                {
                    if (rec.Kind == ReplayKind.Chunk) DispatchedChunks++;
                    Dispatch(rec);   // 注意：不推进时钟，否则会被区块快照带到未来
                }
                else
                {
                    var copy = new byte[rec.Length];
                    Array.Copy(rec.Data, copy, rec.Length);
                    rec.Data = copy;
                    _terrainHoldQueue.Add(rec);
                }

                if (DispatchedChunks > 0 && !ReplayGenState.Generating && ReplayGenState.PendingCount == 0)
                {
                    MarkTerrainReady();
                    return;
                }
                if (Time.realtimeSinceStartup - _terrainHoldAt > 20f)
                {
                    ReplayLog.Warn("replay: 等地形超时 20s，先继续播放（队列 " + _terrainHoldQueue.Count + " 条）");
                    MarkTerrainReady();
                    return;
                }
            }
        }

        static bool WorldReadyForChunks()
        {
            try
            {
                var w = Together.WorldChunkSync.world;
                if (w == null) return false;
                return !Together.WorldChunkSync.instantiatingWorld;
            }
            catch { return false; }
        }

        /// <summary>抽 64 个点看世界方块非零率；用于发现“区块全被丢弃/世界被清空”。</summary>
        public static int WorldSampleNonZeroPublic => WorldSampleNonZero();

        static int WorldSampleNonZero()
        {
            try
            {
                var wb = Together.WorldChunkSync.worldBlocks;
                if (wb == null) return 0;
                int wx = wb.GetLength(0), wy = wb.GetLength(1);
                int nz = 0;
                for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                    if (wb[(i * wx / 8) + wx / 16, (j * wy / 8) + wy / 16] != 0) nz++;
                return nz;
            }
            catch { return 0; }
        }

        public static bool TerrainReadyPublic => !ReplayGenState.Enabled || _terrainReady;

        static void MarkTerrainReady()
        {
            if (_terrainReady) return;
            _terrainReady = true;
            ReplayLog.Info("replay: 地形就绪，开始播放（排队记录 " + _terrainHoldQueue.Count + " 条）");
            // 攀爬实体是按“状态”预读出来的，这里先放一次；补跑摆完后再校正一次。
            try
            {
                var w = WorldGeneration.world;
                int cur = w != null ? w.biomeDepth : -1;
                byte[] cd;
                if (cur >= 0 && (cd = ReplayLayerScan.ClimbablesFor(cur)) != null) ReplayClimbablesApply.Apply(cd);
            }
            catch { }
        }

        /// <summary>排队记录按时间顺序等时钟赶上再补发；队列没清空之前不读新记录，保证顺序。</summary>
        static bool TryDispatchQueued()
        {
            if (_terrainHoldQueue.Count == 0) return false;
            float __qs = Time.realtimeSinceStartup;
            int n = 0;
            while (_terrainHoldQueue.Count > 0 && _terrainHoldQueue[0].TimeMs <= _clockMs && n < 300)
            {
                if ((Time.realtimeSinceStartup - __qs) * 1000f > Mathf.Max(1f, ReplayPlugin.DispatchSliceMs)) break;
                var rec = _terrainHoldQueue[0];
                _terrainHoldQueue.RemoveAt(0);
                if (rec.Kind == ReplayKind.Chunk) DispatchedChunks++;
                Dispatch(rec);
                n++;
            }
            return _terrainHoldQueue.Count > 0;   // 还没清完
        }

        static bool _playerIdApplied;

        /// <summary>客户端 manager 建好后立刻改 playerId，避免与录像玩家 id 撞车（否则会被当成自机）。</summary>
        static void EnsurePlayerId()
        {
            if (_playerIdApplied) return;
            if (ReplayBridge.ClientEntityManager == null) return;
            if (ReplayBridge.SetClientPlayerId(200))
            {
                _playerIdApplied = true;
                ReplayLog.Info("replay: 客户端 playerId 已设为 " + ReplayBridge.ClientPlayerId);
            }
        }

        static float _gunPoseAt;

        /// <summary>拿着枪的玩家常驻持枪动画参数，避免攻击动画走成"挥爪"。</summary>
        static void SyncGunPose()
        {
            if (Time.unscaledTime < _gunPoseAt) return;
            _gunPoseAt = Time.unscaledTime + 0.25f;

            try
            {
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var bd = kv.Value != null ? kv.Value.body : null;
                    if (bd == null || bd.armsAnimator == null) continue;

                    var held = bd.GetItem(bd.handSlot);
                    bool gun = held != null && held.GetComponent<GunScript>() != null;
                    try { bd.armsAnimator.SetBool("gun", gun); } catch { }
                }
            }
            catch { }
        }

        static string _pumpPath = "normal";

        public static void Tick()
        {
            try { ReplayLayerScan.Tick(); } catch { }
            float __t0 = Time.realtimeSinceStartup;
            _pumpPath = "normal";
            try { TickBody(); }
            finally
            {
                try
                {
                    float ms = (Time.realtimeSinceStartup - __t0) * 1000f;
                    if (ms > 30f)
                        ReplayLog.Warn("pump: Tick " + ms.ToString("0") + "ms path=" + _pumpPath
                            + " paused=" + IsPaused + " cq=" + _chunkQueue.Count
                            + " rs=" + (_chunkResend != null ? _chunkResend.Count : 0)
                            + " th=" + _terrainHoldQueue.Count);
                }
                catch { }
            }
        }

        static void TickBody()
        {
            ReplayTracer.Tick();
            SyncGunPose();     // 过期弹道线即使回放结束也要清掉

            // 音乐会因为换场景（Begin/Seek 重载）被重建，所以每帧检查"该放的那首还在不在"；
            // 世界就绪后如果还是静默，就按原版 FinishWorldGeneration 的行为补一首。
            if (IsActive)
            {
                try { ReplayMusic.TickApply(); } catch { }
                try
                {
                    var w0 = WorldGeneration.world;
                    if (w0 != null && w0.worldExists
                        && string.Equals(SceneManager.GetActiveScene().name, "SampleScene", StringComparison.OrdinalIgnoreCase))
                        ReplayMusic.EnsurePlaying();
                }
                catch { }
            }
            _ptMusic = Time.realtimeSinceStartup;

            if (!IsActive || _reader == null) { _pumpPath = "inactive"; return; }
            _pt0 = Time.realtimeSinceStartup;
            EnsurePlayerId();

            // 地形数组一旦被重建（换层 / 晚加入的玩家触发 world clear），把缓存里的块整体重放一遍；
            // 否则已经消费掉的地形记录不会再来，画面就是空的。
            try
            {
                var wb = Together.WorldChunkSync.worldBlocks;
                if (!ReferenceEquals(wb, _chunkWorldRef))
                {
                    _chunkWorldRef = wb;
                    if (_chunkCache.Count > 0)
                    {
                        BuildResendQueue();
                        if (_chunkResendLogs++ < 8)
                            ReplayLog.Info("replay: 地形数组被重建，重放 " + (_chunkResend != null ? _chunkResend.Count : 0) + " 个区块");
                    }
                }

                // 客户端在一局里又跑了一次世界生成（模组 join / 换层的本地生成，worldgenParams=null
                // 会用别的种子生成另一张图），生成结束的瞬间把本地图覆盖回来。
                bool genNow = false;
                try { var w3 = WorldGeneration.world; genNow = w3 != null && w3.generatingWorld; } catch { }
                if (_wasGenerating && !genNow && (_chunkResend == null || _chunkResend.Count == 0)
                    && Time.unscaledTime >= _nextChunkResend)
                {
                    _nextChunkResend = Time.unscaledTime + 5f;   // 一次补写 1024 块要摊开，别连着触发
                    BuildResendQueue();
                    if (_chunkResendLogs++ < 8)
                        ReplayLog.Info("replay: 世界重新生成结束，补写地形 " + (_chunkResend != null ? _chunkResend.Count : 0) + " 个区块");
                }
                _wasGenerating = genNow;

                if (_chunkResend != null && _chunkResend.Count > 0 && !_seeking)
                {
                    int n = 0;
                    while (_chunkResend.Count > 0 && n < 16)
                    {
                        var d = _chunkResend.Dequeue();
                        try { ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(d)); } catch { }
                        n++;
                    }
                }
            }
            catch { }

            // 快进期间不要等世界：世界正是靠快进投递的记录建出来的
            if (!_seeking && WorldGate()) { _pumpPath = "world-gate"; return; }

            // 开局一次性把初始地形写完再开始播（只做一次，不涉及换层）：
            // 否则 2048 条区块记录会在前 20 秒里边播边覆盖，看起来像"区块被替换"。
            // 换层开始时重置“预灌计时”，否则会沿用开局的时间直接超时
            if (ReplayGenState.TerrainHold && !_wasTerrainHold) _terrainHoldAt = 0f;
            _wasTerrainHold = ReplayGenState.TerrainHold;

            if (!_seeking && BootstrapDone && ReplayGenState.Enabled && (!_terrainReady || ReplayGenState.TerrainHold))
            {
                _pumpPath = "terrain-hold";
                DrainTerrainUntilReady();
                return;
            }

            // 静默快进：从关键帧一路灌到目标时间（不按真实时间等）
            if (_seeking)
            {
                int seekBudget = 4000;
                while (seekBudget-- > 0)
                {
                    if (!_hasPending)
                    {
                        if (!_reader.TryRead(out _pending)) { _seeking = false; IsActive = false; return; }
                        _hasPending = true;
                    }
                    if (_pending.TimeMs > _seekTargetMs)
                    {
                        // 追到了：这一条留在缓冲里，恢复按时间播
                        _seeking = false;
                        _clockMs = _seekTargetMs;
                        ReplayLog.Info("replay: 已跳到 " + (_seekTargetMs / 1000) + "s"
                    + "（快进耗时 " + ((int)(Time.realtimeSinceStartup * 1000) - _seekStartMs) + "ms"
                    + "，投递 " + _seekDispatched + " 条）");
                        return;
                    }
                    _clockMs = _pending.TimeMs;
                    _clockTicks = _reader.PositionTicks - 1;
                    _seekDispatched++;
                    if (_pending.Kind == ReplayKind.Chunk) DispatchedChunks++;
                    else if (_pending.Kind == ReplayKind.Les) DispatchedLes++;
                    else if (_pending.Kind == ReplayKind.Broadcast) DispatchedBroadcast++;
                    Dispatch(_pending);
                    _hasPending = false;
                }
                return;
            }
            // 卡顿采集
            // 地形没铺完就冻结时钟：液体/实体记录先不投递，否则"地形还没好，液体先流走"、轴也会乱。
            // 生成状态机负责缓冲区块；v7.7 不再冻结时钟——开局生成要等种子公告，
            // 冻结时钟会把种子挡在外面（实测卡死在 clock=5.3s）。
            try { ReplayGenState.Tick(); } catch { }
            bool terrainHold = !ReplayGenState.Enabled && ReplayPlugin.FreezeUntilTerrain && _chunkQueue.Count > 0;
            if (!terrainHold && !_seeking) terrainHold = InitialLoadHold();
            int chunkQueueBudget = terrainHold ? 100000 : MaxChunksPerFrame;
            float tickStart = Time.realtimeSinceStartup;
            int nLes = 0, nBc = 0, nChunk = 0, nOther = 0;

            // 节奏按"真实毫秒"走：TPS 波动被原样还原（录的时候卡了 5 秒，回放也卡 5 秒）。
            // tick 只用来定位、显示与跳转。
            if (!IsPaused && !terrainHold)
            {
                double dt = Time.unscaledDeltaTime;
                _clockMs += dt * 1000.0 * Speed;
                _clockTicks += dt * Math.Max(1, _reader.TickRate) * Speed;
            }

            if (terrainHold && Time.realtimeSinceStartup > _terrainHoldLogAt)
            {
                _terrainHoldLogAt = Time.realtimeSinceStartup + 2f;
                ReplayLog.Info("replay: 冻结等待地形，积压 " + _chunkQueue.Count
                    + " 块，补写=" + (_chunkResend != null ? _chunkResend.Count : -1)
                    + "，gen=" + (WorldGeneration.world != null && WorldGeneration.world.generatingWorld)
                    + "，就绪=" + _terrainReady
                    + "（clock=" + (_clockMs / 1000).ToString("0.0") + "s）");
            }

            // 先补做上一帧积压的地形块
            if (_chunkQueue.Count > 200 && Time.realtimeSinceStartup > _chunkLogAt)
            {
                _chunkLogAt = Time.realtimeSinceStartup + 2f;
                ReplayLog.Warn("chunk: 积压 " + _chunkQueue.Count + " 块，按时间片写入");
            }

            _ptPrep = Time.realtimeSinceStartup;
            float chunkSliceStart = Time.realtimeSinceStartup;
            // 冻结等待期间不设块数上限，只用时间片兜底（16ms/帧），让地形尽快铺完；
            // 正常播放时才维持 4ms/48 块，避免地形块挤占实体更新。
            float chunkSliceMs = terrainHold ? 8f : 2f;

            // 加载顺序：出生点/目标所在的区块先写，由近到远；否则整图乱序出现，
            // 镜头要盯着没铺的地等（用户 2026-12-01 反馈）。
            int focusCx = 16, focusCy = 16;
            try
            {
                var fw = LoadFocus();
                var w3 = WorldGeneration.world;
                if (w3 != null)
                {
                    var fb = w3.WorldToBlockPos(fw);
                    focusCx = Mathf.Clamp(fb.x / 32, 0, 31);
                    focusCy = Mathf.Clamp(fb.y / 32, 0, 31);
                }
            }
            catch { }

            while (_chunkQueue.Count > 0 && chunkQueueBudget-- > 0)
            {
                if ((Time.realtimeSinceStartup - chunkSliceStart) * 1000f > chunkSliceMs) break;
                int pickIdx = 0;
                if (_chunkQueue.Count > 8) pickIdx = NearestChunkIndex(focusCx, focusCy);
                _pending = _chunkQueue[pickIdx];
                _chunkQueue.RemoveAt(pickIdx);
                Dispatch(_pending);
            }

            _ptChunkQ = Time.realtimeSinceStartup;
            // 地形健康检查：区块可能在世界实例化之前被丢弃/被世界清理清掉。
            // 采样到整张图为空就按缓存重发当前批次的块（限频 2 秒）。
            if (!ReplayPlugin.SkipPeriodicTicks && _terrainReady && Time.unscaledTime >= _nextHealthCheck)
            {
                _nextHealthCheck = Time.unscaledTime + 2f;
                // 不再只在“全空”时补：只铺了一部分（<48/64）也要补，否则会永远停在半成品。
                int nz = WorldSampleNonZero();
                // 冷却：采样判空可能是假阳性（worldBlocks 与可见地形不是同一份数据），
                // 之前每 2 秒就把 1014 个区块全部重发一次 → 单帧 100ms+ 的卡顿。
                bool cooled = Time.unscaledTime - _lastFullResendAt > 20f;
                if (nz == 0 && cooled && _chunkCache.Count > 0
                    && (_chunkResend == null || _chunkResend.Count == 0))
                {
                    _lastFullResendAt = Time.unscaledTime;
                    if (nz > 0) ReplayLog.Warn("replay: 地形不完整 " + nz + "/64，补写全部缓存区块");
                    // 地形整张为空：不管 epoch 匹配不匹配，把所有缓存的块都重发一遍
                    BuildResendQueue(true);
                    ReplayLog.Warn("replay: 地形为空，重发全部缓存 " + (_chunkResend != null ? _chunkResend.Count : 0) + " 块"
                        + "（缓存 " + _chunkCache.Count + "，epoch " + ReplayGenState.Epoch + "）");
                }
            }
            _ptHealth = Time.realtimeSinceStartup;
            // 重发队列也要推进，否则“地形为空 → 重发”后会卡在排队记录上
            if (_chunkResend != null && _chunkResend.Count > 0)
            {
                int rn = 0;
                float resendStart = Time.realtimeSinceStartup;
                while (_chunkResend.Count > 0 && rn < 16)
                {
                    if ((Time.realtimeSinceStartup - resendStart) * 1000f > 4f) break;
                    var d = _chunkResend.Dequeue();
                    try { ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(d)); } catch { }
                    rn++;
                }
                if (_chunkResend.Count == 0) { ReapplyBlockOverlay(); BackfillDone++; }
            }

            _ptResend = Time.realtimeSinceStartup;
            if (_terrainReady && TryDispatchQueued()) { _pumpPath = "drained-queued"; return; }   // 排队记录还没放完，先别读新记录

            // 地形还积压：这一帧就到此为止，别让液体/实体记录跑到地形前面
            if (terrainHold && _chunkQueue.Count > 0) { _pumpPath = "terrain-queue"; return; }

            // 空转检测：长时间没有记录可投递时，打印时间轴位置
            if (_lastDispatchWall > 0f && Time.realtimeSinceStartup - _lastDispatchWall > 1.5f)
            {
                _idleLogAt -= Time.unscaledDeltaTime;
                if (_idleLogAt <= 0f)
                {
                    _idleLogAt = 2f;
                    ReplayLog.Warn("idle: 已 " + (Time.realtimeSinceStartup - _lastDispatchWall).ToString("0.0")
                        + "s 无投递 | clock=" + (_clockMs / 1000).ToString("0.00") + "s"
                        + " pendingT=" + (_hasPending ? (_pending.TimeMs / 1000).ToString("0.00") + "s" : "none")
                        + " queue=" + _chunkQueue.Count
                        + " paused=" + IsPaused + " speed=" + Speed);
                }
            }

            // 每 5 秒报一次投递统计（判断实体记录是否还在流）
            _statAt -= Time.unscaledDeltaTime;
            if (_statAt <= 0f)
            {
                _statAt = 5f;
                int les = DispatchedLes - _statLesLast;
                int bc = DispatchedBroadcast - _statBcLast;
                int ch = DispatchedChunks - _statChLast;
                _statLesLast = DispatchedLes;
                _statBcLast = DispatchedBroadcast;
                _statChLast = DispatchedChunks;
                ReplayLog.Info("stat: 5s 内 les=" + les + " bc=" + bc + " chunk=" + ch
                    + " clock=" + (_clockMs / 1000).ToString("0.0") + "s");
            }

            int budget = MaxDispatchPerFrame;
            int chunkBudget = MaxChunksPerFrame;
            // 时间片：录像里模组是每 2 秒发一批消息，回放时这一批会在同一帧全部到期，
            // 单帧投递 100ms+（Net.DoUpdate 里实测 90~118ms）。按时间片摊到多帧。
            float dispatchStart = Time.realtimeSinceStartup;
            float sliceMs = Mathf.Max(1f, ReplayPlugin.DispatchSliceMs);
            while (budget-- > 0)
            {
                if ((Time.realtimeSinceStartup - dispatchStart) * 1000f > sliceMs) { _pumpPath = "dispatch-slice"; return; }
                if (!_hasPending)
                {
                    if (!_reader.TryRead(out _pending)) { IsActive = false; ReplayLog.Info("replay: 播放结束"); return; }
                    _hasPending = true;
                }
                if (_pending.TimeMs > _clockMs) { _pumpPath = "clock-wait"; return; }

                // 地形块不能堵住实体更新：超预算的先存起来，稍后补
                if (_pending.Kind == ReplayKind.Chunk && chunkBudget-- <= 0)
                {
                    _chunkQueue.Add(_pending);
                    _hasPending = false;
                    continue;
                }

                if (_pending.Kind == ReplayKind.Chunk) DispatchedChunks++;
                else if (_pending.Kind == ReplayKind.Les) DispatchedLes++;
                else if (_pending.Kind == ReplayKind.Broadcast) DispatchedBroadcast++;

                float oneStart = Time.realtimeSinceStartup;
                Dispatch(_pending);
                float oneCost = (Time.realtimeSinceStartup - oneStart) * 1000f;

                // 单条投递超过 25ms 就是卡顿来源，记下是什么
                if (oneCost > 25f)
                {
                    byte mid = _pending.Length > 0 ? _pending.Data[0] : (byte)0;
                    ReplayLog.Warn("stall: kind=" + _pending.Kind + " msgid=" + mid
                        + " len=" + _pending.Length + " 耗时 " + oneCost.ToString("0") + "ms"
                        + " t=" + (_pending.TimeMs / 1000) + "s");
                }
                _hasPending = false;
            }

            try
            {
                float total = (Time.realtimeSinceStartup - _pt0) * 1000f;
                if (total > 30f)
                {
                    ReplayLog.Warn("pump: Tick " + total.ToString("0") + "ms"
                        + " music=" + ((_ptMusic - _pt0) * 1000f).ToString("0.0")
                        + " prep=" + ((_ptPrep - _ptMusic) * 1000f).ToString("0.0")
                        + " chunkQ=" + ((_ptChunkQ - _ptPrep) * 1000f).ToString("0.0")
                        + " health=" + ((_ptHealth - _ptChunkQ) * 1000f).ToString("0.0")
                        + " resend=" + ((_ptResend - _ptHealth) * 1000f).ToString("0.0")
                        + " dispatch=" + ((Time.realtimeSinceStartup - _ptResend) * 1000f).ToString("0.0")
                        + " cq=" + _chunkQueue.Count + " rs=" + (_chunkResend != null ? _chunkResend.Count : 0));
                }
            }
            catch { }
        }

        // 地形块缓存：换层/晚加入的玩家触发的"world clear"会把已经写好的地形清空，
        // 而录像里的块记录已经消费掉了 → 地形一直空着。这里按 (cx,cy) 留一份，
        // 检测到 worldBlocks 被换新数组时整体重放一遍。
        static readonly System.Collections.Generic.Dictionary<int, byte[]> _chunkCache =
            new System.Collections.Generic.Dictionary<int, byte[]>();
        static object _chunkWorldRef;
        static bool _wasGenerating;
        static float _nextChunkResend;
        static System.Collections.Generic.Queue<byte[]> _chunkResend;
        static int _chunkResendLogs;
        static float _lastFullResendAt;
        static float _pt0, _ptMusic, _ptPrep, _ptChunkQ, _ptHealth, _ptResend;

        static readonly System.Collections.Generic.Dictionary<long, ushort> _blockOverlay =
            new System.Collections.Generic.Dictionary<long, ushort>();
        static bool _overlayDirty;

        /// <summary>把 SetBlock 消息里的 [x short][y short][block ushort] 记进覆盖表。</summary>
        static void RememberBlockChanges(byte[] d, int len)
        {
            int off = 1;
            while (off + 6 <= len)
            {
                short x = BitConverter.ToInt16(d, off);
                short y = BitConverter.ToInt16(d, off + 2);
                ushort block = BitConverter.ToUInt16(d, off + 4);
                off += 6;
                long key = ((long)(uint)(ushort)x << 16) | (uint)(ushort)y;
                _blockOverlay[key] = block;
                _overlayDirty = true;
            }
            if (_blockOverlay.Count > 60000) _blockOverlay.Clear();   // 防御：异常数据不要撑爆
        }

        /// <summary>区块补写完成后，把被挖掉/改过的方块重新写回去。</summary>
        static void ReapplyBlockOverlay()
        {
            if (!_overlayDirty || _blockOverlay.Count == 0) return;
            _overlayDirty = false;
            try
            {
                var w = WorldGeneration.world;
                if (w == null || !w.worldExists) return;
                var touched = new System.Collections.Generic.HashSet<Vector2Int>();
                foreach (var kv in _blockOverlay)
                {
                    int x = (short)((kv.Key >> 16) & 0xFFFF);
                    int y = (short)(kv.Key & 0xFFFF);
                    var pos = new Vector2Int(x, y);
                    var chunk = pos / WorldGeneration.CHUNKSIZE;
                    w.SetBlockNoUpdate(pos, kv.Value);
                    if (touched.Add(chunk)) w.UpdateChunk(chunk);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 重盖方块改动失败 " + e.Message); }
        }

        static byte[] _lastSpawnPacket;
        static int _lastSpawnPacketLen;

        /// <summary>把录像里最后一次 spawn 包再投一次（客户端在等 spawn 时用）。</summary>
        public static bool TryRedeliverSpawnPacket()
        {
            if (_lastSpawnPacket == null || _lastSpawnPacketLen <= 0) return false;
            try
            {
                var copy = new byte[_lastSpawnPacketLen];
                Array.Copy(_lastSpawnPacket, copy, _lastSpawnPacketLen);
                ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(copy));
                return true;
            }
            catch { return false; }
        }

        static void RememberChunk(ReplayRecord rec)
        {
            if (rec.Length <= 3) return;
            int keyLayer;
            if (ReplayGenState.Enabled) keyLayer = ReplayGenState.Epoch & 0xFF;
            else
            {
                try { var w = WorldGeneration.world; keyLayer = w != null ? (w.biomeDepth & 0xFF) : 0; }
                catch { keyLayer = 0; }
            }
            int key = (keyLayer << 16) | rec.Data[1] | (rec.Data[2] << 8);
            var copy = new byte[rec.Length];
            Array.Copy(rec.Data, copy, rec.Length);
            _chunkCache[key] = copy;
        }

        // ---- 加载优先级：出生点（地图水平正中、靠顶部的地表）先铺；锁定观战目标后跟着目标 ----
        public static bool FocusFromTarget;
        static Vector2 _focusWorld = new Vector2(0f, 400f);

        /// <summary>锁定/切换观战目标时调用：之后的地形补写以它为中心由近到远。</summary>
        public static void NoteFocus(Vector2 w)
        {
            _focusWorld = w;
            FocusFromTarget = true;
        }

        // ---- 开局加载闸门：地形没真正铺出来之前不推进时钟，避免“人在空地上走” ----
        public static bool InitialLoadDone { get; private set; }

        /// <summary>地形补写（整批）完成的次数。用来判断“图真的铺完了”，而不是只看闸门放开。</summary>
        public static int BackfillDone { get; private set; }

        /// <summary>地形是否已经安定：生成停了、补写队列空了、区块队列也空了。</summary>
        public static bool TerrainSettled
        {
            get
            {
                bool gen = false;
                try { var w = WorldGeneration.world; gen = w != null && w.generatingWorld; } catch { }
                return !gen && (_chunkResend == null || _chunkResend.Count == 0) && _chunkQueue.Count == 0;
            }
        }
        static float _initialIdleAt;
        static float _initialHoldStart;

        /// <summary>true = 还该冻着时钟（世界在生成 / 补写积压 / 区块队列没排空 / 地形还没就绪）。</summary>
        public static bool InitialLoadHold()
        {
            if (InitialLoadDone) return false;
            float now = Time.realtimeSinceStartup;
            if (_initialHoldStart <= 0f) _initialHoldStart = now;
            // 硬上限：最多冻 20 秒。补写队列可能被反复重建（世界数组引用变了就会重建），
            // 拿“队列非空”当永久条件会死锁——实测卡在 clock=5.1s（2026-12-01 22:2x）。
            if (now - _initialHoldStart > 20f)
            {
                InitialLoadDone = true;
                ReplayLog.Warn("replay: 开局冻结超过 20s，强制放行（gen=" + (WorldGeneration.world != null && WorldGeneration.world.generatingWorld)
                    + " resend=" + (_chunkResend != null ? _chunkResend.Count : -1) + " queue=" + _chunkQueue.Count + "）");
                return false;
            }
            bool gen = false;
            try { var w = WorldGeneration.world; gen = w != null && w.generatingWorld; } catch { }
            bool pending = gen
                || (_chunkResend != null && _chunkResend.Count > 32)
                || _chunkQueue.Count > 16
                // 只有生成状态机启用时 _terrainReady 才有意义；否则它永远 false（旧文件不走那条路径），
                // 拿它当条件会一直冻着（实测卡在 clock=5.1s）。
                || (ReplayGenState.Enabled && !_terrainReady);
            if (pending)
            {
                _initialIdleAt = 0f;
                return true;
            }
            if (_initialIdleAt <= 0f) { _initialIdleAt = Time.realtimeSinceStartup; return true; }
            if (Time.realtimeSinceStartup - _initialIdleAt > 1.5f)
            {
                InitialLoadDone = true;
                ReplayLog.Info("replay: 开局地形已铺完，开始推进时钟");
            }
            return !InitialLoadDone;
        }

        /// <summary>当前焦点：有目标用目标，否则用出生点（world 的 width/2、靠近顶部）。</summary>
        public static Vector2 LoadFocus()
        {
            if (FocusFromTarget) return _focusWorld;
            try
            {
                var w = WorldGeneration.world;
                if (w != null && w.worldExists)
                {
                    var bp = new Vector2Int((int)w.width / 2, Math.Max(0, (int)w.height - 40));
                    return w.BlockToWorldPos(bp);
                }
            }
            catch { }
            return new Vector2(0f, 400f);
        }

        static void BuildResendQueue(bool allEpochs = false)
        {
            int curLayer = 0;
            try { var w = WorldGeneration.world; if (w != null) curLayer = w.biomeDepth; } catch { }
            _chunkResend = new System.Collections.Generic.Queue<byte[]>();

            ushort[,] wb = null;
            try { wb = Together.WorldChunkSync.worldBlocks; } catch { }

            // 只补“当前层/当前批次”的区块。之前允许 allEpochs 时会把别的层的区块也写进来，
            // 表现为“凭空出现一栋原来没有的建筑/一片新地形”。
            int want = ReplayGenState.Enabled ? (ReplayGenState.Epoch & 0xFF) : curLayer;
            if (allEpochs)
            {
                // 兜底：当前批次没有缓存时，用缓存里最新的批次，而不是全部混着用
                bool hasCurrent = false;
                int newest = -1;
                foreach (var kv in _chunkCache)
                {
                    int layerOf = kv.Key >> 16;
                    if (layerOf == want) { hasCurrent = true; break; }
                    if (layerOf > newest) newest = layerOf;
                }
                if (!hasCurrent && newest >= 0) want = newest;
            }
            // 出生点/目标所在的区块先铺，剩下的按距离由近到远；否则整张图是乱序出现的，
            // 镜头要盯着空地等半天（用户 2026-12-01 反馈）。
            int fcx = 16, fcy = 16;
            try
            {
                var w2 = WorldGeneration.world;
                if (w2 != null)
                {
                    var fw = LoadFocus();
                    var fb = w2.WorldToBlockPos(fw);
                    fcx = Mathf.Clamp(fb.x / 32, 0, 31);
                    fcy = Mathf.Clamp(fb.y / 32, 0, 31);
                }
            }
            catch { }

            int skipped = 0;
            var pick = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, byte[]>>();
            foreach (var kv in _chunkCache)
            {
                if ((kv.Key >> 16) != want) continue;

                // 已经铺好的区块不再重发：模组收到区块会顺带补建世界物件，
                // 整片重发会让同一个"废弃建筑"反复生成（固定结构、每次都一模一样）。
                int cx = kv.Key & 0xFF, cy = (kv.Key >> 8) & 0xFF;
                if (BlockLooksFilled(wb, cx, cy)) { skipped++; continue; }
                int d = Math.Abs(cx - fcx) + Math.Abs(cy - fcy);
                pick.Add(new System.Collections.Generic.KeyValuePair<int, byte[]>(d, kv.Value));
            }
            pick.Sort((a, b) => a.Key.CompareTo(b.Key));
            for (int i = 0; i < pick.Count; i++) _chunkResend.Enqueue(pick[i].Value);
            if (_chunkResendLogs < 12)
                ReplayLog.Info("replay: 地形补写按出生点排序（焦点块 " + fcx + "," + fcy + "，补 " + _chunkResend.Count + " 块"
                    + (skipped > 0 ? "，跳过已铺好 " + skipped + " 块" : "") + "）");
        }

        /// <summary>区块里抽 8 个点看是不是已经有方块（有 = 这块地形已经在了）。</summary>
        static bool BlockLooksFilled(ushort[,] wb, int cx, int cy)
        {
            if (wb == null) return false;
            int bx = cx * 32, by = cy * 32;
            int w = wb.GetLength(0), h = wb.GetLength(1);
            if (bx < 0 || by < 0 || bx + 32 > w || by + 32 > h) return false;
            int nz = 0;
            for (int i = 0; i < 4; i++)
            for (int j = 0; j < 2; j++)
                if (wb[bx + 4 + i * 7, by + 4 + j * 12] != 0) nz++;
            return nz >= 6;
        }

        /// <summary>队列里离焦点区块最近的一条（区块记录的 payload = [msgid][cx][cy]…）。</summary>
        static int NearestChunkIndex(int fcx, int fcy)
        {
            int best = 0, bestD = int.MaxValue;
            for (int i = 0; i < _chunkQueue.Count; i++)
            {
                var r = _chunkQueue[i];
                if (r.Length < 3) continue;
                int dx = r.Data[1] - fcx, dy = r.Data[2] - fcy;
                int d = (dx < 0 ? -dx : dx) + (dy < 0 ? -dy : dy);
                if (d < bestD) { bestD = d; best = i; if (d == 0) break; }
            }
            return best;
        }

        static readonly System.Collections.Generic.List<ReplayRecord> _chunkQueue =
            new System.Collections.Generic.List<ReplayRecord>();
        static float _chunkLogAt;
        static float _terrainHoldLogAt;
        static float _statAt = 5f;
        static int _statLesLast, _statBcLast, _statChLast;
        static float _lastDispatchWall;
        static float _idleLogAt = 2f;
        static int _swingCount;
        static int _deathReplays;
        static int _seekStartMs;
        static int _seekDispatched;
        static float _lastSwingPlay = -1f;
        static int _threatLogs, _threatMissLogs, _musicStateLogs, _animLogs, _animMiss, _globalSoundLogs, _musicCtlLogs;

        // ---- 音效回放：自己解析 clip，不依赖 Sound.Play(string) 的 "Sounds/" 前缀 ----------
        static readonly System.Collections.Generic.Dictionary<string, AudioClip> _clipCache =
            new System.Collections.Generic.Dictionary<string, AudioClip>();
        static int _clipMissLogs;

        /// <summary>
        /// 按录像里的名字找 AudioClip。原版 `Sound.Play(string)` 会拼 "Sounds/" 前缀再去
        /// Resources.Load，所以像 music/thornbackDefeat 这种带路径的名字能解析，
        /// 而裸 clip 名（旧录像里记的）不能。这里两种都试，最后再按名字全场扫一遍。
        /// </summary>
        static AudioClip ResolveClip(string name, float wantLength = -1f)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (wantLength <= 0f && _clipCache.TryGetValue(name, out var hit) && hit != null) return hit;

            AudioClip c = null;
            try { c = Resources.Load<AudioClip>("Sounds/" + name); } catch { }
            // 有目标时长时，名字对但时长不对 → 说明是另一个同名变体，继续往下找
            if (c != null && wantLength > 0f && Mathf.Abs(c.length - wantLength) > 0.08f) c = null;
            if (c == null) { try { c = Resources.Load<AudioClip>(name); } catch { } }
            if (c != null && wantLength > 0f && Mathf.Abs(c.length - wantLength) > 0.08f) c = null;

            // 按名字扫全场：只在名字"唯一"时才认。
            // 这游戏大量音效是变体名（"1"/"3"/"7"…），不同目录下同名的 clip 不止一个，
            // 随便挑一个就会放出"没听过的声音"。歧义就放弃，宁可不响。
            string tail = name.Contains("/") ? name.Substring(name.LastIndexOf('/') + 1) : name;
            if (c == null)
            {
                try
                {
                    AudioClip found = null;
                    int same = 0;
                    float bestLen = float.MaxValue;
                    foreach (var a in Resources.FindObjectsOfTypeAll<AudioClip>())
                    {
                        if (a == null) continue;
                        if (a.name != name && a.name != tail) continue;
                        same++;
                        if (wantLength > 0f)
                        {
                            // 有目标时长：挑时长最接近的（plushie 那种 1..10 的变体名全靠这个区分）
                            float dl = Mathf.Abs(a.length - wantLength);
                            if (dl < bestLen) { bestLen = dl; found = a; }
                        }
                        else if (found == null) found = a;
                    }
                    if (found != null && wantLength > 0f)
                    {
                        if (bestLen <= 0.08f) c = found;
                        else if (_clipMissLogs++ < 8)
                            ReplayLog.Warn("replay: 音效 " + name + " 没有时长匹配的变体（候选 " + same + " 个，最接近差 " + bestLen.ToString("0.00") + "s）");
                    }
                    else if (same == 1) c = found;
                    else if (same > 1 && _clipMissLogs++ < 8)
                        ReplayLog.Warn("replay: 音效名有歧义，跳过 " + name + "（同名 clip " + same + " 个）");
                }
                catch { }
            }

            if (c != null) _clipCache[name] = c;
            return c;
        }

        /// <summary>回放一条录到的音效（参数顺序按原版签名：…, volume, pitch, noReverb, ignoreMixer）。</summary>
        static void PlayRecordedSound(string name, Vector2 pos, bool is2D,
                                      bool noReverb, bool ignoreMixer, float volume, float pitch,
                                      float clipLength = -1f)
        {
            var clip = ResolveClip(name, clipLength);
            if (clip == null)
            {
                if (_clipMissLogs++ < 8) ReplayLog.Warn("replay: 找不到音效 " + name);
                return;
            }
            try { Sound.Play(clip, pos, is2D, false, null, volume, pitch, noReverb, ignoreMixer); }
            catch (Exception e) { ReplayLog.Warn("replay: 音效播放失败 " + e.Message); }
        }

        // 动画事件可能一秒几十条，FindObjectsOfType 每次都扫全场会卡；半秒缓存一次
        static Animator[] _animCache;
        static float _animCacheAt = -1f;
        static Animator[] AnimatorCache()
        {
            if (_animCache == null || Time.unscaledTime > _animCacheAt)
            {
                _animCache = UnityEngine.Object.FindObjectsOfType<Animator>();
                _animCacheAt = Time.unscaledTime + 0.5f;
            }
            return _animCache;
        }
        static int _fxCount;
        static int _fxMissLogs;
        static readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<GameObject, float>> _fxList =
            new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<GameObject, float>>();

        /// <summary>清掉过期的挥爪特效，避免高攻速武器把 GameObject 堆满。</summary>
        static void CleanupFx()
        {
            float now = Time.unscaledTime;
            for (int i = _fxList.Count - 1; i >= 0; i--)
            {
                var e = _fxList[i];
                bool expired = now - e.Value > 1.2f;
                if (!expired && _fxList.Count <= 24) continue;
                if (e.Key != null) UnityEngine.Object.Destroy(e.Key);
                _fxList.RemoveAt(i);
            }
        }

        static void Dispatch(ReplayRecord rec)
        {
            if (rec.Length <= 0) return;

            // 记录方块改动（SetBlock）：区块补写是“旧快照”，补写后要把这些改动重新盖回去，
            // 否则被挖掉的方块/建筑会“原地长回来”。
            if ((rec.Kind == ReplayKind.Broadcast || rec.Kind == ReplayKind.Unicast)
                && rec.Length >= 7 && rec.Data[0] == (byte)NetmsgId.SetBlock)
            {
                try { RememberBlockChanges(rec.Data, rec.Length); } catch { }
            }

            // 缓存 spawn 位置包（CLIENT_BodyTeleportPacket）：客户端在回放里发请求时，
            // 录像里那条回复可能早就投递过了，需要时再补发一次。
            if ((rec.Kind == ReplayKind.Broadcast || rec.Kind == ReplayKind.Unicast)
                && rec.Length > 0 && rec.Data[0] == (byte)NetmsgId.CLIENT_BodyTeleportPacket)
            {
                if (_lastSpawnPacket == null || _lastSpawnPacket.Length != rec.Length)
                    _lastSpawnPacket = new byte[rec.Length];
                Array.Copy(rec.Data, _lastSpawnPacket, rec.Length);
                _lastSpawnPacketLen = rec.Length;
            }

            // 生成事件（Fx[29]）：交给状态机；生成期间到达的块先缓冲，不写世界
            if (rec.Kind == ReplayKind.Fx && rec.Length >= 6 && rec.Data[0] == 29)
            {
                ReplayGenState.OnEvent(rec.Data);
                return;
            }

            if (rec.Kind == ReplayKind.Chunk && rec.Length > 3 && ReplayGenState.ShouldBufferChunk())
            {
                RememberChunk(rec);
                ReplayGenState.BufferChunk(rec.Data, rec.Length);
                return;
            }

            // 地形块留一份（v7.7 起按生成 epoch 归组，旧文件按 biomeDepth）
            if (rec.Kind == ReplayKind.Chunk && rec.Length > 3) RememberChunk(rec);

            // 诊断：不管什么 kind，只要载荷首字节是 30 就记一条（查攀爬实体记录到底有没有到）
            if (ReplayPlugin.Diagnostics && rec.Length > 0 && rec.Data[0] == 30 && _byte30Logs++ < 10)
                ReplayLog.Info("replay: 载荷首字节30 kind=" + (int)rec.Kind + " len=" + rec.Length
                    + " t=" + (rec.TimeMs / 1000f).ToString("0.0") + "s active=" + IsActive + " seek=" + _seeking);

            switch (rec.Kind)
            {
                case ReplayKind.Marker:
                    ReplayLog.Info("replay@" + (rec.TimeMs / 1000) + "s: " + System.Text.Encoding.UTF8.GetString(rec.Data));
                    return;

                case ReplayKind.Swing:
                    // 主机自身的挥爪：没有转播消息，靠这条事件重播动画 + 特效
                    try
                    {
                        float nowS = Time.unscaledTime;
                        if (nowS - _lastSwingPlay < 0.05f) return;
                        _lastSwingPlay = nowS;

                        if (ScavPlayer.TryGetPlayerFromClientId((knetid)(ushort)rec.Pov, out var sp) && sp != null && sp.body != null)
                        {
                            var body = sp.body;

                            string fxName = null;
                            if (rec.Length > 1)
                            {
                                try { fxName = System.Text.Encoding.UTF8.GetString(rec.Data, 1, rec.Length - 1); } catch { }
                            }

                            // 要不要播手臂挥击：看手里拿的是什么，而不是看有没有特效名。
                            // 以前用"fxName 为空/ClawAnim 才算近战"，结果持械（非枪）的攻击
                            // 录下来只有特效名、被判成非近战 → 手臂不动；反过来无名记录会被当成近战。
                            bool gunNow = false;
                            try
                            {
                                var heldNow = body.GetItem(body.handSlot);
                                gunNow = heldNow != null && heldNow.GetComponent<GunScript>() != null;
                            }
                            catch { }
                            bool melee = !gunNow || fxName == "ClawAnim";
                            if (melee)
                            {
                                var st = body.armsAnimator.GetCurrentAnimatorStateInfo(0);
                                if (!(st.IsName("ArmsSwing") && st.normalizedTime % 1f < 0.25f))
                                    body.armsAnimator.Play("ArmsSwing", -1, 0f);
                            }

                            // 只用录制时抓到的真实特效；抓不到就不放（避免用错特效）
                            GameObject prefab = null;
                            if (!string.IsNullOrEmpty(fxName))
                            {
                                prefab = Resources.Load<GameObject>(fxName);
                                if (prefab == null)
                                {
                                    foreach (var o in Resources.FindObjectsOfTypeAll<GameObject>())
                                        if (o != null && o.name == fxName) { prefab = o; break; }
                                }
                            }
                            CleanupFx();
                            Transform limbForLog = null;
                            if (prefab != null)
                            {
                                var limb = body.GetAttackingLimb();
                                limbForLog = limb != null ? limb.transform : null;
                                if (limb != null)
                                {
                                    var fx = UnityEngine.Object.Instantiate(prefab);
                                    fx.transform.position = limb.transform.position;
                                    fx.transform.localScale = new Vector3(body.isRight ? 1f : -1f, 1f, 1f);
                                    fx.transform.SetParent(body.transform);
                                    _fxList.Add(new System.Collections.Generic.KeyValuePair<GameObject, float>(fx, Time.unscaledTime));
                                }
                            }

                            _swingCount++;
                            if (_swingCount <= 12)
                                ReplayLog.Info("replay: 挥爪 player=" + rec.Pov + " fx=" + (fxName ?? "(默认)")
                                    + " melee=" + melee + " gun=" + gunNow + " ok=" + (prefab != null)
                                    + (prefab != null && limbForLog == null ? " limb=null" : ""));
                        }
                    }
                    catch (Exception e) { ReplayLog.Warn("replay: 挥爪失败 " + e.Message); }
                    return;

                case ReplayKind.Fx:
                    // 粒子类特效：payload = 名称 + 世界坐标
                    try
                    {
                        // 诊断：25 以上的子类型是我们自己加的状态通道，先记下到底来了哪些
                        if (ReplayPlugin.Diagnostics && rec.Length > 0 && rec.Data[0] >= 25 && _customFxLogs++ < 30)
                            ReplayLog.Info("replay: 自定义 Fx 子类型 " + rec.Data[0] + " len=" + rec.Length
                                + " t=" + (rec.TimeMs / 1000f).ToString("0.0") + "s");
                        // 首字节 14 = 背景音乐变化（"stop" 或 clip 名）
                        if (rec.Length > 1 && rec.Data[0] == 14)
                        {
                            try
                            {
                                string what = System.Text.Encoding.UTF8.GetString(rec.Data, 1, rec.Length - 1);
                                MusicManager mm = null;
                                foreach (var m in UnityEngine.Object.FindObjectsOfType<MusicManager>())
                                { if (m != null) { mm = m; break; } }

                                if (mm != null)
                                {
                                    // 不处理 "stop"：背景音乐本来由场景自己接管，
                                    // 录到一次"停"就把回放里的音乐永久停掉了。
                                    if (what == "stop") { /* 忽略 */ }
                                    else
                                    {
                                        AudioClip clip = null;
                                        foreach (var c in Resources.FindObjectsOfTypeAll<AudioClip>())
                                        {
                                            if (c != null && c.name == what) { clip = c; break; }
                                        }
                                        if (clip != null)
                                        {
                                            mm.PlaySong(clip);
                                            ReplayMusic.Want(what, 0f, 0f);   // 换歌后继续跟住，换场景也能补放
                                        }
                                        else ReplayLog.Warn("replay: 找不到音乐 " + what);
                                    }
                                }
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 音乐重放失败 " + e.Message); }
                            return;
                        }

                        // 首字节 17 = 动画状态（位置 + 层 + 状态名）→ 找最近的同状态 Animator 重放
                        if (rec.Length > 11 && rec.Data[0] == 17)
                        {
                            try
                            {
                                var apos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                       BitConverter.ToSingle(rec.Data, 5));
                                int alayer = rec.Data[9];
                                int alen = rec.Data[10];
                                string astate = System.Text.Encoding.UTF8.GetString(rec.Data, 11, alen);
                                int ahash = Animator.StringToHash(astate);

                                Animator bestA = null;
                                float bestAD = 15f;      // 15m 内（守卫这类模型位置会有偏差，4m 太紧）
                                float nearestAny = 999f;
                                string nearestName = "-";
                                foreach (var an in AnimatorCache())
                                {
                                    if (an == null || !an.isActiveAndEnabled) continue;
                                    float d = Vector2.Distance(an.transform.position, apos);
                                    if (d < nearestAny) { nearestAny = d; nearestName = an.name; }
                                    if (d > bestAD) continue;
                                    bool has = false;
                                    try { has = an.HasState(alayer, ahash); } catch { }
                                    if (!has) continue;
                                    bestAD = d;
                                    bestA = an;
                                }
                                if (bestA != null)
                                {
                                    if (!(bestA.GetCurrentAnimatorStateInfo(alayer).shortNameHash == ahash))
                                        bestA.Play(astate, alayer, 0f);
                                    if (_animLogs++ < 12)
                                        ReplayLog.Info("replay: 动画 " + astate + " @" + apos.x.ToString("0") + "," + apos.y.ToString("0")
                                            + " d=" + bestAD.ToString("0.0"));
                                }
                                else if (_animMiss++ < 8) ReplayLog.Warn("replay: 动画 " + astate + " 找不到 Animator（最近的 " + nearestName
                                    + " 在 " + nearestAny.ToString("0.0") + "m，共 " + AnimatorCache().Length + " 个）");
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 动画重放失败 " + e.Message); }
                            return;
                        }

                        // 首字节 16 = 威胁音乐状态采样（倒计时 + 主题号）
                        if (rec.Length >= 9 && rec.Data[0] == 16)
                        {
                            try
                            {
                                float tl = BitConverter.ToSingle(rec.Data, 1);
                                int th = BitConverter.ToInt32(rec.Data, 5);
                                ReplayMusic.ApplyThreatState(tl, th);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 威胁音乐状态应用失败 " + e.Message); }
                            return;
                        }

                        // 首字节 15 = 音乐状态快照（播放位置 + 静默计时 + clip 名）
                        if (rec.Length > 9 && rec.Data[0] == 15)
                        {
                            try
                            {
                                float at = BitConverter.ToSingle(rec.Data, 1);
                                float sinceFinished = BitConverter.ToSingle(rec.Data, 5);
                                string nm = System.Text.Encoding.UTF8.GetString(rec.Data, 9, rec.Length - 9);
                                ReplayMusic.Want(nm, at, sinceFinished);
                                ReplayMusic.TickApply();
                                if (_musicStateLogs++ < 6)
                                    ReplayLog.Info("replay: 音乐状态 " + (string.IsNullOrEmpty(nm) ? "（静默）" : nm + " @" + at.ToString("0.0") + "s")
                                        + " 静默计时=" + sinceFinished.ToString("0.0") + "s");
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 音乐状态应用失败 " + e.Message); }
                            return;
                        }

                        // 首字节 13 = 战斗音乐（位置 + 主题号）
                        //
                        // 原版链路（Assembly-CSharp 1.0.2，按 IL 逐条核对过）：
                        //   SpiderHandler.Update 里"索敌成功"（OverlapCircle 命中 Body/Limb 且没被
                        //   地形挡住）就调 PlayThreatMusic()；PlayThreatMusic 干两件事：
                        //     PlayerCamera.currentThreatTheme = droneToPlay（Lab 场景改 17）
                        //     PlayerCamera.threatMusicTime = 5        ← 无条件执行
                        //   MusicManager.Update 每帧读 threatMusicTime > 0 才把 droneOn[主题] 拉起来，
                        //   而 threatMusicTime 由 PlayerCamera.HandleVariables 每帧 -1 递减。
                        // 也就是说：**战斗 BGM 的触发点是"被敌人索敌"，不是开火、也不是挨打。**
                        //
                        // 所以只"重放 PlayThreatMusic"是不够的：threatMusicTime 没人设，回放里
                        // 永远没声；而且模组给 PlayThreatMusic 挂了"相机离蜘蛛够近才放行"的
                        // prefix，回放相机常不在蜘蛛旁边 → 连主题都设不进去。
                        // 这里直接还原音乐状态，跟原版每帧读的东西对齐。
                        if (rec.Length >= 9 && rec.Data[0] == 13)
                        {
                            try
                            {
                                var tpos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                       BitConverter.ToSingle(rec.Data, 5));

                                // v0.2.1 起 payload 尾部多一个 int32 主题号；老文件没有，就找最近的蜘蛛问
                                int theme = -1;
                                if (rec.Length >= 13) theme = BitConverter.ToInt32(rec.Data, 9);

                                float bestD = -1f;
                                if (theme < 0)
                                {
                                    bestD = 30f;
                                    SpiderHandler near = null;
                                    foreach (var s in UnityEngine.Object.FindObjectsOfType<SpiderHandler>())
                                    {
                                        if (s == null) continue;
                                        float d = Vector2.Distance(s.transform.position, tpos);
                                        if (d < bestD) { bestD = d; near = s; }
                                    }
                                    if (near != null) theme = near.droneToPlay;
                                }

                                if (PlayerCamera.main == null)
                                {
                                    if (_threatMissLogs++ < 5) ReplayLog.Warn("replay: 战斗音乐重放失败 —— PlayerCamera.main 不在场");
                                }
                                else
                                {
                                    ReplayMusic.PlayThreat(theme, 5f,
                                        "蜘蛛" + (bestD >= 0 ? " 就近" + bestD.ToString("0.0") + "m" : ""));
                                    _threatLogs++;
                                }
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 战斗音乐重放失败 " + e.Message); }
                            return;
                        }

                        // 首字节 11 = 守卫近战（位置）→ 让最近守卫重播近战动画 + tesla 电击
                        if (rec.Length >= 9 && rec.Data[0] == 11)
                        {
                            try
                            {
                                var gpos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                       BitConverter.ToSingle(rec.Data, 5));
                                GuardScript best = null;
                                float bestD = 5f;
                                foreach (var g in UnityEngine.Object.FindObjectsOfType<GuardScript>())
                                {
                                    if (g == null) continue;
                                    float d = Vector2.Distance(g.transform.position, gpos);
                                    if (d < bestD) { bestD = d; best = g; }
                                }
                                if (best != null)
                                {
                                    // 直接重播完整近战协程：伤害判定会打到实体上，
                                    // 但血量随后会被同步包纠正回来，所以照原版走最保真。
                                    // 协程在幽灵守卫上容易半路断（内部有状态判断），
                                    // 所以视觉自己补：挥臂动画 + tesla 粒子定时熄火。
                                    try { best.Invoke("MeleeAnim", 0f); } catch { }

                                    // 原版 <GuardScript.MeleeAttack> 协程第一件事就是
                                    // PlayerCamera.main.threatMusicTime = 5；回放里我们只重播动画
                                    // 不跑协程，所以战斗音乐得自己补上。
                                    // 原版守卫只刷 threatMusicTime，不碰主题号；这里也只刷倒计时
                                    ReplayMusic.PulseThreat(5f, "守卫近战");

                                    try
                                    {
                                        var f = typeof(GuardScript).GetField("tesla",
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                                            | System.Reflection.BindingFlags.Instance);
                                        var ps = f != null ? f.GetValue(best) as ParticleSystem : null;
                                        if (ps != null)
                                        {
                                            ps.Play();
                                            var timer = ps.gameObject.GetComponent<ReplayTeslaTimer>();
                                            if (timer == null) timer = ps.gameObject.AddComponent<ReplayTeslaTimer>();
                                            timer.Target = ps;
                                            timer.Lifetime = 0.6f;
                                        }
                                    }
                                    catch { }
                                }
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 守卫近战重放失败 " + e.Message); }
                            return;
                        }

                        // 首字节 23 = 灯光状态（位置 + 颜色 + 强度 + 开关）
                        if (rec.Length > 3 && rec.Data[0] == 23)
                        {
                            ReplayLightsApply.Apply(rec.Data);
                            return;
                        }

                        // 首字节 30 = 攀爬实体（绳子/藤蔓的位置 + 资源 id + 折线点）
                        if (rec.Length > 5 && rec.Data[0] == 30)
                        {
                            if (_climbLogs++ < 4)
                                ReplayLog.Info("replay: Fx[30] 攀爬实体记录 len=" + rec.Length + " t=" + (rec.TimeMs / 1000f).ToString("0.0") + "s");
                            try { _climbByBiome[BitConverter.ToInt16(rec.Data, 3)] = rec.Data; } catch { }
                            ReplayClimbablesApply.Apply(rec.Data);
                            return;
                        }

                        // 首字节 24 = 背景墙装饰（wallholes 位置/旋转/音高/父块）
                        if (rec.Length > 5 && (rec.Data[0] == 24 || rec.Data[0] == 19))
                        {
                            try { _wallholesByBiome[BitConverter.ToUInt16(rec.Data, 3)] = rec.Data; } catch { }
                            ReplayWallholesApply.Apply(rec.Data);
                            return;
                        }

                        // 首字节 26 = 水晶精灵染色（位置 + RGBA，本地随机色）
                        if (rec.Length > 3 && rec.Data[0] == 26)
                        {
                            ReplayCrystalsApply.Apply(rec.Data);
                            return;
                        }

                        // 首字节 28 = 商人状态（好感/敌对 + 商品列表）
                        if (rec.Length > 4 && rec.Data[0] == 28)
                        {
                            ReplayTradersApply.Apply(rec.Data);
                            return;
                        }

                        // 首字节 27 = 布娃娃肢体姿态（玩家名 + 15 根肢体）
                        if (rec.Length > 4 && rec.Data[0] == 27)
                        {
                            ReplayRagdollApply.Apply(rec.Data);
                            return;
                        }

                        // 首字节 10 = 台词（位置 + 说话者根节点名 + 文本）
                        if (rec.Length > 12 && rec.Data[0] == 10)
                        {
                            try
                            {
                                var tpos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                       BitConverter.ToSingle(rec.Data, 5));
                                int nlen2 = rec.Data[9];
                                int offT = 10;
                                string rootName = nlen2 > 0 ? System.Text.Encoding.UTF8.GetString(rec.Data, offT, nlen2) : "";
                                offT += nlen2;
                                int tlen = BitConverter.ToUInt16(rec.Data, offT);
                                string ttext = System.Text.Encoding.UTF8.GetString(rec.Data, offT + 2, tlen);

                                // 7.5+ 末尾多一段 [玩家名长度 u8][玩家名]（老文件没有，按剩余字节判断）
                                string pname = "";
                                int after = offT + 2 + tlen;
                                if (after + 1 <= rec.Length)
                                {
                                    int n2 = rec.Data[after];
                                    if (n2 > 0 && after + 1 + n2 <= rec.Length)
                                        pname = System.Text.Encoding.UTF8.GetString(rec.Data, after + 1, n2);
                                }
                                ReplayTalker.Show(rootName, tpos, ttext, pname);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 台词应用失败 " + e.Message); }
                            return;
                        }

                        // 首字节 9 = 聊天消息（tag + 文本），回放时直接喂回游戏的聊天栏
                        if (rec.Length > 9 && rec.Data[0] == 8)
                        {
                            try
                            {
                                var bp = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                     BitConverter.ToSingle(rec.Data, 5));
                                string bname = System.Text.Encoding.UTF8.GetString(rec.Data, 9, rec.Length - 9);
                                var bloodPrefab = ReplayTracer.FindPrefab(bname);
                                if (bloodPrefab != null)
                                    UnityEngine.Object.Instantiate(bloodPrefab, new Vector3(bp.x, bp.y, 0f), Quaternion.identity);
                                else if (_fxMissLogs < 5) { _fxMissLogs++; ReplayLog.Warn("replay: 找不到血迹预制体 " + bname); }
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 血迹生成失败 " + e.Message); }
                            return;
                        }

                        // 首字节 7 = 守卫姿势（位置/缩放/手臂/头/激光/行走帧/状态位/名字）
                        if (rec.Length >= 28 && rec.Data[0] == 7)
                        {
                            try
                            {
                                var gpos2 = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                        BitConverter.ToSingle(rec.Data, 5));
                                int nlen = rec.Data[27];
                                string gname = nlen > 0 && rec.Length >= 28 + nlen
                                    ? System.Text.Encoding.UTF8.GetString(rec.Data, 28, nlen) : "";
                                ReplayGuardPose.Apply(
                                    gname,
                                    gpos2,
                                    BitConverter.ToSingle(rec.Data, 9),
                                    BitConverter.ToSingle(rec.Data, 13),
                                    BitConverter.ToSingle(rec.Data, 17),
                                    BitConverter.ToSingle(rec.Data, 21),
                                    rec.Data[25],
                                    rec.Data[26]);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 守卫姿势应用失败 " + e.Message); }
                            return;
                        }

                        // 首字节 5 = 泛化死亡（位置 + "类型名|方法名" + 参数个数）
                        if (rec.Length > 10 && rec.Data[0] == 5)
                        {
                            var gpos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                   BitConverter.ToSingle(rec.Data, 5));
                            int pc = rec.Data[9];
                            string spec = System.Text.Encoding.UTF8.GetString(rec.Data, 10, rec.Length - 10);
                            var parts = spec.Split('|');
                            string tn = parts.Length > 0 ? parts[0] : spec;
                            string mn = parts.Length > 1 ? parts[1] : "";
                            string on = parts.Length > 2 ? parts[2] : "";

                            try
                            {
                                MonoBehaviour best = null;
                                if (on.Length > 0)
                                {
                                    foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                                    {
                                        if (mb == null || mb.GetType().Name != tn || mb.gameObject.name != on) continue;
                                        best = mb; break;
                                    }
                                }
                                if (best == null)
                                {
                                    float bestD = 4f;
                                    foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                                    {
                                        if (mb == null || mb.GetType().Name != tn) continue;
                                        float dd = Vector2.Distance(mb.transform.position, gpos);
                                        if (dd < bestD) { bestD = dd; best = mb; }
                                    }
                                }

                                if (best != null && mn.Length > 0)
                                {
                                    var mi = best.GetType().GetMethod(mn,
                                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                    if (mi != null)
                                    {
                                        object[] dargs = null;
                                        var dparams = mi.GetParameters();
                                        if (dparams.Length > 0)
                                        {
                                            dargs = new object[dparams.Length];
                                            for (int i = 0; i < dparams.Length; i++)
                                                dargs[i] = dparams[i].ParameterType.IsValueType
                                                    ? Activator.CreateInstance(dparams[i].ParameterType)
                                                    : null;
                                        }
                                        mi.Invoke(best, dargs);
                                        _deathReplays++;
                                        if (_deathReplays <= 6)
                                            ReplayLog.Info("replay: 死亡重放 " + tn + "." + mn + "/" + pc);
                                    }
                                    else ReplayLog.Warn("replay: 找不到死亡方法 " + tn + "." + mn);
                                }
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 死亡重放失败 " + e.Message); }
                            return;
                        }

                        // 首字节 4 = 怪物死亡（旧格式：位置 + 名字）→ 兼容旧录像
                        if (rec.Length > 9 && rec.Data[0] == 4)
                        {
                            var dpos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                   BitConverter.ToSingle(rec.Data, 5));
                            try
                            {
                                SpiderHandler best = null;
                                float bestD = 4f;
                                foreach (var sh in UnityEngine.Object.FindObjectsOfType<SpiderHandler>())
                                {
                                    if (sh == null) continue;
                                    float dd = Vector2.Distance(sh.transform.position, dpos);
                                    if (dd < bestD) { bestD = dd; best = sh; }
                                }
                                if (best != null) best.AnimalDeath();
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 怪物死亡重放失败 " + e.Message); }
                            return;
                        }

                        // 首字节 3 = 攻击姿势意图（gun, gunangle, 位置）
                        if (rec.Length >= 14 && rec.Data[0] == 3)
                        {
                            bool gun = rec.Data[1] != 0;
                            float ang = BitConverter.ToSingle(rec.Data, 2);
                            var ppos = new Vector2(BitConverter.ToSingle(rec.Data, 6),
                                                   BitConverter.ToSingle(rec.Data, 10));

                            try
                            {
                                Body best = null;
                                float bestD = 3f;
                                foreach (var kv2 in ScavPlayer.BodyToPlayerDict)
                                {
                                    var bd2 = kv2.Value != null ? kv2.Value.body : null;
                                    if (bd2 == null) continue;
                                    float dd = Vector2.Distance(bd2.transform.position, ppos);
                                    if (dd < bestD) { bestD = dd; best = bd2; }
                                }
                                if (best != null && best.armsAnimator != null)
                                {
                                    best.armsAnimator.SetBool("gun", gun);
                                    if (gun) best.armsAnimator.SetFloat("gunangle", ang);
                                }
                            }
                            catch { }
                            return;
                        }

                        // 首字节 19 = 停歌（原版"成就音效"那一套会先掐掉所有音乐）
                        if (rec.Length >= 1 && rec.Data[0] == 19)
                        {
                            try
                            {
                                var mmS = ReplayMusic.MM;
                                if (mmS != null) { mmS.StopSong(); ReplayMusic.OnStopSong(); }
                                if (_musicCtlLogs++ < 8) ReplayLog.Info("replay: 停歌（原版在这停了）");
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 停歌失败 " + e.Message); }
                            return;
                        }

                        // 首字节 25 = 起某条 drone（[25][index]），与 20 对称
                        if (rec.Length >= 2 && rec.Data[0] == 25)
                        {
                            try
                            {
                                var mmS2 = ReplayMusic.MM;
                                int si2 = rec.Data[1];
                                if (mmS2 != null) mmS2.StartDrone(si2);
                                if (_musicCtlLogs++ < 8) ReplayLog.Info("replay: 起 drone " + si2);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 起 drone 失败 " + e.Message); }
                            return;
                        }

                        // 首字节 20 = 停某条 drone（[20][index]）
                        if (rec.Length >= 2 && rec.Data[0] == 20)
                        {
                            try
                            {
                                var mmD = ReplayMusic.MM;
                                int di = rec.Data[1];
                                if (mmD != null) mmD.StopDrone(di);
                                if (_musicCtlLogs++ < 8) ReplayLog.Info("replay: 停 drone " + di);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 停 drone 失败 " + e.Message); }
                            return;
                        }

                        // 首字节 22 = 音效 + clip 时长（用来在同名变体里挑对的那个）
                        if (rec.Length > 22 && rec.Data[0] == 22)
                        {
                            try
                            {
                                var p22 = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                      BitConverter.ToSingle(rec.Data, 5));
                                byte f22 = rec.Data[9];
                                float v22 = BitConverter.ToSingle(rec.Data, 10);
                                float t22 = BitConverter.ToSingle(rec.Data, 14);
                                float l22 = BitConverter.ToSingle(rec.Data, 18);
                                string n22 = System.Text.Encoding.UTF8.GetString(rec.Data, 22, rec.Length - 22);
                                PlayRecordedSound(n22, p22, (f22 & 1) != 0, (f22 & 2) != 0, (f22 & 4) != 0, v22, t22, l22);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 音效失败 " + e.Message); }
                            return;
                        }

                        // 首字节 21 = 音效（带完整参数：is2D / ignoreMixer / noReverb / 音量 / 音高）
                        //   ignoreMixer 是关键：成就音效故意绕过混音器，否则会被 MusicManager 压到听不见
                        if (rec.Length > 18 && rec.Data[0] == 21)
                        {
                            try
                            {
                                var spos = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                       BitConverter.ToSingle(rec.Data, 5));
                                byte fl = rec.Data[9];
                                float vol = BitConverter.ToSingle(rec.Data, 10);
                                float pit = BitConverter.ToSingle(rec.Data, 14);
                                string sclip = System.Text.Encoding.UTF8.GetString(rec.Data, 18, rec.Length - 18);
                                PlayRecordedSound(sclip, spos, (fl & 1) != 0,
                                                  (fl & 2) != 0, (fl & 4) != 0, vol, pit);
                                if (_globalSoundLogs++ < 12)
                                    ReplayLog.Info("replay: 音效 " + sclip + " 2D=" + ((fl & 1) != 0)
                                        + " ignoreMixer=" + ((fl & 2) != 0));
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 音效失败 " + e.Message); }
                            return;
                        }

                        // 首字节 18 = 全局(2D)音效（成就/UI/剧情）——必须按 2D 播，否则听见不到
                        if (rec.Length > 10 && rec.Data[0] == 18)
                        {
                            try
                            {
                                var gpos2 = new Vector2(BitConverter.ToSingle(rec.Data, 1),
                                                        BitConverter.ToSingle(rec.Data, 5));
                                string gclip = System.Text.Encoding.UTF8.GetString(rec.Data, 10, rec.Length - 10);
                                PlayRecordedSound(gclip, gpos2, true, false, false, 1f, 1f);
                                if (_globalSoundLogs++ < 12) ReplayLog.Info("replay: 全局音效 " + gclip);
                            }
                            catch (Exception e) { ReplayLog.Warn("replay: 全局音效失败 " + e.Message); }
                            return;
                        }

                        // 首字节 2 = 音效（名字 + 坐标）
                        if (rec.Length > 9 && rec.Data[0] == 2)
                        {
                            int nameEnd2 = rec.Length - 8;
                            if (nameEnd2 > 1)
                            {
                                string clip = System.Text.Encoding.UTF8.GetString(rec.Data, 1, nameEnd2 - 1);
                                var pos2 = new Vector2(BitConverter.ToSingle(rec.Data, nameEnd2),
                                                       BitConverter.ToSingle(rec.Data, nameEnd2 + 4));
                                PlayRecordedSound(clip, pos2, false, false, false, 1f, 1f);
                            }
                            return;
                        }

                        // 首字节 1 = 弹道线段
                        if (rec.Length >= 17 && rec.Data[0] == 1)
                        {
                            var o = new Vector3(BitConverter.ToSingle(rec.Data, 1), BitConverter.ToSingle(rec.Data, 5), 0f);
                            var d = new Vector3(BitConverter.ToSingle(rec.Data, 9), BitConverter.ToSingle(rec.Data, 13), 0f);

                            int pellets = rec.Length >= 22 ? rec.Data[17] : 1;
                            float spread = rec.Length >= 22 ? BitConverter.ToSingle(rec.Data, 18) : 0f;

                            if (pellets <= 1)
                            {
                                ReplayTracer.Fire(o, d.normalized);
                            }
                            else
                            {
                                // 霰弹：按弹丸数和散布画多条
                                float baseAng = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
                                float step = pellets > 1 ? (spread > 0f ? spread : 4f) : 0f;
                                for (int pi = 0; pi < Mathf.Min(pellets, 12); pi++)
                                {
                                    float off = (pi - (pellets - 1) * 0.5f) * step;
                                    float a = (baseAng + off) * Mathf.Deg2Rad;
                                    ReplayTracer.Fire(o, new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f));
                                }
                            }

                            // 手臂后坐（找附近的玩家身体）
                            try
                            {
                                foreach (var p in ScavPlayer.BodyToPlayerDict)
                                {
                                    if (p.Value == null || p.Value.body == null) continue;
                                    if (Vector2.Distance(p.Value.body.transform.position, o) > 3f) continue;
                                    ReplayRecoil.Kick(p.Value.body, d.normalized);
                                    break;
                                }
                            }
                            catch { }
                            return;
                        }

                        int nameEnd = rec.Length - 8;
                        if (nameEnd <= 0) return;
                        string name = System.Text.Encoding.UTF8.GetString(rec.Data, 0, nameEnd);
                        var pos = new Vector3(BitConverter.ToSingle(rec.Data, nameEnd),
                                              BitConverter.ToSingle(rec.Data, nameEnd + 4), 0f);

                        // 名字里带 (Clone) 的，取原始预制体名
                        string baseName = name.Replace(" (Clone)", "").Replace("(Clone)", "").Trim();

                        // 枪口焰：ReplayTracer.Fire 调 TurretScript.Shoot 时已经生成过一份，
                        // 这里再放一遍就是双份。
                        if (baseName.IndexOf("Muzzle", StringComparison.OrdinalIgnoreCase) >= 0) return;

                        // 0) 枪口类粒子：优先用玩家手上那把枪自带的系统（不同武器配置不同）
                        if (name.IndexOf("Muzzle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Laser", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Cut", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            foreach (var kv in ScavPlayer.BodyToPlayerDict)
                            {
                                var bd = kv.Value != null ? kv.Value.body : null;
                                if (bd == null) continue;
                                var held = bd.GetItem(bd.handSlot);
                                if (held == null) continue;
                                foreach (var ps in held.GetComponentsInChildren<ParticleSystem>(true))
                                {
                                    if (ps == null || ps.gameObject == null) continue;
                                    if (ps.gameObject.name != baseName && ps.gameObject.name != name) continue;
                                    ps.Play();
                                    _fxCount++;
                                    return;
                                }
                            }
                        }

                        // 1) 先按预制体实例化（克隆类特效必须这样复原）
                        var prefab = Resources.Load<GameObject>(baseName);
                        if (prefab == null) prefab = Resources.Load<GameObject>(name);
                        if (prefab != null)
                        {
                            var go = UnityEngine.Object.Instantiate(prefab, pos, Quaternion.identity);
                            go.name = baseName;
                            var ps0 = go.GetComponent<ParticleSystem>();
                            if (ps0 != null) ps0.Play();
                            _fxCount++;
                            return;
                        }

                        // 2) 退而求其次：场景里有同名系统，挪过去播
                        foreach (var ps in Resources.FindObjectsOfTypeAll<ParticleSystem>())
                        {
                            if (ps == null || ps.gameObject == null) continue;
                            if (ps.gameObject.name != baseName && ps.gameObject.name != name) continue;
                            if (!ps.gameObject.scene.IsValid()) continue;
                            ps.transform.position = pos;
                            ps.Play();
                            _fxCount++;
                            return;
                        }

                        // 3) 都没有就跳过（避免用错特效）
                        if (_fxMissLogs < 5) { _fxMissLogs++; ReplayLog.Warn("replay: 找不到粒子 " + name); }
                    }
                    catch (Exception e) { ReplayLog.Warn("replay: 粒子特效失败 " + e.Message); }
                    return;

                case ReplayKind.Unicast:
                    // TODO: 单播（商人快照 / 私有 UI）先按"全知"处理，等 P1 加了 POV 开关再过滤
                    break;
            }

            // 引导类消息到达后，才允许回放层去"跳过等待"——否则客户端会在收到种子前自行生成世界，
            // 白耗一遍随机数，导致战利品和录像对不上。
            if (!BootstrapDone && rec.Length > 0)
            {
                byte id = rec.Data[0];
                if (id == (byte)NetmsgId.StartGameAnnouncement || id == (byte)NetmsgId.GenerateWorld_SeedAnnounce)
                {
                    BootstrapDone = true;
                    ReplayLog.Info("replay: 引导消息已到达 (msgid=" + id + ")，开始接管等待标志");
                    _justAnnounced = true;

                    // 只在第一次引导消息后等世界；换层时会有第二条种子公告，那里不能停
                    if (!_gateUsed)
                    {
                        _waitingForWorld = true;
                        _waitStarted = Time.realtimeSinceStartup;
                        ReplayLog.Info("replay: 暂停投递，等待世界生成完成");
                    }

                }
            }

            // 引导消息进客户端前后的现场快照（HANDOVER 6.1：确认 StartGame 到底有没有被客户端处理）
            bool isBootstrapMsg = rec.Length > 0
                && (rec.Data[0] == (byte)NetmsgId.StartGameAnnouncement || rec.Data[0] == (byte)NetmsgId.GenerateWorld_SeedAnnounce);
            if (isBootstrapMsg)
                ReplayLog.Info("replay: 投递引导 msgid=" + rec.Data[0] + " -> " + ReplayDiag.SceneState());

            try
            {
                ReplayBridge.InvokeClientMessage((knetid)(ushort)Net.SERVER_CLIENTID, new NetDataReader(rec.Data));

                if (isBootstrapMsg)
                    ReplayLog.Info("replay: 引导已交给客户端 msgid=" + rec.Data[0] + " -> " + ReplayDiag.SceneState()
                        + "（场景加载是协程，2 秒后的 diag 行才是结果）");

                if (_justAnnounced)
                {
                    _justAnnounced = false;
                    if (_reader != null && _reader.Meta.TryGetValue("rng0", out var want))
                    {
                        ReplayRecorder.GetRandomState(out int a, out int b, out int c, out int d);
                        string got = a + "," + b + "," + c + "," + d;
                        ReplayLog.Info("replay: 开局随机状态比对 " + (got == want ? "一致" : "已分叉")
                            + " | 录像=" + want + " | 当前=" + got);
                    }
                }
            }
            catch (Exception e)
            {
                ReplayLog.Warn("replay: 投递失败 kind=" + rec.Kind + " -> " + e.GetType().Name + ": " + e.Message);
            }
        }

        public static void Pause(bool paused)
        {
            IsPaused = paused;
            ReplayLog.Info("replay: " + (paused ? "暂停" : "继续"));
        }

        public static void TogglePause() => Pause(!IsPaused);

        public static void SetSpeed(float speed)
        {
            Speed = Mathf.Clamp(speed, 0.25f, 8f);
            ReplayLog.Info("replay: 速度 " + Speed + "x");
        }

        /// <summary>按 tick 跳转。P0 仍只移动读指针，实体不会回退（需要关键帧 + 重置才行）。</summary>
        public static void SeekToTick(long tick)
        {
            if (_reader == null) return;
            long at = _reader.SeekToTick(tick);
            _clockTicks = at;
            _hasPending = false;
            ReplayLog.Info("replay: 跳到 tick " + at + "（" + (at / Math.Max(1, _reader.TickRate)) + "s）");
        }

        /// <summary>按毫秒跳转（界面用）：走块索引里的 StartMs，不靠 tickrate 换算。</summary>
        /// <summary>
        /// 跳到指定时间（保本版）：重载场景 → 完整重放 → 静默快进到目标。
        /// 不做增量状态重置，保证正确性；代价是每次 seek 要重载场景（约 2~4 秒）。
        /// </summary>
        public static void Seek(uint timeMs)
        {
            string path = Path;
            if (string.IsNullOrEmpty(path)) return;

            ReplayLog.Info("replay: seek -> " + (timeMs / 1000) + "s（重载场景重新播放）");

            _restartTargetMs = timeMs;
            _restartPending = true;
            _restartNotBefore = Time.realtimeSinceStartup + 0.3f;
            _seekRequestedAt = Time.realtimeSinceStartup;
            HookSceneLoaded();

            try { ReplayBridge.DestroyAllClientEntities(); } catch { }

            // 先精确干掉我们亲手绑过的那个空壳（不依赖名字/组件猜测）
            try
            {
                var shell = ReplayMode.ShellPlayer;
                if (shell != null && shell.gameObject != null)
                {
                    ReplayLog.Info("replay: seek 销毁已绑定的空壳 " + shell.gameObject.name);
                    UnityEngine.Object.DestroyImmediate(shell.gameObject);
                }
                var sb2 = ReplayMode.ShellBody;
                if (sb2 != null && sb2.gameObject != null)
                {
                    ReplayLog.Info("replay: seek 销毁空壳身体 " + sb2.gameObject.name);
                    UnityEngine.Object.DestroyImmediate(sb2.gameObject);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 销毁空壳失败 " + e.Message); }
            finally { ReplayMode.ShellPlayer = null; ReplayMode.ShellBody = null; }

            try
            {
                int killedNow = ReplayBridge.DestroyAllPlayers();
                if (killedNow > 0) ReplayLog.Info("replay: seek 前清理玩家对象 " + killedNow + " 个");
            }
            catch { }
            Stop("seek-reload");

            try { SceneManager.LoadScene("SampleScene"); }
            catch (Exception e) { ReplayLog.Error("replay: 重载场景失败 " + e.Message); _restartPending = false; }
        }

        /// <summary>由插件 Update 每帧调用：等场景就绪后从目标时间重新开始播放。</summary>
        static float _restartLogAt;

        public static void TickRestart()
        {
            if (!_restartPending) return;
            if (Time.realtimeSinceStartup < _restartNotBefore) return;

            // 必须等到"这次 seek 之后"发生的那次场景加载完成。
            // 以前只看场景名——旧场景本来就叫 SampleScene，于是常常在重载真正开始前就 Begin，
            // 上一局的身体/空壳还在场上（日志里 dump 能看到 Body_XXX）。
            HookSceneLoaded();
            if (_lastSceneLoadedAt < _seekRequestedAt)
            {
                if (Time.realtimeSinceStartup - _restartNotBefore > 20f)
                    ReplayLog.Warn("replay: 等 sceneLoaded 超时 20s，继续尝试");
                else return;
            }

            string sceneName = "";
            try { sceneName = SceneManager.GetActiveScene().name; } catch { }

            bool sceneReady = string.Equals(sceneName, "SampleScene", StringComparison.OrdinalIgnoreCase);

            // 场景名在内容建好之前就已经是 SampleScene，要再等世界真的存在
            bool worldReady = false;
            try { worldReady = WorldGeneration.world != null && WorldGeneration.world.worldExists; } catch { }

            float waited = Time.realtimeSinceStartup - _restartNotBefore;

            if (!sceneReady || (!worldReady && waited < 8f))
            {
                if (Time.realtimeSinceStartup >= _restartLogAt)
                {
                    _restartLogAt = Time.realtimeSinceStartup + 2f;
                    ReplayLog.Info("replay: 等待场景/世界就绪… 场景=[" + sceneName + "] 世界=" + worldReady
                        + " 已等 " + waited.ToString("0.0") + "s");
                }
                // 超过 25 秒还没等到就强行开始，避免永久卡住
                if (waited < 25f) return;
                ReplayLog.Warn("replay: 等场景超时，直接开始播放（场景=[" + sceneName + "]）");
            }

            _restartPending = false;
            ReplayMode.DumpPlayerLikeObjects("preBegin");
            ReplayMode.ScheduleDump(3f);
            if (!Begin(Path))
            {
                ReplayLog.Error("replay: seek 重启失败");
                return;
            }
            // 从 0 静默快进到目标
            _seekTargetMs = _restartTargetMs;
            _seeking = _restartTargetMs > 0;
            _seekStartMs = (int)(Time.realtimeSinceStartup * 1000);
            _seekDispatched = 0;
            ReplayLog.Info("replay: 正在快进到 " + (_restartTargetMs / 1000) + "s");
        }
    }
}