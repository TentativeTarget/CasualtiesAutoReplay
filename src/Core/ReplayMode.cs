using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// 回放模式的护栏。
    /// P0 做到：标记模式、自动把相机挂到某个玩家身上、禁止本地写盘。
    /// TODO(verify): 本地输入还没完全锁死 —— 回放客户端没有真实的本地玩家，
    /// 但客户端仍可能把某个 player 当成 local。P1 要加 PlayerCamera 输入前缀补丁。
    /// </summary>
    internal static class ReplayMode
    {
        public static bool Active { get; private set; }

        static PropertyInfo _serverGenProp;
        static PropertyInfo _reminderProp;
        static FieldInfo _reminderField;
        static FieldInfo _genParamsUsedField;
        static FieldInfo _instantiatingField;
        static bool _mirrorInit;
        static float _genStuckSince = -1f;
        static bool _forcedGenDone;
        static bool _loadingHidden;
        static float _enterAt;
        static bool _wasGenerating;
        static float _genLogAt;
        static float _inputLogAt;
        static int _lastChunkSeen;
        static float _chunkIdleSince;
        static int _lastTerrainSample = -1;
        static float _terrainStableSince;
        static float _nextWorldState;
        static bool _skyDone;
        static int _skyAttempts;
        static float _nextSkyTry;
        static int _bgBiome = int.MinValue;
        static bool _bgDone;
        static float _nextBgTry;
        static Color? _recordedSky;
        static float _recordedRain;

        static int? _recordedBiome;

        public static void SetRecordedBiome(int biome) => _recordedBiome = biome;

        public static void SetRecordedSky(Color color, float rain)
        {
            _recordedSky = color;
            _recordedRain = rain;
        }

        /// <summary>
        /// 客户端在 "WorldPlacePlayer / FinishWorldGeneration" 里有两个"等服务器回话"的死循环：
        ///   while (ServerIsGeneratingWorld || !_last_reminderpack_while_generating_received)
        /// 这两个标志本来是服务器单播消息置上的，而单人开房的录像里根本没有这些消息。
        /// 回放时直接替客户端把它们置成"已完成"，否则会永远卡在加载界面。
        /// </summary>
        /// <summary>
        /// 兜底：回放时世界生成可能卡在某个只存在于真实对局的等待点上。
        /// 卡超过 15 秒就强制把 generatingWorld 置 false，让客户端继续走到"已进世界"。
        /// </summary>
        static void WatchWorldGen()
        {
            var w = WorldGeneration.world;
            bool generating = w != null && w.worldExists && w.generatingWorld;

            // 只在"开始新一次生成"的那一刻复位一次；每帧复位会导致遮罩每帧被关、日志刷屏
            if (!generating)
            {
                if (_wasGenerating)
                {
                    _wasGenerating = false;
                    _genStuckSince = -1f;
                    _forcedGenDone = false;
                    _bgDone = false;
                    _skyDone = false;
                }
                return;
            }
            float now = Time.unscaledTime;
            if (!_wasGenerating)
            {
                _wasGenerating = true;
                _loadingHidden = false;   // 新一层：遮罩会重新出现，允许再关一次
                _lastChunkSeen = ReplayPump.DispatchedChunks;
                _chunkIdleSince = now;
                _lastTerrainSample = -1;
                _terrainStableSince = now;
            }
            if (_genStuckSince < 0) _genStuckSince = now;

            // 诊断：生成阶段到底卡在哪个标志上
            if (Time.unscaledTime >= _genLogAt)
            {
                _genLogAt = Time.unscaledTime + 3f;
                try
                {
                    ReplayLog.Info("replay: 生成中 " + (now - _genStuckSince).ToString("0.0") + "s"
                        + " generatingWorld=" + w.generatingWorld
                        + " worldExists=" + w.worldExists
                        + " chunks=" + ReplayPump.DispatchedChunks
                        + " les=" + ReplayPump.DispatchedLes);
                }
                catch (Exception e) { ReplayLog.Warn("replay: 生成诊断失败 " + e.Message); }
            }
            // 判定"停滞"：区块数据长时间不再增长才是真卡住。
            // 录制端的快照是 60 秒一次，客户端在两次快照之间会一直认为"还在生成"，
            // 用固定超时会把正常等待误判成卡死。
            int chunks = ReplayPump.DispatchedChunks;
            if (chunks != _lastChunkSeen)
            {
                _lastChunkSeen = chunks;
                _chunkIdleSince = now;
            }

            // 真正的进度是“方块数组在变”，不是“区块记录还在来”——记录可以一直有，但一块都写不进去。
            int sample = ReplayPump.WorldSampleNonZeroPublic;
            if (sample != _lastTerrainSample)
            {
                _lastTerrainSample = sample;
                _terrainStableSince = now;
            }

            float idle = now - _chunkIdleSince;
            float total = now - _genStuckSince;
            float still = now - _terrainStableSince;

            if (ReplayGenState.Enabled)
            {
                // v7.7（5.5.5）：生成起止本应交给客户端自己的协程，但 Patched_GenerateWorld 有一条
                // `if (!Net.IsRunning) yield break;` 的早退路径，协程一退出 generatingWorld 就永远是 true，
                // 回放会一直停在“生成中”（实测 33 秒不动、loadingText 一直是等服务器）。
                // 所以 v7.7 也要兜底，判据换成“地形样本长时间没变化”，避免把“只是慢”误判成卡死。
                // 25 秒太久：实测采样 25 秒不动、玩家已经在空地上走了半分钟才等到地形补写。
                // 真生成时方块是连续在写的，10 秒不动基本可以断定协程停了。
                if (still < 10f || total < 12f) return;
            }
            else
            {
                if (idle < 6f && total < 90f) return;   // 旧录像：维持原来的判据
            }

            _forcedGenDone = true;
            try
            {
                w.generatingWorld = false;
                ReplayLog.Warn("replay: 生成停滞（地形 " + still.ToString("0.0") + "s 没变化，共等 "
                    + total.ToString("0.0") + "s，样本 " + sample + "/64），强制结束生成阶段");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 强制结束生成失败 " + e.Message); }
        }

        /// <summary>
        /// 加载遮罩是生成协程结尾关的，回放绕过了那段，所以这里自己关。
        /// 从 world.loadingText 往上找带 load/screen/panel/fade 字样的父节点。
        /// </summary>
        static void HideLoadingOverlay()
        {
            if (_loadingHidden) return;
            var w = WorldGeneration.world;
            if (w == null || !w.worldExists) return;

            // 换层（biomeDepth 变了）→ 上一层的背景块必须作废，
            // 否则 count 已经"够了"，就永远不会用新层的贴图重建（NKL 2026-12-04：
            // 第 4 层看到既不是 0 层也不是 4 层的东西，就是旧块留着 + 旧贴图）。
            int biomeNow = 0;
            try { biomeNow = w.biomeDepth; } catch { }
            if (biomeNow != _bgBiome)
            {
                _bgBiome = biomeNow;
                _bgDone = false;
                ClearParallaxBackgrounds(w);
            }

            // 什么时候算“地形铺完”：
            //   ① 原版的 generatingWorld 已经落下；或
            //   ② v7.7：引导完成、已经投递过区块、生成状态机不在缓冲/等待；或
            //   ③ 兜底：进回放 15 秒且已经有区块投递（避免客户端协程永远等服务器）
            bool ready = !w.generatingWorld;
            if (!ready && ReplayGenState.Enabled)
            {
                // 等到“开局地形已经整批写完”再关遮罩，避免玩家看着区块被逐块替换
                ready = ReplayPump.BootstrapDone && ReplayPump.TerrainReadyPublic;
            }
            if (!ready && Time.unscaledTime - _enterAt > 15f && ReplayPump.DispatchedChunks > 0)
                ready = true;
            if (!ready) return;

            try
            {
                var t = w.loadingText != null ? w.loadingText.transform : null;
                if (t == null) return;

                var chain = new System.Text.StringBuilder();
                Transform chosen = null;
                for (var p = t; p != null; p = p.parent)
                {
                    chain.Append(p.name).Append(" < ");
                    if (chosen == null)
                    {
                        string n = p.name.ToLowerInvariant();
                        if (n.Contains("load") || n.Contains("screen") || n.Contains("panel") || n.Contains("fade"))
                            chosen = p;
                    }
                    if (p.parent == null) break;
                }

                if (chosen == null)
                {
                    _loadingHidden = true;
                    ReplayLog.Warn("replay: 没找到加载遮罩节点，层级=" + chain);
                    return;
                }

                try { ReplayUiAssets.CaptureLoadingArt(chosen); } catch { }
                chosen.gameObject.SetActive(false);
                _loadingHidden = true;
                ReplayLog.Info("replay: 已关闭加载遮罩 '" + chosen.name + "'，层级=" + chain);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 关闭加载遮罩失败 " + e.Message); }
        }

        /// <summary>
        /// 天空背景由 ServerWorldStateSingleton.Deserialize() 创建，而客户端只在收到
        /// CLIENT_SetTimeScaleRelay 时才调它。录像里没有这条消息 → 天空永远不出现。
        /// </summary>
        static void ApplyWorldState()
        {
            float now = Time.unscaledTime;
            if (now < _nextWorldState) return;
            _nextWorldState = now + 0.5f;
            try
            {
                if (_skyDone) return;

                var st = ClientMain.ServerWorldState;
                // 单例里确实有背景数据 → 用真实颜色
                if (st != null && st.has_surface_bg.Value)
                {
                    st.Deserialize();
                    if (WorldMP.HasSkyBackground(out _))
                    {
                        _skyDone = true;
                        ReplayLog.Info("replay: 天空背景已按服务器状态创建");
                        return;
                    }
                }

                // 否则一次性兜底。注意：绝对不能反复调 Deserialize，
                // 它会因为 has_surface_bg=false 把背景删掉，形成"每 0.5 秒删一次"的闪烁。
                if (_recordedSky != null && WorldGeneration.world != null && WorldGeneration.world.worldExists)
                {
                    WorldMP.CreateSkyBackground(_recordedSky.Value, _recordedRain);
                    _skyDone = true;
                    ReplayLog.Info("replay: 天空背景已按录像头里的颜色创建");
                    return;
                }

                // 已经有一层天空就别再造了：seek 重载后 HasSkyBackground 可能短暂为假，
                // 不加这个判断会一层层叠上去（用户看到的"多叠加一层视效"）。
                if (WorldMP.HasSkyBackground(out _)) { _skyDone = true; return; }

                // 兜底背景会被 "清空本地物件" 步骤删掉，所以允许有限次重试
                if (WorldGeneration.world != null && WorldGeneration.world.worldExists
                    && _skyAttempts < 5 && now >= _nextSkyTry)
                {
                    _skyAttempts++;
                    _nextSkyTry = now + 2f;
                    Color col = _recordedSky ?? WorldGeneration.world.skyColors.Evaluate(0.5f);
                    try { WorldMP.CreateSkyBackground(col, _recordedRain); } catch { }
                    if (WorldMP.HasSkyBackground(out _))
                    {
                        _skyDone = true;
                        ReplayLog.Info("replay: 天空背景已创建（第 " + _skyAttempts + " 次尝试，颜色 " + col + "）");
                    }
                    else
                    {
                        ReplayLog.Warn("replay: 建背景失败（第 " + _skyAttempts + " 次，颜色 " + col + "）");
                    }
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 世界状态应用失败 " + e.Message); }
        }

        /// <summary>
        /// 游戏的视差背景层（Terraria 那种）由 WorldGeneration.WorldCreateBackground() 生成，
        /// 正常走生成协程时会被调用；回放绕过了那段，所以 backgrounds 列表是空的 → 背景一片黑。
        /// </summary>
        static WorldGeneration _lastWorld;   // 场景重载后是新实例

        /// <summary>读当前世界真实背景贴图，用于校准卡片图（每层只要一次）。</summary>
        static void CalibrateBiomeArt()
        {
            try
            {
                var w = WorldGeneration.world;
                if (w == null || !w.worldExists || w.generatingWorld) return;

                int biome = w.biomeDepth;
                var t = w.GetType();
                var f = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

                var list = t.GetField("backgrounds", f)?.GetValue(w) as System.Collections.IList;
                if (list != null)
                {
                    foreach (var item in list)
                    {
                        var comp = item as Component;
                        if (comp == null) continue;
                        var sr = comp.GetComponent<SpriteRenderer>();
                        if (sr == null || sr.sprite == null) continue;
                        ReplayUiAssets.NoteBiomeArt(biome, sr.sprite.texture);
                        return;
                    }
                }
            }
            catch { }
        }

        static void EnsureParallaxBackgrounds()
        {
            float now = Time.unscaledTime;
            if (now < _nextBgTry) return;
            _nextBgTry = now + 2f;

            // 世界实例换了（seek 重载）→ 之前的"已完成"标记作废
            var cur = WorldGeneration.world;
            if (cur != _lastWorld)
            {
                _lastWorld = cur;
                _bgDone = false;
                _skyDone = false;
                _skyAttempts = 0;
            }

            var w = WorldGeneration.world;
            if (w == null || !w.worldExists) return;
            // 注意：**不能**再挡 generatingWorld。回放里生成状态机收不了尾
            // （日志实测 "生成中 9.0s generatingWorld=True worldExists=True" 一直刷），
            // 而 CreateBackground 只依赖 chunks 数组 + biome，跟生成状态机无关。
            // 之前挡了它，等于永远不建 → ChunkBack=0 → 没有瓦片的地方（房间/空气）全是黑的。

            try
            {
                var t = w.GetType();
                var listField = t.GetField("backgrounds", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var list = listField?.GetValue(w) as System.Collections.IList;
                int count = list?.Count ?? -1;

                var chunksField0 = t.GetField("chunks", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var chunks0 = chunksField0?.GetValue(w) as Array;
                int expect = chunks0 != null ? chunks0.Length : 0;
                if (_bgDone && count > 0 && expect > 0 && count >= expect - 2) { ReplayPump.ReapplyWallholes(); return; }
                if (count > 0) ReplayLog.Info("replay: 视差背景只有 " + count + "/" + expect + " 块，补齐");
                if (count == 0 && _bgDone) { _bgDone = false; ReplayLog.Info("replay: 视差背景丢失，重新创建"); }

                // 先试原版入口
                var createAll = t.GetMethod("WorldCreateBackground", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                createAll?.Invoke(w, null);
                count = (listField.GetValue(w) as System.Collections.IList)?.Count ?? -1;
                if (count > 0)
                {
                    t.GetMethod("UpdateAllBackgroundColors", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(w, null);
                    ReplayLog.Info("replay: 视差背景由原版入口重建，层数=" + count);
                    _bgDone = true;
                    return;
                }

                // 原版入口不干活（chunks 数组还没填）→ 自己按 biome 逐块加 ChunkBack
                if (_recordedBiome.HasValue && w.biomeDepth != _recordedBiome.Value)
                {
                    w.biomeDepth = _recordedBiome.Value;
                    ReplayLog.Info("replay: biomeDepth 已按录像设置 = " + _recordedBiome.Value);
                }

                var chunksField = t.GetField("chunks", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var chunks = chunksField?.GetValue(w) as Array;
                int biome = w.biomeDepth;
                if (chunks == null || chunks.Length == 0)
                {
                    ReplayLog.Warn("replay: 视差背景 0 层，chunks 数组为空（biome=" + biome + "）");
                    return;
                }

                string path, glowPath;
                BackgroundPaths(biome, out path, out glowPath);

                var createOne = t.GetMethod("CreateBackground", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (createOne == null) { _bgDone = true; ReplayLog.Warn("replay: 找不到 CreateBackground"); return; }

                int made = 0;
                foreach (var chunk in chunks)
                {
                    if (chunk == null) continue;
                    try
                    {
                        createOne.Invoke(w, new object[] { path, chunk, 0, false });
                        if (glowPath != null) createOne.Invoke(w, new object[] { glowPath, chunk, 1, true });
                        made++;
                    }
                    catch (Exception ex) { if (made == 0) ReplayLog.Warn("replay: CreateBackground 失败 " + ex.GetBaseException().Message); break; }
                }

                t.GetMethod("UpdateAllBackgroundColors", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(w, null);

                // 关键检查：CreateBackground 里 material = defaultMat，回放场景里那个字段可能是 null，
                // SpriteRenderer 材质为空 = 一个像素都不画（盘点却看得见它）。空就从场景里抄一个正常的材质。
                try
                {
                    Material good = null;
                    var list2 = listField.GetValue(w) as System.Collections.IList;
                    if (list2 != null)
                    {
                        int noMat = 0, noSprite = 0, n = 0;
                        string firstInfo = "-";
                        foreach (var item in list2)
                        {
                            var go = item as GameObject;
                            if (go == null) continue;
                            var sr = go.GetComponent<SpriteRenderer>();
                            if (sr == null) continue;
                            if (sr.sprite == null) noSprite++;
                            if (sr.sharedMaterial == null)
                            {
                                noMat++;
                                if (good == null) good = FindGoodSpriteMaterial();
                                if (good != null) sr.sharedMaterial = good;
                            }
                            if (n == 0)
                                firstInfo = "sprite=" + (sr.sprite != null ? sr.sprite.name : "null")
                                    + " 材质=" + (sr.sharedMaterial != null ? sr.sharedMaterial.name : "null")
                                    + " shader=" + (sr.sharedMaterial != null && sr.sharedMaterial.shader != null ? sr.sharedMaterial.shader.name : "-")
                                    + " drawMode=" + sr.drawMode + " size=" + sr.size.ToString("0") 
                                    + " 层=" + sr.sortingLayerName + " 排序=" + sr.sortingOrder
                                    + " bounds=" + sr.bounds.center.ToString("0") + "/" + sr.bounds.size.ToString("0");
                            n++;
                        }
                        ReplayLog.Info("replay: 背景墙检查 共=" + n + " 无材质=" + noMat + " 无sprite=" + noSprite
                            + " 补的材质=" + (good != null ? good.name : "无") + " | 首块 " + firstInfo);
                    }
                }
                catch (Exception e2) { ReplayLog.Warn("replay: 背景墙检查失败 " + e2.Message); }

                ReplayLog.Info("replay: 手工重建视差背景 path=" + path + (glowPath != null ? "+" + glowPath : "") + " 块数=" + made + " biome=" + biome);
                _bgDone = made > 0;
                if (_bgDone) ReplayPump.ReapplyWallholes();
            }
            catch (Exception e) { ReplayLog.Warn("replay: 重建视差背景失败 " + e.GetBaseException().Message); _bgDone = true; }
        }

        /// <summary>清掉上一层留下的视差背景块（对象销毁 + 列表清空）。</summary>
        static void ClearParallaxBackgrounds(WorldGeneration w)
        {
            try
            {
                var t = w.GetType();
                var listField = t.GetField("backgrounds", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var list = listField?.GetValue(w) as System.Collections.IList;
                if (list == null) return;
                int n = 0;
                foreach (var item in list)
                {
                    var go = item as GameObject;
                    if (go != null) { UnityEngine.Object.Destroy(go); n++; }
                }
                try { list.Clear(); } catch { }
                ReplayLog.Info("replay: 清掉上一层视差背景 " + n + " 块（切到层 " + w.biomeDepth + "）");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 清理视差背景失败 " + e.Message); }
        }

        /// <summary>从场景里任取一个能正常渲染的 SpriteRenderer 材质（用来补背景墙的空材质）。</summary>
        static Material FindGoodSpriteMaterial()
        {
            try
            {
                foreach (var sr in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
                {
                    if (sr == null || sr.sharedMaterial == null || sr.sprite == null) continue;
                    if (sr.gameObject.name.IndexOf("ChunkBack", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!sr.gameObject.activeInHierarchy) continue;
                    return sr.sharedMaterial;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 层号 → 背景图。**照抄原版** WorldGeneration.WorldCreateBackground 协程里的分支
        /// （WorldCreateBackground 的 d__207.MoveNext）：
        ///   0 rock / 1 soil / 2 sand / 3 wasteland / 4 grass / 5 ice / 6 fungal /
        ///   7 rock / 8 vents + ventsBackgroundGlow（两遍，后一遍 glow 材质）/
        ///   9 wwmr / 10 crimsonback（注意不是 crimsonBackground）/ 11 steel。
        /// 旧表只写了 0..4，5 层以后一律回退 rock —— 这就是"2 层以下（深层）背景全变岩石"的原因。
        /// glowPath 非空时，每块要多生成一张发光层（参数 1,true，和原版一致）。
        /// </summary>
        static void BackgroundPaths(int biome, out string path, out string glowPath)
        {
            glowPath = null;
            switch (biome)
            {
                case 1: path = "soilBackground"; return;
                case 2: path = "sandBackground"; return;
                case 3: path = "wastelandBackground"; return;
                case 4: path = "grassBackground"; return;
                case 5: path = "iceBackground"; return;
                case 6: path = "fungalBackground"; return;
                case 8: path = "ventsBackground"; glowPath = "ventsBackgroundGlow"; return;
                case 9: path = "wwmrBackground"; return;
                case 10: path = "crimsonback"; return;
                case 11: path = "steelBackground"; return;
                default: path = "rockBackground"; return;
            }
        }

        // ---------------- POV 绑定（纯相机跟随，不进观战模式）----------------
        static bool _povBound;
        static float _povLogAt;
        static ScavPlayer _povTarget;
        static readonly System.Collections.Generic.List<Component> _hiddenParts = new System.Collections.Generic.List<Component>();


        /// <summary>
        /// 相机跟随录像里的玩家。
        /// 不用观战模式：它会画一个中下部的面板挡视野。
        /// 也不改 ScavPlayer.LocalPlayer（那会"夺舍"，客户端开始驱动那具身体）。
        /// </summary>
        public static bool TryBindPov()
        {
            if (_povBound) return true;
            if (!ReplayPlugin.PovBinding) return false;

            ScavPlayer target = null;
            ScavPlayer local = ScavPlayer.LocalPlayer;
            try
            {
                // AllLivingPlayers 里同一个玩家可能出现多次（身体重建），改用按 id 索引的字典
                foreach (var kv in ScavPlayer.ClientIdToPlayerDict)
                {
                    var p = kv.Value;
                    if (p == null || p.body == null) continue;
                    if (target == null) target = p;
                    // 优先选“不是本地那个引用”的
                    if (!ReferenceEquals(p, local)) { target = p; break; }
                }
            }
            catch (Exception ex) { ReplayLog.Warn("replay: POV 候选查找失败 " + ex.Message); }

            if (target == null || target.body == null)
            {
                if (Time.unscaledTime >= _povLogAt)
                {
                    _povLogAt = Time.unscaledTime + 3f;
                    try
                    {
                        var sb = new System.Text.StringBuilder();
                        sb.Append("replay: POV 未找到目标，现有玩家:");
                        foreach (var kv in ScavPlayer.ClientIdToPlayerDict)
                        {
                            var pl = kv.Value;
                            if (pl == null) { sb.Append(" [null]"); continue; }
                            sb.Append(" [").Append(pl.playerName).Append(" key=").Append(kv.Key)
                              .Append(" id=").Append(pl.playerId)
                              .Append(ReferenceEquals(pl, local) ? " L" : "")
                              .Append(pl.body == null ? " nob" : " body#" + pl.body.GetInstanceID())
                              .Append("]");
                        }
                        sb.Append(" | list=").Append(ScavPlayer.AllLivingPlayers.Count);
                        ReplayLog.Info(sb.ToString());
                    }
                    catch { }
                }
                return false;
            }

            try
            {
                // 相机交给原版（跟假身）；POV 只决定"假身贴谁"，见 TickShellAnchor
                try { Spectator.SetCameraFollow(null); } catch { }
                // 不设 PlayerCamera.main.body：Together 用它判「本地玩家」（Util.IsBodyLocal），
                // 指到录像角色身上会让模组停止同步这个身体（看起来就是"角色定住"）。见 HANDOVER 8.3.6。
                _povTarget = target;
                _povBound = true;
                ReplayLog.Info("replay: 相机跟随 " + target.playerName + " (id=" + target.playerId + ")");
            }
            catch (Exception ex)
            {
                ReplayLog.Warn("replay: 相机跟随失败 " + ex);
                return false;
            }

            if (ReplayPlugin.PovHijackLocal)
            {
                try
                {
                    var prev = ScavPlayer.LocalPlayer;
                    ScavPlayer.LocalPlayer = target;   // 只换引用，不改 IsLocal
                    ReplayLog.Info("replay: LocalPlayer 已指向 " + target.playerName
                        + "（原 " + (prev != null ? prev.playerName : "null") + "）");
                }
                catch (Exception ex) { ReplayLog.Warn("replay: 切换 LocalPlayer 失败 " + ex.Message); }
            }

            HideOtherBodies(target);

            // 关键：local 可能已经等于 target（重绑时），绝不能把目标自己藏了
            if (ReplayPlugin.HideFakeBody && local != null && !ReferenceEquals(local, target))
                HideFakeBody(local);
            return true;
        }

        /// <summary>
        /// 除了 POV 目标，其余所有玩家身体都隐藏并冻结。
        /// 回放里会出现"孤儿身体"（LES 实体构造时重复 CreatePlayerPrefab，旧的被字典覆盖但身体还在场景里），
        /// 它会跟着动作渲染出莫名其妙的像素，也会挡住视线。
        /// </summary>
        static void HideOtherBodies(ScavPlayer target)
        {
            if (!ReplayPlugin.HideOtherBodies)
            {
                LogBodyList(target);   // 只诊断，不动任何东西
                return;
            }
            try
            {
                int hidden = 0;
                var camBody = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                var localBody = ScavPlayer.LocalPlayer != null ? ScavPlayer.LocalPlayer.body : null;

                // 先确认目标身体确实在字典里；不在就别hid，避免把目标一起藏了
                bool targetFound = false;
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                    if (ReferenceEquals(kv.Value, target) || ReferenceEquals(kv.Key, target.body)) { targetFound = true; break; }
                if (!targetFound)
                {
                    ReplayLog.Warn("replay: 目标身体不在 BodyToPlayerDict 中，跳过隐藏以避免误伤");
                    return;
                }

                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var b = kv.Key;
                    if (b == null) continue;
                    if (ReferenceEquals(b, target.body) || ReferenceEquals(kv.Value, target)) continue;
                    if (ReferenceEquals(b, camBody) || ReferenceEquals(b, localBody)) continue;
                    var rb = b.GetComponent<Rigidbody2D>();
                    if (rb != null) { rb.velocity = Vector2.zero; rb.simulated = false; }
                    foreach (var r in b.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r != null && r.enabled) { r.enabled = false; hidden++; }
                    }
                }
                if (hidden > 0) ReplayLog.Info("replay: 已隐藏 " + hidden + " 个非目标身体渲染器（孤儿身体）");

                // 诊断：列出每具身体的身份与位置，确认哪个是"录像里的"
                try
                {
                    var sb = new System.Text.StringBuilder("replay: 身体清单");
                    foreach (var kv in ScavPlayer.BodyToPlayerDict)
                    {
                        var b = kv.Key;
                        if (b == null) { sb.Append(" [null]"); continue; }
                        var v = b.transform.position;
                        sb.Append(" [")
                          .Append(kv.Value != null ? kv.Value.playerName : "?")
                          .Append(" id=").Append(kv.Value != null ? kv.Value.playerId.ToString() : "-")
                          .Append(" body#").Append(b.GetInstanceID())
                          .Append(" pos=").Append(v.x.ToString("0")).Append(",").Append(v.y.ToString("0"))
                          .Append(ReferenceEquals(b, target.body) ? " TARGET" : "")
                          .Append("]");
                    }
                    if (PlayerCamera.main != null && PlayerCamera.main.body != null)
                        sb.Append(" | cam#").Append(PlayerCamera.main.body.GetInstanceID());
                    if (ScavPlayer.LocalPlayer != null && ScavPlayer.LocalPlayer.body != null)
                        sb.Append(" | local#").Append(ScavPlayer.LocalPlayer.body.GetInstanceID());
                    ReplayLog.Info(sb.ToString());
                }
                catch { }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 隐藏多余身体失败 " + e.Message); }
        }

        /// <summary>只打印身体清单，不做任何修改。</summary>
        static void LogBodyList(ScavPlayer target)
        {
            try
            {
                var sb = new System.Text.StringBuilder("replay: 身体清单");
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var b = kv.Key;
                    if (b == null) { sb.Append(" [null]"); continue; }
                    var v = b.transform.position;
                    sb.Append(" [").Append(kv.Value != null ? kv.Value.playerName : "?")
                      .Append(" id=").Append(kv.Value != null ? kv.Value.playerId.ToString() : "-")
                      .Append(" body#").Append(b.GetInstanceID())
                      .Append(" pos=").Append(v.x.ToString("0")).Append(",").Append(v.y.ToString("0"))
                      .Append(ReferenceEquals(kv.Value, target) ? " TARGET" : "")
                      .Append("]");
                }
                sb.Append(" | dict=").Append(ScavPlayer.BodyToPlayerDict.Count);
                if (PlayerCamera.main != null && PlayerCamera.main.body != null)
                    sb.Append(" cam#").Append(PlayerCamera.main.body.GetInstanceID());
                if (ScavPlayer.LocalPlayer != null && ScavPlayer.LocalPlayer.body != null)
                    sb.Append(" local#").Append(ScavPlayer.LocalPlayer.body.GetInstanceID());
                ReplayLog.Info(sb.ToString());
            }
            catch { }
        }

        /// <summary>把客户端自己造的那具身体设为"无碰撞 + 不可见"，避免它干扰画面和解算。</summary>
        static void HideFakeBody(ScavPlayer local)
        {
            try
            {
                if (local == null || local.body == null) return;
                var go = local.body.gameObject;
                int cnt = 0;

                foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null || !r.enabled) continue;
                    r.enabled = false;
                    _hiddenParts.Add(r);
                    cnt++;
                }
                foreach (var c in go.GetComponentsInChildren<Collider2D>(true))
                {
                    if (c == null || !c.enabled) continue;
                    c.enabled = false;
                    _hiddenParts.Add(c);
                    cnt++;
                }
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>(true))
                {
                    if (rb == null || rb.simulated == false) continue;
                    rb.simulated = false;
                    _hiddenParts.Add(rb);
                    cnt++;
                }
                ReplayLog.Info("replay: 已隐藏本地假身体（禁用 " + cnt + " 个组件）");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 隐藏假身体失败 " + e.Message); }
        }

        static void RestoreFakeBody()
        {
            foreach (var b in _hiddenParts)
            {
                try
                {
                    if (b == null) continue;
                    if (b is Renderer r) r.enabled = true;
                    else if (b is Collider2D c) c.enabled = true;
                    else if (b is Rigidbody2D rb) rb.simulated = true;
                }
                catch { }
            }
            _hiddenParts.Clear();
        }

        // 观战（F3 切目标）与自由相机（F4）统一在 ReplaySpectator；
        // 旧版 ReplayMode.ToggleSpectator / ToggleFreecam 是两套早期实现（其中观战那套用的是
        // mod 自带 UI，会被回放的输入屏蔽挡住），已删除，别再加回来。


        static double _nextNamelessClean;
        static readonly System.Collections.Generic.HashSet<int> _handledShells = new System.Collections.Generic.HashSet<int>();

        /// <summary>我们亲手绑定过的本地空壳（seek 时精确销毁，避免靠名字/组件猜）。</summary>
        public static ScavPlayer ShellPlayer;
        public static Body ShellBody;

        /// <summary>
        /// 贴在"我们自己造的本地假身"身上的标记组件。
        /// 有了它，清理就不必靠名字（`None_Name_Player` 会把录像玩家一起误杀）或组件
        /// （模组销毁实体时 ScavPlayer 可能已经被摘掉）去猜：**只有我们标记过的才删**。
        /// </summary>
        internal sealed class ReplayShellTag : MonoBehaviour { }

        /// <summary>这具身体是不是回放自建的"相机云台"假身（它可以被鼠标驱动，但不该能攻击/用物品）。</summary>
        public static bool IsShellBody(Body b)
        {
            if (b == null) return false;
            try
            {
                if (ReferenceEquals(b, ShellBody)) return true;
                return b.GetComponentInParent<ReplayShellTag>() != null;
            }
            catch { return false; }
        }

        /// <summary>诊断：把场上所有像"玩家"的东西列出来（名字/场景/组件），用于定位"清不掉的残留"。</summary>
        public static void DumpPlayerLikeObjects(string tag)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("dump[").Append(tag).Append("] ");
                int shown = 0;

                foreach (var p in UnityEngine.Object.FindObjectsOfType<ScavPlayer>(true))
                {
                    if (p == null || shown >= 12) continue;
                    shown++;
                    sb.Append("SP(").Append(p.gameObject.name).Append("@").Append(SceneOf(p.gameObject))
                      .Append(" body=").Append(p.body != null ? p.body.name : "-").Append(") ");
                }
                foreach (var b in UnityEngine.Object.FindObjectsOfType<Body>(true))
                {
                    if (b == null || shown >= 24) continue;
                    shown++;
                    bool hasNb = false;
                    try { hasNb = b.GetComponent<NetBody>() != null; } catch { }
                    bool inDict = false;
                    string dictName = "-";
                    try
                    {
                        ScavPlayer p2;
                        if (ScavPlayer.BodyToPlayerDict.TryGetValue(b, out p2) && p2 != null)
                        {
                            inDict = true;
                            dictName = p2.playerName;
                        }
                    }
                    catch { }
                    bool hasSp = false;
                    try { hasSp = b.GetComponentInParent<ScavPlayer>() != null; } catch { }
                    bool tagged = false;
                    try { tagged = b.GetComponentInParent<ReplayShellTag>() != null; } catch { }
                    sb.Append("BD(").Append(b.gameObject.name).Append("@").Append(SceneOf(b.gameObject))
                      .Append(" id=").Append(b.gameObject.GetInstanceID())
                      .Append(" pos=").Append(((Vector2)b.transform.position).ToString("0,0"))
                      .Append(" nb=").Append(hasNb ? "y" : "n")
                      .Append(" dict=").Append(inDict ? dictName : "-")
                      .Append(" sp=").Append(hasSp ? "y" : "n")
                      .Append(" tag=").Append(tagged ? "y" : "n")
                      .Append(" ct=").Append(b.charType).Append(") ");
                }
                ReplayLog.Info(sb.ToString());
            }
            catch (Exception e) { ReplayLog.Warn("dump 失败 " + e.Message); }
        }

        static string SceneOf(UnityEngine.GameObject go)
        {
            try { return go.scene.name; } catch { return "?"; }
        }

        /// <summary>
        /// 回放客户端会自建一个没有名字的空壳玩家（None_Name_Player），它会出现在观战列表里。
        /// 把它的身体隐藏并从列表字典中摘掉。
        /// </summary>
        static void CleanNamelessPlayers()
        {
            if (Time.unscaledTime < _nextNamelessClean) return;
            _nextNamelessClean = Time.unscaledTime + 3.0;   // 原来 1s：全场景 FindObjectsOfType 太贵，卡顿来源之一

            try
            {
                // ① 本地假身：**无条件**处理（不管 HideOtherBodies、不管这一局有几个人）。
                //    以前整段被 `HideOtherBodies` 和 `Count <= 1` 两道闸门挡着——单人录像时
                //    Count 就是 1，于是这具"发光、Experiment 的空壳"从来没被碰过。
                try
                {
                    var lp = ScavPlayer.LocalPlayer;
                    var lb = lp != null ? lp.body : null;
                    if (lb != null) ApplyShell(lb, lp, true);

                    // LocalPlayer 经常是 null：**相机跟的那具身体**才是真正的本地空壳，
                    // 而且它可能和我们之前认的那具不是同一个对象（实测两具都叫 spc）。
                    var cb2 = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                    if (cb2 != null && cb2 != lb && IsShellLikeBody(cb2)) ApplyShell(cb2, null, true);

                    if (lb == null && Time.unscaledTime >= _nextShellDiag)
                    {
                        _nextShellDiag = Time.unscaledTime + 5f;
                        int n = 0;
                        var sb = new System.Text.StringBuilder();
                        foreach (var kv in ScavPlayer.BodyToPlayerDict)
                        {
                            if (kv.Value == null) continue;
                            n++;
                            if (n <= 6) sb.Append(kv.Value.playerName).Append("/")
                                .Append(kv.Key != null ? kv.Key.name : "-").Append(" ");
                        }
                        ReplayLog.Info("replay: 假身诊断 LocalPlayer=" + (lp == null ? "null" : "有")
                            + " body=" + (lb == null ? "null" : lb.name)
                            + " camBody=" + (cb2 != null ? cb2.name + "#" + cb2.GetInstanceID() : "-")
                            + " ShellBody=" + (ShellBody != null ? ShellBody.name + "#" + ShellBody.GetInstanceID() : "-")
                            + " players=" + n + " [" + sb.ToString().Trim() + "]");
                    }
                }
                catch { }

                // ② 客户端自己建的那具壳：**没登记进 BodyToPlayerDict** 的身体。
                //    回放里 ScavPlayer.LocalPlayer 常常是 null，不能靠它定位；
                //    录像玩家一定会登记（模组收到玩家实体就登记），没登记的只能是客户端自己。
                //    给 2 秒宽限：真玩家注册可能晚一两帧，别把刚出生的录像玩家误伤。
                try
                {
                    foreach (var b in UnityEngine.Object.FindObjectsOfType<Body>(true))
                    {
                        if (b == null || b.gameObject == null) continue;
                        int id = b.gameObject.GetInstanceID();

                        bool inDict = false;
                        try { inDict = ScavPlayer.BodyToPlayerDict.ContainsKey(b); } catch { }
                        if (inDict)
                        {
                            _unregisteredAt.Remove(id);
                            // 之前误当空壳隐藏了、现在登记成玩家了 → 把渲染恢复回来；
                            // 但**我们自己那具本地假身**（相机 body / LocalPlayer body）是刻意隐藏的，不能恢复。
                            if (_shellBodies.Contains(id) && !IsOurLocalBody(b)) RestoreShellBody(b);
                            continue;
                        }

                        // 5.5.5 起玩家实体的注册会晚于人出生：先按 NetBody.IsPlayer 认人，别急着当空壳隐藏。
                        // （不认的话，录像玩家的模型会在出生 2 秒后被我们"隐藏渲染"——就是"模型不可见"。）
                        bool isPlayerBody = false;
                        try
                        {
                            var nb = b.GetComponent<NetBody>();
                            isPlayerBody = nb != null && nb.IsPlayer;
                        }
                        catch { }
                        if (isPlayerBody) { _unregisteredAt.Remove(id); continue; }

                        float since;
                        if (!_unregisteredAt.TryGetValue(id, out since)) { _unregisteredAt[id] = Time.unscaledTime; continue; }
                        if (Time.unscaledTime - since < 2f) continue;

                        ApplyShell(b, null, true);
                    }

                    // 清掉已经消失的条目，避免字典膨胀
                    if (_unregisteredAt.Count > 64)
                    {
                        var live = new System.Collections.Generic.HashSet<int>();
                        foreach (var b in UnityEngine.Object.FindObjectsOfType<Body>(true))
                            if (b != null && b.gameObject != null) live.Add(b.gameObject.GetInstanceID());
                        var drop = new System.Collections.Generic.List<int>();
                        foreach (var kv in _unregisteredAt) if (!live.Contains(kv.Key)) drop.Add(kv.Key);
                        foreach (var k in drop) _unregisteredAt.Remove(k);
                    }
                }
                catch { }

                // ③ 其它无名玩家：只在显式开启 HideOtherBodies 时处理
                if (!ReplayPlugin.HideOtherBodies) return;

                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var b = kv.Key;
                    var plr = kv.Value;
                    if (b == null) continue;
                    if (_handledShells.Contains(b.GetInstanceID())) continue;

                    var name = plr != null ? plr.playerName : null;
                    bool nameless = string.IsNullOrWhiteSpace(name) || name == "None_Name_Player" || name == "None";
                    if (!nameless) continue;

                    _handledShells.Add(b.GetInstanceID());
                    ApplyShell(b, plr, false);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 清理空壳失败 " + e.Message); }
        }

        static float _nextShellDiag;
        static readonly System.Collections.Generic.Dictionary<int, float> _unregisteredAt =
            new System.Collections.Generic.Dictionary<int, float>();

        /// <summary>判定为假身的 Body（渲染/灯光由补丁统一拦掉）。</summary>
        static readonly System.Collections.Generic.HashSet<int> _shellBodies =
            new System.Collections.Generic.HashSet<int>();

        internal static bool IsShell(Body b)
        {
            if (b == null || b.gameObject == null) return false;
            return _shellBodies.Contains(b.gameObject.GetInstanceID());
        }

        /// <summary>Begin 后 3 秒再 dump 一次（世界建好、壳也出来了，这才是真实现场）。</summary>
        static float _dumpAfter;
        static bool _dumpAfterDone;

        public static void ScheduleDump(float delay = 3f)
        {
            _dumpAfter = Time.unscaledTime + delay;
            _dumpAfterDone = false;
        }

        static void TickScheduledDump()
        {
            if (_dumpAfterDone || _dumpAfter <= 0f) return;
            if (Time.unscaledTime < _dumpAfter) return;
            _dumpAfterDone = true;
            DumpPlayerLikeObjects("live");
        }


        /// <summary>是不是我们自己的本地假身（相机跟的那具 / LocalPlayer 那具）。</summary>
        static bool IsOurLocalBody(Body b)
        {
            if (b == null) return false;
            try { if (ShellBody == b) return true; } catch { }
            try { if (PlayerCamera.main != null && PlayerCamera.main.body == b) return true; } catch { }
            try { if (ScavPlayer.LocalPlayer != null && ScavPlayer.LocalPlayer.body == b) return true; } catch { }
            return false;
        }

        /// <summary>撤销"被误当假身"的处理：把渲染重新打开（碰撞/发光不回滚，够看就行）。</summary>
        static void RestoreShellBody(Body b)
        {
            if (b == null) return;
            if (IsOurLocalBody(b)) return;   // 自己那具是故意隐藏的，恢复它就等于让"幽灵"现形
            try
            {
                foreach (var r in b.GetComponentsInChildren<Renderer>(true))
                    if (r != null) r.enabled = true;
                int id = b.gameObject.GetInstanceID();
                _shellBodies.Remove(id);
                if (ShellBody == b) ShellBody = null;
                var tag = b.gameObject.GetComponent<ReplayShellTag>();
                if (tag != null) UnityEngine.Object.Destroy(tag);
                ReplayLog.Info("replay: 空壳误判已撤销，恢复渲染 " + b.name + "#" + id);
            }
            catch { }
        }

        /// <summary>把一具玩家身体变成"看不见、不发光、不参与物理"的假身。</summary>
        static void ApplyShell(Body b, ScavPlayer plr, bool isLocalShell)
        {
            if (b == null) return;
            try
            {
                // 只关渲染、保持存活：杀掉本地玩家会让游戏重新认领录像玩家当"自己"
                foreach (var r in b.GetComponentsInChildren<Renderer>(true))
                    if (r != null) r.enabled = false;

                // 物种不在这里定：生理量每帧从被观战目标复制（含 charType），
                // 这样视野/物种特效与被跟随玩家一致；只清发光/粒子残留。
                SilenceShell(b);

                try { b.name = "spc"; b.gameObject.name = "spc"; } catch { }
                var rb = b.GetComponent<Rigidbody2D>();
                if (rb != null) { rb.velocity = Vector2.zero; rb.simulated = false; }

                // noclip：连碰撞体一起关掉，避免它挡住别人或被地形推着走
                try
                {
                    foreach (var c in b.GetComponentsInChildren<Collider2D>(true))
                        if (c != null) c.enabled = false;
                }
                catch { }

                ShellBody = b;
                try { _shellBodies.Add(b.gameObject.GetInstanceID()); } catch { }
                if (isLocalShell && plr != null)
                {
                    try
                    {
                        ScavPlayer.LocalPlayer = plr;
                        ShellPlayer = plr;
                    }
                    catch { }
                }
                if (b.gameObject.GetComponent<ReplayShellTag>() == null)
                {
                    b.gameObject.AddComponent<ReplayShellTag>();
                    ReplayLog.Info("replay: 假身已处理（原名 " + (plr != null ? plr.playerName : "-")
                        + (isLocalShell ? "，本地假身" : "，无名玩家") + "）#" + b.gameObject.GetInstanceID()
                        + "）：隐藏渲染 / Dune / 关发光");
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 处理假身失败 " + e.Message); }
        }

        /// <summary>掐掉假身的所有发光/粒子（Dune 本来就不发光，这里连残留的组件一起关）。</summary>
        internal static void SilenceShell(Body b)
        {
            if (b == null) return;
            try
            {
                if (b.radGlow != null)
                {
                    b.radGlow.enabled = false;
                    b.radGlow.intensity = 0f;
                    b.radGlow.gameObject.SetActive(false);   // 关对象，HandleVisuals 写 intensity 也不会亮回来
                }
            }
            catch { }
            try
            {
                foreach (var l in b.GetComponentsInChildren<UnityEngine.Rendering.Universal.Light2D>(true))
                    if (l != null) { l.intensity = 0f; l.enabled = false; l.gameObject.SetActive(false); }
            }
            catch { }
            // 有些光效挂在玩家根节点上（不是身体子物体），父级链也要扫一遍
            try
            {
                foreach (var l in b.GetComponentsInParent<UnityEngine.Rendering.Universal.Light2D>(true))
                    if (l != null) { l.intensity = 0f; l.enabled = false; l.gameObject.SetActive(false); }

                var root = b.transform;
                for (int i = 0; i < 4 && root.parent != null; i++) root = root.parent;
                foreach (var l in root.GetComponentsInChildren<UnityEngine.Rendering.Universal.Light2D>(true))
                    if (l != null) { l.intensity = 0f; l.enabled = false; l.gameObject.SetActive(false); }
            }
            catch { }
            try
            {
                foreach (var ps in b.GetComponentsInChildren<UnityEngine.ParticleSystem>(true))
                {
                    if (ps == null) continue;
                    try { ps.Stop(true, UnityEngine.ParticleSystemStopBehavior.StopEmittingAndClear); } catch { }
                    try { ps.gameObject.SetActive(false); } catch { }
                }
            }
            catch { }
        }

        static Body LocalShellBody()
        {
            try
            {
                var lp = ScavPlayer.LocalPlayer;
                return lp != null ? lp.body : null;
            }
            catch { return null; }
        }

        static float _nextShellCare;

        /// <summary>
        /// 空壳玩家在世界里也会消耗饥饿/口渴，长时间回放会饿死（然后被游戏当成尸体处理）。
        /// 周期把它喂饱、治疗，保持"活着但不参与任何逻辑"的状态。
        /// </summary>
        static void KeepShellAlive()
        {
            if (ReplayPlugin.SkipPeriodicTicks || Time.unscaledTime < _nextShellCare) return;
            _nextShellCare = Time.unscaledTime + 2f;

            try
            {
                var local = ScavPlayer.LocalPlayer;
                var body = local != null ? local.body : null;
                if (body == null) body = ShellBody;   // 回放里 LocalPlayer 经常是 null，空壳得靠这个
                if (body == null) return;

                // Body 组件保持启用：相机/UI/屏幕特效都读它的状态。
                // 以前这里是 body.enabled = false（"无 godmode 版"改掉了），状态改由
                // TickShellAnchor → CopyShellState 每帧从被观战目标复制过来。
                if (!body.enabled)
                {
                    body.enabled = true;
                    ReplayLog.Info("replay: 空壳 Body 重新启用（状态跟随观战目标）");
                }

                // 肢体刚体也停掉（noclip）：假身被每帧整体平移，肢体要是还在模拟
                // 会跟关节/重力较劲，相机（取四肢平均）就是抖的。
                try
                {
                    if (body.limbs != null)
                    {
                        foreach (var limb in body.limbs)
                        {
                            if (limb == null || limb.rb == null || !limb.rb.simulated) continue;
                            limb.rb.velocity = Vector2.zero;
                            limb.rb.angularVelocity = 0f;
                            limb.rb.simulated = false;
                        }
                    }
                }
                catch { }

                // 空壳不再参与物理：否则从高处落下会摔伤/摔死（日志里"幽灵玩家偶尔死亡"就是这个）。
                // 回放里它的位置由网络包驱动，不需要刚体模拟。
                try
                {
                    var rb = body.rb;
                    if (rb != null && rb.simulated)
                    {
                        rb.velocity = Vector2.zero;
                        rb.simulated = false;
                        ReplayLog.Info("replay: 空壳刚体已停用（不再摔伤）");
                    }
                }
                catch { }

                // 假身保持"不发光"（游戏/同步包可能把 radGlow / 粒子写回来）。
                // charType 不在这里写：它跟着 CopyShellState 走，和观战目标保持同一物种。
                try { SilenceShell(body); } catch { }

                // 状态量不再在这里"拉回正常"：现在每帧从被观战目标复制（见 CopyShellState），
                // 这样观战时屏幕上的暗角/疼痛模糊/失明、以及 buff 栏，都跟目标一致。
            }
            catch { }
        }

        static float _nextCheatCheck;

        /// <summary>世界状态会带回录制时的规则，作弊会被关掉，这里周期性强制打开。</summary>
        static void KeepCheatsOn()
        {
            // 临时实验：回放期间不再每 2 秒写 rules + ApplyGameRules（怀疑它触发模组全量重扫）。
            if (!ReplayPlugin.AutoCheats) return;
            return;
            if (Time.unscaledTime < _nextCheatCheck) return;
            _nextCheatCheck = Time.unscaledTime + 2f;
            try
            {
                if (Multiplayer.rules.Equals(null)) return;
                if (Multiplayer.rules.sv_cheats && Multiplayer.rules.AllowClientCheatCommands) return;
                Multiplayer.rules.sv_cheats = true;
                Multiplayer.rules.AllowClientCheatCommands = true;
                Multiplayer.ApplyGameRules();
                ReplayLog.Info("replay: 作弊被覆盖，已重新开启");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 强制作弊失败 " + e.Message); }
        }

        /// <summary>F11：打印目标身体的动画输入（moveDir / 速度 / 激活状态 / 动画状态名）。</summary>
        public static void DumpAnimState()
        {
            try
            {
                Body b = ReplaySpectator.Current != null ? ReplaySpectator.Current : FirstLivingBody();
                if (b == null) { ReplayLog.Warn("replay: F11 没有目标身体"); return; }

                var sb = new System.Text.StringBuilder("replay: 动画输入");
                sb.Append(" go=").Append(b.gameObject.name)
                  .Append(" active=").Append(b.gameObject.activeInHierarchy ? 1 : 0)
                  .Append(" enabled=").Append(b.enabled ? 1 : 0)
                  .Append(" moveDir=").Append(b.moveDir.x.ToString("0.0")).Append(",").Append(b.moveDir.y.ToString("0.0"))
                  .Append(" alive=").Append(b.alive ? 1 : 0);

                var rb = b.GetComponent<Rigidbody2D>();
                if (rb != null) sb.Append(" vel=").Append(rb.velocity.x.ToString("0.0")).Append(",").Append(rb.velocity.y.ToString("0.0"))
                                   .Append(" sim=").Append(rb.simulated ? 1 : 0);

                var bt = b.GetType();
                var fA = bt.GetField("bodyAnimator", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var anim = fA?.GetValue(b) as Animator;
                if (anim != null)
                {
                    var st = anim.GetCurrentAnimatorStateInfo(0);
                    sb.Append(" state=").Append(st.shortNameHash)
                      .Append(" speed=").Append(anim.speed.ToString("0.00"))
                      .Append(" running=").Append(anim.isActiveAndEnabled ? 1 : 0);

                    sb.Append(" params{");
                    int pc = 0;
                    foreach (var prm in anim.parameters)
                    {
                        if (pc++ >= 16) break;
                        sb.Append(prm.name).Append("=");
                        switch (prm.type)
                        {
                            case AnimatorControllerParameterType.Float: sb.Append(anim.GetFloat(prm.name).ToString("0.0")); break;
                            case AnimatorControllerParameterType.Bool: sb.Append(anim.GetBool(prm.name) ? "1" : "0"); break;
                            case AnimatorControllerParameterType.Int: sb.Append(anim.GetInteger(prm.name)); break;
                            default: sb.Append("trig"); break;
                        }
                        sb.Append(" ");
                    }
                    sb.Append("}");

                    try
                    {
                        var clips = anim.GetCurrentAnimatorClipInfo(0);
                        sb.Append(" clip=").Append(clips.Length > 0 && clips[0].clip != null ? clips[0].clip.name : "none");
                        sb.Append(" w=").Append(clips.Length > 0 ? clips[0].weight.ToString("0.00") : "-");
                    }
                    catch { }

                    int spr = 0;
                    foreach (var sr in b.GetComponentsInChildren<SpriteRenderer>(true)) if (sr != null && sr.enabled) spr++;
                    sb.Append(" sprites=").Append(spr);
                }
                else sb.Append(" animator=null");

                // 受伤/流血相关字段
                try
                {
                    var bt2 = b.GetType();
                    foreach (var fn in new[] { "brainHealth", "bloodVolume", "totalBleedSpeed", "pain", "isDying", "bloodOxygen", "breathing" })
                    {
                        var f = bt2.GetField(fn, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        if (f == null) continue;
                        var v = f.GetValue(b);
                        sb.Append(" ").Append(fn).Append("=").Append(v is bool bb2 ? (bb2 ? "1" : "0") : v != null ? Convert.ToSingle(v).ToString("0.0") : "null");
                    }
                    var inj = bt2.GetField("injuries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (inj != null)
                    {
                        var list = inj.GetValue(b) as System.Collections.IList;
                        sb.Append(" injuries=").Append(list != null ? list.Count : -1);
                    }
                }
                catch (Exception ex2) { sb.Append(" hurtFieldsErr=").Append(ex2.GetType().Name); }

                // 肢体伤害：muscleHealth / bleedAmount
                try
                {
                    var lf = b.GetType().GetField("limbs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    var limbs = lf?.GetValue(b) as Array;
                    if (limbs != null)
                    {
                        sb.Append(" limbs[");
                        for (int i = 0; i < limbs.Length && i < 6; i++)
                        {
                            var lb = limbs.GetValue(i);
                            if (lb == null) { sb.Append("- "); continue; }
                            var lt = lb.GetType();
                            var mh = lt.GetField("muscleHealth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(lb);
                            var ba = lt.GetField("bleedAmount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(lb);
                            sb.Append(mh != null ? Convert.ToSingle(mh).ToString("0") : "?").Append("/")
                              .Append(ba != null ? Convert.ToSingle(ba).ToString("0.0") : "?").Append(" ");
                        }
                        sb.Append("]");
                    }
                }
                catch { }

                ReplayLog.Info(sb.ToString());
            }
            catch (Exception e) { ReplayLog.Warn("replay: F11 失败 " + e.Message); }
        }

        /// <summary>
        /// 相机跟随点：站着时用身体根节点；**布娃娃时用上躯干**。
        /// 倒地后身体根节点的 transform 基本不动（动的是 15 根肢体），
        /// 相机如果还跟根节点就会"人在地上滑、镜头钉在原地"。
        /// </summary>
        /// <summary>身体所有（未肢解）肢体的世界坐标平均 —— 就是原版 `HandleCameraPosition` 用的那个点。</summary>
        public static Vector2? LimbsAverage(Body b)
        {
            if (b == null || b.limbs == null || b.limbs.Length == 0) return null;
            try
            {
                Vector2 sum = Vector2.zero;
                int n = 0;
                foreach (var limb in b.limbs)
                {
                    if (limb == null || limb.transform == null || limb.dismembered) continue;
                    sum += (Vector2)limb.transform.position;
                    n++;
                }
                return n > 0 ? sum / n : (Vector2?)null;
            }
            catch { return null; }
        }

        public static Transform CameraAnchor(Body b)
        {
            if (b == null) return null;
            try
            {
                // **一直**取上躯干：站着和倒地的锚点就统一了，不会在"站→倒"瞬间切锚点（那正是以前瞬移的来源）。
                // 站着时躯干本来就在根节点上方约 1m，镜头高度略高但稳定；倒地时躯干跟着布娃娃走。
                if (b.limbs != null && b.limbs.Length > (int)Body.LimbNum.UpTorso)
                {
                    var torso = b.limbs[(int)Body.LimbNum.UpTorso];
                    if (torso != null && torso.transform != null)
                    {
                        // 布娃娃时**不能**用"躯干离根节点多远"做判据：根节点是站着的那个点，
                        // 服务器不会跟着布娃娃挪（我们录到的 root 也一直在原地），躯干跑远是正常现象。
                        bool ragdoll = ReplayRagdollApply.HasFreshPose(b) || !b.standing;
                        if (!ragdoll && Vector2.Distance(torso.transform.position, b.transform.position) > 4f)
                            return b.transform;   // 站着却离根很远 = 数据坏了，退回根
                        return torso.transform;
                    }
                }
            }
            catch { }
            return b.transform;
        }

        /// <summary>
        /// 把假身搬到锁定的观战目标身上，并把目标的身体状态抄过来。
        /// 相机不再手动跟（不写 `customLookPos`）：`PlayerCamera.body` 就是这个假身，
        /// 原版 `HandleCameraPosition` 会取它的四肢平均 + Lerp —— 布娃娃怎么翻、镜头怎么跟，
        /// 全交给原版自己算，比我们手动换锚点稳。
        /// </summary>
        /// <summary>
        /// 回放里的"本地玩家身体"：优先取 `PlayerCamera.body` —— 相机真正跟随的是它。
        /// 只有它**没登记进 BodyToPlayerDict**（不是录像玩家）时才认；否则退回 ShellBody。
        /// 实测：客户端会同时存在多具都叫 spc 的身体，我们搬的那具不一定是相机跟的那具。
        /// </summary>
        static Body CameraShellBody()
        {
            try
            {
                var cam = PlayerCamera.main;
                if (cam != null && cam.body != null && IsShellLikeBody(cam.body)) return cam.body;
            }
            catch { }
            return ShellBody;
        }

        /// <summary>
        /// 这具身体是不是"本地空壳"：没登记 / 登记了但玩家对象已空 / 名字为空或 None_Name_Player。
        /// 之前只判 `ContainsKey`，结果字典里留着一个"Body → 已销毁的 ScavPlayer"条目时，
        /// 相机那具会被误判成录像玩家 → 退回 ShellBody，于是又搬错了身体（实测 camBody是假身=False 还在）。
        /// </summary>
        public static bool IsShellLikeBody(Body b)
        {
            if (b == null) return false;
            try
            {
                ScavPlayer plr;
                if (!ScavPlayer.BodyToPlayerDict.TryGetValue(b, out plr)) return true;
                if (plr == null) return true;
                var nm = plr.playerName;
                return string.IsNullOrWhiteSpace(nm) || nm == "None_Name_Player" || nm == "None";
            }
            catch { return false; }
        }

        static float _nextDupClean;

        /// <summary>
        /// 实验性（配置 `Replay/KillDuplicateShells`，默认关）：把多余的本地空壳彻底拆掉，只保留相机跟随的那具。
        /// 不能直接 Destroy：模组在客户端销毁玩家时**不清** `BodyToPlayerDict`（那条 Remove 在服务器分支里），
        /// 也不清 `AllLivingPlayers`（Net.cs 每帧用它算 avg_happiness，留着已销毁对象会 NRE）。
        /// 这里按"完整拆除"来做：清字典/列表 → 销毁玩家根节点（触发 ScavPlayer.OnDestroy 清 ClientIdToPlayerDict）→ 清我们自己的引用。
        /// </summary>
        static void KillDuplicateShellsTick()
        {
            if (!ReplayPlugin.KillDuplicateShells) return;
            if (ReplayPlugin.SkipPeriodicTicks || Time.unscaledTime < _nextDupClean) return;
            _nextDupClean = Time.unscaledTime + 2f;

            try
            {
                var keep = CameraShellBody();
                if (keep == null) return;

                foreach (var b in UnityEngine.Object.FindObjectsOfType<Body>(true))
                {
                    if (b == null || b.gameObject == null) continue;
                    if (b == keep) continue;

                    int id = b.gameObject.GetInstanceID();
                    if (!_shellBodies.Contains(id)) continue;   // 只拆我们标过的空壳

                    bool registered = false;
                    ScavPlayer plr = null;
                    try
                    {
                        if (ScavPlayer.BodyToPlayerDict.TryGetValue(b, out plr)) registered = true;
                    }
                    catch { }

                    // 有名字的真玩家（录像里的）绝对不拆
                    string nm = plr != null ? plr.playerName : null;
                    bool nameless = string.IsNullOrWhiteSpace(nm) || nm == "None_Name_Player" || nm == "None";
                    if (registered && !nameless) continue;

                    TeardownShell(b, plr, registered);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 清理多余空壳失败 " + e.Message); }
        }

        static void TeardownShell(Body b, ScavPlayer plr, bool registered)
        {
            try
            {
                var go = b.gameObject;
                int id = go.GetInstanceID();
                var root = plr != null ? plr.gameObject : (b.transform.parent != null ? b.transform.parent.gameObject : go);

                ReplayLog.Info("replay: 拆除多余空壳 " + (plr != null ? plr.playerName : "-") + "#" + id
                    + "（registered=" + registered + "，root=" + root.name + "#" + root.GetInstanceID() + "）");

                // ① 相机 / 伤口面板别指着它
                try { if (PlayerCamera.main != null && PlayerCamera.main.body == b) PlayerCamera.main.body = ShellBody; } catch { }
                try { if (WoundView.view != null && WoundView.view.body == b) WoundView.view.body = null; } catch { }

                // ② 模组自己的表（客户端销毁路径不会清）
                try { ScavPlayer.BodyToPlayerDict.Remove(b); } catch { }
                if (plr != null)
                {
                    try { ScavPlayer.AllLivingPlayers.Remove(plr); } catch { }
                    try { ScavPlayer.AllDeadPlayers.Remove(plr); } catch { }
                }

                // ③ 我们自己的引用
                _shellBodies.Remove(id);
                _handledShells.Remove(id);
                _unregisteredAt.Remove(id);
                try { if (ShellBody == b) ShellBody = null; } catch { }
                try { if (ReplaySpectator.Current == b) ReplaySpectator.Disable(); } catch { }
                try { if (ReplayTalker.LastTalker != null && ReplayTalker.LastTalker.body == b) { } } catch { }

                // ④ 销毁（优先销毁玩家根节点，ScavPlayer.OnDestroy 会清 ClientIdToPlayerDict）
                UnityEngine.Object.Destroy(root);
                if (root != go) UnityEngine.Object.Destroy(go);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 拆除空壳失败 " + e.Message); }
        }

        static bool _entitiesPlaced;
        static float _nextPlaceEntities;

        // ---- 背景墙（ChunkBack）：回放里一个都没有，黑区就是它 ----
        static bool _bgWallsDone;
        static float _nextBgWallCheck;
        static int _bgWallLogs;

        /// <summary>世界就绪后跑一次游戏自己的 WorldCreateBackground，把每块背景墙建出来。</summary>
        static void EnsureBackgroundWalls()
        {
            if (_bgWallsDone || !ReplayPump.IsActive) return;
            if (Time.unscaledTime < _nextBgWallCheck) return;
            _nextBgWallCheck = Time.unscaledTime + 1f;

            try
            {
                var wg = WorldGeneration.world;
                if (wg == null || !wg.worldExists) return;
                if (wg.generatingWorld)
                {
                    if (_bgWallLogs++ < 5) ReplayLog.Info("replay: 背景墙等待世界生成结束（generating=true）");
                    return;
                }
                int have = 0;
                foreach (var sr in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
                {
                    if (sr == null || sr.gameObject == null) continue;
                    if (sr.gameObject.name.IndexOf("ChunkBack", StringComparison.OrdinalIgnoreCase) >= 0) { have++; if (have > 8) break; }
                }
                if (have > 8) { _bgWallsDone = true; return; }   // 已经有了，别重复建

                var mi = typeof(WorldGeneration).GetMethod("WorldCreateBackground",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (mi == null) { ReplayLog.Warn("replay: 找不到 WorldCreateBackground"); _bgWallsDone = true; return; }

                var it = mi.Invoke(wg, null) as System.Collections.IEnumerator;
                if (it == null) { _bgWallsDone = true; return; }
                wg.StartCoroutine(it);
                _bgWallsDone = true;
                ReplayLog.Info("replay: 补建背景墙 WorldCreateBackground（当前已有 " + have + " 个）");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 补建背景墙失败 " + e.Message); _bgWallsDone = true; }
        }
        static float _placeDiagAt;
        static float _climbReapplyAt;

        /// <summary>补跑之后数一下攀爬类实体到底有没有生成（诊断绳子缺失）。</summary>
        static void DiagClimbables()
        {
            if (_placeDiagAt <= 0f || Time.unscaledTime < _placeDiagAt) return;
            _placeDiagAt = 0f;
            try
            {
                int climb = 0, track = 0;
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Climbable>()) if (c != null && c.gameObject.scene.IsValid()) climb++;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<TrackerClimbableEntity>()) if (t != null && t.gameObject.scene.IsValid()) track++;
                string res = "";
                try { res = "sandvinerope=" + (Resources.Load("Special/sandvinerope") != null) + " mushroomrope=" + (Resources.Load("Special/mushroomrope") != null); } catch { }
                ReplayLog.Info("replay: 攀爬实体诊断 Climbable=" + climb + " Tracker=" + track
                    + " depth=" + (WorldGeneration.world != null ? WorldGeneration.world.biomeDepth : -1) + " " + res);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 攀爬诊断失败 " + e.Message); }
        }
        static int _placeStage;
        static int _lastChunkCount;
        static float _chunkStableSince;
        static int _camClampLogs;
        static float _nextShellCheck;
        static Body _shellRbFor;
        static Rigidbody2D _shellRb;

        // 只补 **WorldPlaceEntities**：它是摆世界实体（沙子藤/蘑菇绳/藤蔓/灯/建筑）的那一步。
        // 2026-12-01 复盘：
        //   · GenerateLifePods / GenerateCollapsedPods 会**直接写世界方块**且位置来自 Random，
        //     回放里会刻出“只有瓦片的维生舱/储藏室” → 永久移除；
        //   · 其余几个阶段（空投舱/迷你桶/结构）在多人录像里本来就有同步数据，补跑只会重复。
        //   · 攀爬绳/藤蔓 **不在** 录像里（模组只发给真正的 ScavPlayer，我们的假客户端收不到），
        //     所以这一步必须补，否则回放里一根绳子都没有。
        static readonly (string name, object arg)[] PlaceStages =
        {
            ("WorldPlaceEntities", null),
        };

        /// <summary>
        /// 回放世界生成只跑了 `GenerateWorld` + `WorldCreateBackground`，**没有** `WorldPlaceEntities` ——
        /// 训练场那些房子/灯/集装箱就是那一步摆的（live 日志里它明明有）。
        /// 世界就绪后手动补跑一次这个协程（用录像种子；地形已经是回放的地形）。
        /// </summary>
        /// <summary>生成批次应用后：强制重建视差背景（`biomeDepth` 已设为该批次层号）。</summary>
        public static void RequestBackgroundRebuild()
        {
            _bgDone = false;
            _skyDone = false;
            _skyAttempts = 0;
            _lastWorld = null;
            _nextBgTry = 0f;
        }

        /// <summary>生成批次应用后：重新补跑世界物件（新层需要重新摆房子/灯/舱）。</summary>
        public static void RequestEntitiesReplace()
        {
            _entitiesPlaced = false;
            _placeStage = 0;
            _nextPlaceEntities = 0f;
            _lastChunkCount = -1;
            _chunkStableSince = 0f;
        }

        static void TryPlaceWorldEntities()
        {
            if (!ReplayPlugin.PlaceWorldEntities) return;
            if (_entitiesPlaced) return;
            if (Time.unscaledTime < _nextPlaceEntities) return;
            _nextPlaceEntities = Time.unscaledTime + 2f;

            var wg = WorldGeneration.world;
            if (wg == null || !ReplayPump.BootstrapDone) return;

            // 必须在**世界生成真正结束之后**再摆：上一次实测在 GenerateWorld 之前就跑了，
            // 结果什么都没摆出来（日志顺序：补跑 -> 然后才 gen: GenerateWorld）。
            if (!wg.worldExists || wg.generatingWorld) return;

            // 必须等**整套地形**都铺完再摆：实测在 chunks=606 时摆，只摆到一小片，
            // 灯数 1433；等铺到 1500+ 再摆是 1700+。所以用"区块数 3 秒没增长"作为稳定判据。
            int ch = ReplayPump.DispatchedChunks;
            if (ch < 500) return;
            if (ch != _lastChunkCount)
            {
                _lastChunkCount = ch;
                _chunkStableSince = Time.unscaledTime;
                return;
            }
            if (Time.unscaledTime - _chunkStableSince < 3f) return;

            try
            {
                string name = PlaceStages[_placeStage].name;
                var mi = typeof(WorldGeneration).GetMethod(name,
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (mi == null)
                {
                    ReplayLog.Warn("replay: 找不到生成阶段 " + name + "，跳过");
                    _placeStage++;
                    _nextPlaceEntities = Time.unscaledTime + 0.3f;
                    if (_placeStage >= PlaceStages.Length) _entitiesPlaced = true;
                    return;
                }
                var stageArg = PlaceStages[_placeStage].arg;
                var ret = stageArg != null ? mi.Invoke(wg, new object[] { stageArg }) : mi.Invoke(wg, null);

                // 有的是协程（返回 IEnumerator），有的是同步 void（比如三个"舱"和迷你桶）
                var it = ret as System.Collections.IEnumerator;
                if (it != null) wg.StartCoroutine(it);

                ReplayLog.Info("replay: 补跑生成阶段 " + name + "（" + (_placeStage + 1) + "/" + PlaceStages.Length + "）"
                    + (it != null ? " [协程]" : " [同步]") + " chunks=" + ReplayPump.DispatchedChunks);
                DumpGenState(wg);

                _placeStage++;
                _nextPlaceEntities = Time.unscaledTime + 0.6f;
                if (_placeStage >= PlaceStages.Length)
                {
                    _entitiesPlaced = true;
                    _placeDiagAt = Time.unscaledTime + 2f;
                    // WorldPlaceEntities 会按当前 Random 摆一批绳子（位置和录像对不上）；
                    // 等它摆完再按录像重放一遍，并把这批错位的删掉。
                    _climbReapplyAt = Time.unscaledTime + 3f;
                }
            }
            catch (Exception e)
            {
                ReplayLog.Warn("replay: 补跑生成阶段失败 " + e.Message);
                _placeStage++;
                _nextPlaceEntities = Time.unscaledTime + 0.6f;
                if (_placeStage >= PlaceStages.Length) _entitiesPlaced = true;
            }
        }

        /// <summary>补跑生成前的关键状态：它到底缺哪一项（worldgenParams / genMode / biome…）。</summary>
        public static void DumpGenState(WorldGeneration wg, string tag = "replay: 生成状态")
        {
            try
            {
                var sb = new System.Text.StringBuilder(tag);
                var t = typeof(WorldGeneration);
                string[] names = { "worldgenParams", "genMode", "biomeDepth", "worldExists", "generatingWorld", "worldBlocks", "firstworldgenparams" };
                foreach (var n in names)
                {
                    object v = null;
                    try
                    {
                        var f = t.GetField(n, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        if (f != null) v = f.GetValue(wg);
                        else
                        {
                            var pr = t.GetProperty(n, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                            if (pr != null) v = pr.GetValue(wg);
                        }
                    }
                    catch { }
                    sb.Append(" ").Append(n).Append("=").Append(v == null ? "null" : (v is bool b ? (b ? "1" : "0") : v.ToString()));
                }
                try { sb.Append(" runSettings=").Append(WorldGeneration.runSettings != null ? WorldGeneration.runSettings.Count.ToString() : "null"); } catch { }
                ReplayLog.Info(sb.ToString());
            }
            catch { }
        }

        static float _nextObjReg;
        static System.Reflection.MethodInfo _regMethod;
        static bool _regLogged;

        /// <summary>
        /// 回放里"对象同步注册"是停的：模组客户端那条路要求 `ScavPlayer.LocalPlayer.body != null`，
        /// 而回放里 LocalPlayer 是 null → 附近的建筑/物品永远不会被注册 → 建筑不生成、灯不亮。
        /// 这里按客户端同样的方式（相机位置 + 下方 60m）手动调一次注册。
        /// </summary>
        static void TickObjectRegistration()
        {
            if (Time.unscaledTime < _nextObjReg) return;
            _nextObjReg = Time.unscaledTime + 0.2f;
            try
            {
                if (_regMethod == null)
                {
                    _regMethod = typeof(Together.NetObjectRegistry).GetMethod(
                        "_ImmidiatelyRegisterCloseObjects",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (_regMethod == null)
                    {
                        ReplayLog.Warn("replay: 找不到对象注册函数，建筑同步可能保持缺失");
                        _nextObjReg = Time.unscaledTime + 30f;
                        return;
                    }
                    ReplayLog.Info("replay: 已接管对象同步注册（每 0.2s 一次）");
                }

                var cam = PlayerCamera.main;
                if (cam == null) return;
                var pos = (Vector2)cam.transform.position;
                var body = CameraShellBody();

                _regMethod.Invoke(null, new object[] { pos, body });
                _regMethod.Invoke(null, new object[] { pos - new Vector2(0f, 60f), null });

                if (!_regLogged)
                {
                    _regLogged = true;
                    ReplayLog.Info("replay: 对象注册已开始调用 pos=" + pos.ToString("0.0"));
                }
            }
            catch (Exception e)
            {
                if (!_regLogged) { _regLogged = true; ReplayLog.Warn("replay: 对象注册调用失败 " + e.Message); }
            }
        }

        static float _nextAmbient;
        static int _ambientLogged = -99;
        static int _ambientResetCount;
        static int _ambientDiagCount;
        static float _nextAmbientDiag;

        /// <summary>环境光强度和期望值对不上（被 StartRun 冲掉过）就记一次，供日志用。</summary>
        static bool MarkAmbientApplied(float actual, float want)
        {
            if (Mathf.Abs(actual - want) < 0.05f) return false;
            _ambientResetCount++;
            return _ambientResetCount <= 5;
        }

        /// <summary>
        /// 还原环境光档位。`WorldGeneration.UpdateAmbientLight` 每帧从 `runSettings["ambientlight"]`
        /// 算 0 / 0.12 / 0.4 写进全局光；回放进程里这个运行设置默认是 **0**，所以整层是黑的。
        ///
        /// 必须**持续**写：实测世界生成推进时 `runSettings` 会被重新初始化，
        /// 一次性写完 20 秒后 `AmbientLight` 又回到 0（日志里盘点 #1 是 0.40、#2 变 0.00）。
        /// </summary>
        static float _nextQuakeGuard;

        /// <summary>
        /// 回放里禁止本地地震：`WorldGeneration.Update` 会按本地 `earthquakeDelay` 自己触发地震，
        /// 开局延迟是 0 时会立刻震一次、把方块震掉（录像里并没有这次地震）。
        /// 录像里真实发生的地震伤害已经以方块改动（SetBlock）的形式录下来了，照常重放。
        /// </summary>
        public static void SuppressLocalEarthquakes()
        {
            if (Time.unscaledTime < _nextQuakeGuard) return;
            _nextQuakeGuard = Time.unscaledTime + 0.5f;
            try
            {
                var w = WorldGeneration.world;
                if (w != null && w.allowEarthquakes)
                {
                    w.allowEarthquakes = false;
                    w.earthquakeTime = 0f;
                    w.earthquakeIntensity = 0f;
                }
            }
            catch { }
        }

        static void TickAmbient()
        {
            if (Time.unscaledTime < _nextAmbient) return;
            _nextAmbient = Time.unscaledTime + 1f;

            var wg = WorldGeneration.world;
            if (wg == null) return;

            // 只有录像里真的带了 ambient 才动它。旧录像没记录时**什么都不做** ——
            // 实测 live 训练场本来就是 0（有灯照着），硬写 0.4 反而每秒闪一下。
            // 强制全局光（可超过游戏上限）：排查"地图太黑"、以及拉远看全局时用
            if (ReplayPlugin.AmbientIntensity >= 0f)
            {
                try
                {
                    var al2 = wg.ambientLight;
                    if (al2 != null) al2.intensity = ReplayPlugin.AmbientIntensity;
                }
                catch { }
            }

            int v = ReplayPlugin.ForceAmbient >= 0 ? ReplayPlugin.ForceAmbient : ReplayPump.AmbientSetting;
            if (v < 0) return;
            bool fromMeta = true;
            float want = v >= 2 ? 0.4f : (v == 1 ? 0.12f : 0f);

            try
            {
                if (WorldGeneration.runSettings != null) WorldGeneration.runSettings["ambientlight"] = v;
            }
            catch { }

            // 原版 `UpdateAmbientLight` 会按 runSettings 算强度，但**不是所有场景都会跑**（训练场就是），
            // 所以这里还要自己兜底写 intensity；玩家的 fullbright（0.7）优先，不跟它抢。
            bool fullBright = false;
            try { fullBright = ConsoleScript.instance != null && ConsoleScript.instance.fullBright; } catch { }

            try
            {
                var al = wg.ambientLight;
                if (al != null && !fullBright)
                {
                    if (Mathf.Abs(al.intensity - want) > 0.02f)
                    {
                        al.intensity = want;
                        if (_ambientLogged >= 0 && _ambientResetCount < 5)
                        {
                            _ambientResetCount++;
                            ReplayLog.Info("replay: 环境光被重置，重新应用 = " + v + "（" + want.ToString("0.00") + "）"
                                + (fromMeta ? "" : "，旧录像兜底"));
                        }
                    }
                }
            }
            catch { }

            // 诊断：每秒把"期望值 / 实际 intensity / 字典里的值 / 所有全局光"打出来（前 12 次）
            if (_ambientDiagCount < 12 && Time.unscaledTime >= _nextAmbientDiag)
            {
                _nextAmbientDiag = Time.unscaledTime + 1f;
                _ambientDiagCount++;
                try
                {
                    int dictV = -999;
                    try { if (WorldGeneration.runSettings != null && WorldGeneration.runSettings.ContainsKey("ambientlight")) dictV = System.Convert.ToInt32(WorldGeneration.runSettings["ambientlight"]); } catch { }
                    var sb = new System.Text.StringBuilder();
                    foreach (var l in Resources.FindObjectsOfTypeAll<UnityEngine.Rendering.Universal.Light2D>())
                    {
                        if (l == null || l.gameObject == null || !l.gameObject.scene.IsValid()) continue;
                        if (l.lightType != UnityEngine.Rendering.Universal.Light2D.LightType.Global) continue;
                        sb.Append(l.name).Append("#").Append(l.GetInstanceID())
                          .Append("[").Append(l.enabled ? "开" : "关").Append("]=").Append(l.intensity.ToString("0.00")).Append("  ");
                    }
                    ReplayLog.Info("replay: 环境光诊断 #" + _ambientDiagCount + " 期望=" + v + "(" + want.ToString("0.00") + ")"
                        + " dict=" + dictV + " worldLight=" + (wg.ambientLight != null ? wg.ambientLight.name + "#" + wg.ambientLight.GetInstanceID() + "=" + wg.ambientLight.intensity.ToString("0.000") : "null")
                        + " fullBright=" + (fullBright ? 1 : 0)
                        + " | 全局光: " + sb.ToString().Trim());
                }
                catch { }
            }

            if (_ambientLogged != v)
            {
                _ambientLogged = v;
                if (ReplayPump.FullBright is bool fb)
                {
                    try { if (ConsoleScript.instance != null) ConsoleScript.instance.fullBright = fb; } catch { }
                }
                ReplayLog.Info("replay: 环境光 = " + v + "（" + want.ToString("0.00") + "，录像记录）");
            }
        }

        static int _anchorLogs;
        static float _nextAnchorLog;

        /// <summary>自由漫游：假身脱离目标，交给游戏自己的 noclip（WASD 悬浮）来开。</summary>
        public static bool FreeWalk;

        static System.Reflection.FieldInfo _shellCurStr;
        static System.Reflection.FieldInfo _shellTalkText;

        /// <summary>每帧把假身嘴巴清空：即使有别的路径给它写了台词，也会立刻消失。</summary>
        static void SilenceShellTalker(Body shell)
        {
            try
            {
                if (shell == null || shell.talker == null) return;
                var t = shell.talker;
                if (_shellCurStr == null)
                    _shellCurStr = typeof(Talker).GetField("currentString",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic);
                if (_shellTalkText == null)
                    _shellTalkText = typeof(Talker).GetField("text",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic);

                _shellCurStr?.SetValue(t, "");
                var tmp = _shellTalkText?.GetValue(t);
                if (tmp != null)
                {
                    var txt = tmp.GetType().GetProperty("text");
                    txt?.SetValue(tmp, "");
                }
            }
            catch { }
        }

        static bool _shellMovedToSpawn;

        // ---- 地形加载完成后把泛光（Bloom）开关一次，逼渲染管线重算一遍光照 ----
        // 回放里灯光颜色偶尔是错的，切一下 Bloom 就对了；只做一次。
        static int _bloomPhase;          // 0=未做 1=已关（等恢复） 2=已完成
        static float _bloomAt;
        static bool _bloomSavedActive;
        static UnityEngine.Rendering.Universal.Bloom _bloomComp;
        static SettingBool _bloomSetting;
        static bool _bloomSettingSaved;

        static void ApplyBiomePostProcess()
        {
            try { var w = WorldGeneration.world; if (w != null) w.UpdateBiomePostProcess(); } catch { }
        }

        static void TickBloomRefresh()
        {
            if (_bloomPhase == 2) return;
            float now = Time.unscaledTime;
            if (_bloomPhase == 0)
            {
                // 触发点：等 PlayerCamera.volume 一建好就切（太早 volume 是 null，切了等于空转；
                // 太晚就是用户说的“有点晚”）。25 秒还没等到就照样切，至少不比不切差。
                if (!ReplayPump.InitialLoadDone) return;
                bool hasVolume = false;
                try { hasVolume = PlayerCamera.main != null && PlayerCamera.main.volume != null; } catch { }
                float sinceEnter = Time.realtimeSinceStartup - _enterAt;
                if (!hasVolume && sinceEnter < 25f) return;
                _bloomPhase = 1;
                _bloomAt = now + 0.1f;
                // ① 首选：图像设置里的 bloom 选项（用户确认：改这个能刷新光照颜色）
                try { _bloomSetting = Settings.Get<SettingBool>("bloom"); } catch { _bloomSetting = null; }
                if (_bloomSetting != null)
                {
                    _bloomSettingSaved = _bloomSetting.value;
                    _bloomSetting.value = false;
                    ApplyBiomePostProcess();
                    ReplayLog.Info("replay: 泛光设置切换一次（bloom=false，0.1s 后恢复，原值=" + _bloomSettingSaved
                        + "，t=" + ((Time.realtimeSinceStartup - _enterAt)).ToString("0.0") + "s，volume="
                        + (PlayerCamera.main != null && PlayerCamera.main.volume != null ? PlayerCamera.main.volume.gameObject.name : "null") + "）");
                    return;
                }
                // ② 退路：直接改 Volume 里的 Bloom 组件
                _bloomComp = FindBloom();
                if (_bloomComp == null)
                {
                    _bloomPhase = 2;
                    ReplayLog.Warn("replay: 既没有 bloom 设置项也没有 Bloom 组件，跳过泛光刷新");
                    return;
                }
                _bloomSavedActive = _bloomComp.active;
                _bloomComp.active = false;
                ReplayLog.Info("replay: 地形加载完成，泛光切换一次（关闭，0.25s 后恢复）");
                return;
            }
            if (now < _bloomAt) return;
            bool usedSetting = _bloomSetting != null;
            try { if (_bloomSetting != null) _bloomSetting.value = _bloomSettingSaved; } catch { }
            try { if (_bloomComp != null) _bloomComp.active = _bloomSavedActive; } catch { }
            ApplyBiomePostProcess();
            _bloomPhase = 2;
            ReplayLog.Info("replay: 泛光已恢复（通过" + (usedSetting ? "设置项" : "Volume 组件") + "开关一次，用于刷新光照颜色）");
        }

        static UnityEngine.Rendering.Universal.Bloom FindBloom()
        {
            // ① 先走游戏自己的那条路：PlayerCamera.main.volume
            try
            {
                var cam = PlayerCamera.main;
                var vol = cam != null ? cam.volume : null;
                if (vol != null)
                {
                    var prof = vol.profile != null ? vol.profile : vol.sharedProfile;
                    UnityEngine.Rendering.Universal.Bloom b;
                    if (prof != null && prof.TryGet<UnityEngine.Rendering.Universal.Bloom>(out b) && b != null)
                    {
                        ReplayLog.Info("replay: 泛光取自 PlayerCamera.volume（" + vol.gameObject.name + "）");
                        return b;
                    }
                }
            }
            catch { }

            // ② 回放里 PlayerCamera.main.volume 常是 null（游戏自己那条 UpdateBiomePostProcess 也就跳过了），
            //    退而求其次：把场景里所有 Volume（含未激活）翻一遍，找带 Bloom 的那个。
            try
            {
                var vols = Resources.FindObjectsOfTypeAll<UnityEngine.Rendering.Volume>();
                for (int i = 0; i < vols.Length; i++)
                {
                    var v = vols[i];
                    if (v == null || v.gameObject == null) continue;
                    var prof = v.profile != null ? v.profile : v.sharedProfile;
                    if (prof == null) continue;
                    UnityEngine.Rendering.Universal.Bloom b;
                    if (prof.TryGet<UnityEngine.Rendering.Universal.Bloom>(out b) && b != null)
                    {
                        ReplayLog.Info("replay: 泛光取自场景 Volume（" + v.gameObject.name + "，global=" + v.isGlobal + "）");
                        return b;
                    }
                }
                ReplayLog.Warn("replay: 场景里 " + vols.Length + " 个 Volume 都没有 Bloom 覆盖");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 找 Volume 失败 " + e.Message); }
            return null;
        }

        /// <summary>把假身整体（根 + 独立肢体刚体）搬到指定点，相机取四肢平均才不会飘。</summary>
        static void MoveShellAndLimbs(Body shell, Vector2 want)
        {
            try
            {
                var old = shell.transform.position;
                var delta = new Vector2(want.x - old.x, want.y - old.y);
                shell.transform.position = new Vector3(want.x, want.y, old.z);
                if (_shellRbFor != shell) { _shellRbFor = shell; _shellRb = shell.GetComponent<Rigidbody2D>(); }
                if (_shellRb != null)
                {
                    _shellRb.velocity = Vector2.zero;
                    _shellRb.angularVelocity = 0f;
                    _shellRb.position = want;
                }
                if (shell.limbs != null)
                {
                    foreach (var limb in shell.limbs)
                    {
                        if (limb == null || limb.transform == null) continue;
                        bool child = false;
                        try { child = limb.transform.IsChildOf(shell.transform); } catch { }
                        if (child) continue;
                        try
                        {
                            limb.transform.position = new Vector3(
                                limb.transform.position.x + delta.x,
                                limb.transform.position.y + delta.y,
                                limb.transform.position.z);
                            if (limb.rb != null)
                            {
                                limb.rb.velocity = Vector2.zero;
                                limb.rb.angularVelocity = 0f;
                                limb.rb.position = limb.rb.position + delta;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 搬假身失败 " + e.Message); }
        }

        static float _nextCamDiag2;

        /// <summary>诊断：漫游/观战期间的相机链路，冻结时看这一行。</summary>
        static void CamModeDiag()
        {
            if (!ReplayPlugin.Diagnostics) return;
            try
            {
                if (!FreeWalk && !ReplaySpectator.Active) return;
                if (Time.unscaledTime < _nextCamDiag2) return;
                _nextCamDiag2 = Time.unscaledTime + 1f;
                var cs = ConsoleScript.instance;
                var cam = PlayerCamera.main;
                var shell = ShellBody;
                var b = cam != null ? cam.body : null;
                ReplayLog.Info("cammode: walk=" + FreeWalk + " spectate=" + ReplaySpectator.Active
                    + " noClip=" + (cs != null && cs.noClip)
                    + " noClipPos=" + (cs != null ? cs.noClipPos.ToString("0.0") : "-")
                    + " shell=" + (shell != null ? ((Vector2)shell.transform.position).ToString("0.0") : "-")
                    + " camBody=shell=" + (b != null && b == shell)
                    + " moveDir=" + (b != null ? b.moveDir.ToString("0.00") : "-")
                    + " cam=" + (cam != null ? ((Vector2)cam.transform.position).ToString("0.0") : "-")
                    + " isFreecam=" + (cam != null && cam.isFreecam));
            }
            catch { }
        }

        static void TickShellAnchor()
        {
            var shell = CameraShellBody();
            if (shell == null || shell.transform == null) return;
            // 5.5.5 会重建本地玩家身体：**引用变了**才需要补隐藏（比较引用是免费的），
            // 另加 0.5s 一次的兜底扫描（防止别处把渲染又打开）。不再每帧 GetComponent。
            bool shellChanged = ShellBody != shell;
            if (shellChanged)
            {
                ShellBody = shell;   // 以相机跟的那具为准，其它系统（KeepShellAlive 等）跟着换
            }

            if (shellChanged || Time.unscaledTime >= _nextShellCheck)
            {
                _nextShellCheck = Time.unscaledTime + 0.5f;
                try
                {
                    if (shell.gameObject.GetComponent<ReplayShellTag>() == null)
                    {
                        ReplayLog.Info("replay: 相机身体未隐藏（#" + shell.gameObject.GetInstanceID() + "），补处理");
                        ApplyShell(shell, null, true);
                    }
                }
                catch { }
            }

            // 自由漫游：位置由游戏的 ConsoleScript.noClip 每帧搬（走 body.moveDir），
            // 我们只负责把状态每帧重置回默认（不掉血、无 buff）。
            SilenceShellTalker(shell);

            if (FreeWalk || ReplaySpectator.FreecamOn)
            {
                // 漫游/自由相机：位置由游戏自己的 noClip/freecamPos 驱动，这里绝不能再搬假身，
                // 否则两个系统互相拉扯，表现为"漫游/跟随被固定住"。
                ResetShellState(shell);
                return;
            }

            // 点录像里的玩家会把 PlayerCamera.body 指过去（表现为"视角被锁到那个人身上"）。
            // 这不只是观感问题：body 变成远程身体后，模组会把它当本地玩家，行为会乱。这里每帧改回来。
            try
            {
                var cam0 = PlayerCamera.main;
                if (cam0 != null && cam0.body != null && cam0.body != shell)
                {
                    bool rec = false;
                    try
                    {
                        ScavPlayer plr0;
                        if (ScavPlayer.BodyToPlayerDict.TryGetValue(cam0.body, out plr0) && plr0 != null)
                            rec = !string.IsNullOrWhiteSpace(plr0.playerName) && plr0.playerName != "None_Name_Player";
                    }
                    catch { }
                    if (rec)
                    {
                        if (_camClampLogs < 5)
                        {
                            _camClampLogs++;
                            ReplayLog.Info("replay: 相机被指向录像玩家 " + cam0.body.name + "，已改回假身");
                        }
                        cam0.body = shell;
                    }
                }
            }
            catch { }

            Body tgt = null;
            if (_povBound && _povTarget != null) tgt = _povTarget.body;
            else if (ReplaySpectator.Active) tgt = ReplaySpectator.Current;
            if (tgt == null || tgt == shell)
            {
                ResetShellState(shell);   // 没有目标：也回到默认状态，别留着上一个人的 buff
                // 刚进世界、还没锁定目标时，假身先站到出生点（地图中上），
                // 否则镜头对着还没铺出来的空地（用户 2026-12-01 反馈）。
                if (tgt == null && !_shellMovedToSpawn)
                {
                    _shellMovedToSpawn = true;
                    var spawn = ReplayPump.LoadFocus();
                    MoveShellAndLimbs(shell, spawn);
                    ReplayLog.Info("replay: 假身先移到出生点 " + spawn.ToString("0.0") + "（等地形铺开）");
                }
                return;
            }

            // 模组的 Spectator 会把 customLookPos 钉在某个 Transform 上（残留下来时相机就在看旧点，
            // 鼠标的准星和实际世界坐标对不上，要去点一下"观战"才会被清掉）。
            // 跟随假身时这个字段必须是 null，否则就复位它。
            try
            {
                var camLk = PlayerCamera.main;
                if (camLk != null && camLk.customLookPos.HasValue && !ReplaySpectator.Active)
                    camLk.customLookPos = null;
            }
            catch { }

            var anchor = CameraAnchor(tgt);
            if (anchor == null) return;

            // 有目标了：之后的地形补写跟着目标走（由近到远）
            ReplayPump.NoteFocus(new Vector2(anchor.position.x, anchor.position.y));

            try
            {
                // 平滑搬运：直接对齐目标会"一卡一卡"（目标位置本身是离散来的，且相机的 lerp 会和外力打架）
                // 相机取的是**假身四肢平均**，而假身物种（Dune）和被观战玩家可能不同，身高差就变成镜头高低差。
                // 所以不按"锚点 + 固定偏移"，而是让假身的四肢平均**对准目标的四肢平均**——
                // 这样不管对方是哪种物种、站还是倒，镜头高度都等于"原版相机看那具身体"的高度。
                var old = shell.transform.position;
                var shellCur = new Vector2(old.x, old.y);

                // 假身的四肢可能被冻结（noclip/壳），相机取的是"假身四肢平均"，
                // 所以必须用差值把假身的平均推过去，不能直接把根节点设成目标坐标
                // （否则根动了、四肢没动，相机就原地不动 = 镜头没跟上）。
                Vector2? tgtAvg = LimbsAverage(tgt);
                Vector2? shellAvg = LimbsAverage(shell);
                Vector2 want;
                if (tgtAvg.HasValue && shellAvg.HasValue)
                    want = shellCur + (tgtAvg.Value - shellAvg.Value) + new Vector2(0f, ReplayPlugin.CameraYOffset);
                else
                    want = (Vector2)anchor.position + new Vector2(0f, ReplayPlugin.CameraYOffset);
                var cur = new Vector2(old.x, old.y);
                float dist = Vector2.Distance(cur, want);
                // 目标切换/距离过大时直接贴上去，平时按时间常数平滑
                // 布娃娃/倒地时四肢位置变化极快，用更硬的跟随，否则镜头明显落后
                float followRate = tgt.standing ? 18f : 40f;
                Vector2 pos2 = dist > 6f
                    ? want
                    : Vector2.Lerp(cur, want, 1f - Mathf.Exp(-followRate * Time.unscaledDeltaTime));
                var p = new Vector3(pos2.x, pos2.y, old.z);
                var delta = new Vector2(p.x - old.x, p.y - old.y);
                shell.transform.position = p;

                if (_shellRbFor != shell) { _shellRbFor = shell; _shellRb = shell.GetComponent<Rigidbody2D>(); }
                var rb = _shellRb;
                if (rb != null)
                {
                    rb.velocity = Vector2.zero;
                    rb.angularVelocity = 0f;
                    rb.position = new Vector2(p.x, p.y);
                }

                // 不再手动写相机 transform：相机 body 现在就是这具假身（camBody是假身=True），
                // 原版 HandleCameraPosition 会自己跟；硬写会和它的 lerp 打架，表现就是"一卡一卡"。
                var cam = PlayerCamera.main;

                // 每秒一条诊断，确认"假身 / 相机 body / 锚点"三者到底在不在一个地方
                if (ReplayPlugin.Diagnostics && _anchorLogs < 12 && Time.unscaledTime >= _nextAnchorLog)
                {
                    _nextAnchorLog = Time.unscaledTime + 1f;
                    _anchorLogs++;
                    var camL = PlayerCamera.main;
                    var sa = LimbsAverage(shell); var ta = LimbsAverage(tgt);
                    ReplayLog.Info("anchor: 假身=" + shell.name + "@" + ((Vector2)shell.transform.position).ToString("0.0")
                        + " 目标=" + tgt.name + "@" + ((Vector2)tgt.transform.position).ToString("0.0")
                        + " 锚点=" + ((Vector2)p).ToString("0.0")
                        + " 假身平均=" + (sa.HasValue ? sa.Value.ToString("0.0") : "-")
                        + " 目标平均=" + (ta.HasValue ? ta.Value.ToString("0.0") : "-")
                        + " 相机=" + (camL != null ? ((Vector2)camL.transform.position).ToString("0.0") : "-")
                        + " camBody=" + (cam != null && cam.body != null ? cam.body.name + "#" + cam.body.GetInstanceID() : "-")
                        + " camBody是假身=" + (cam != null && cam.body == shell));
                }

                // 肢体：如果它们是假身的子物体，跟着根节点已经动了 → 不能再补 delta（会走两倍）；
                // 不是子物体（独立 Rigidbody2D）的才手动搬。相机取四肢平均，搬错就是镜头飘。
                if (shell.limbs != null)
                {
                    foreach (var limb in shell.limbs)
                    {
                        if (limb == null || limb.transform == null) continue;
                        bool child = false;
                        try { child = limb.transform.IsChildOf(shell.transform); } catch { }
                        if (child) continue;

                        try
                        {
                            limb.transform.position = new Vector3(
                                limb.transform.position.x + delta.x,
                                limb.transform.position.y + delta.y,
                                limb.transform.position.z);
                            if (limb.rb != null)
                            {
                                limb.rb.velocity = Vector2.zero;
                                limb.rb.angularVelocity = 0f;
                                limb.rb.position = limb.rb.position + delta;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            CopyShellState(tgt, shell);
            PainDiag(tgt, shell);
        }

        /// <summary>
        /// 把假身的状态重置成"健康、不渴不饿、心情中性"的默认值（游戏自己的初始值）。
        /// 自由漫游时每帧调用 —— 这就是"不掉血"：伤害/中毒/流血下一帧就被覆盖掉。
        /// 数值来源：Body..ctor / Body.Awake（hunger/thirst/stamina/energy 按用户要求取 99，happiness 0）。
        /// </summary>
        static void ResetShellState(Body b)
        {
            if (b == null) return;
            try
            {
                b.consciousness = 100f;
                b.brainHealth = 100f;
                b.bloodVolume = 100f;
                b.bloodOxygen = 100f;
                b.heartRate = 70f;
                b.respiratoryRate = 100f;
                b.bloodPressure = 120f;
                b.temperature = 37f;

                b.hunger = 99f;
                b.thirst = 99f;
                b.stamina = 99f;
                b.energy = 99f;
                b.happiness = 0f;

                b.averagePain = 0f;
                b.painShock = 0f;
                b.adrenaline = 0f;
                b.totalBleedSpeed = 0f;
                b.radiationSickness = 0f;
                b.sicknessAmount = 0f;
                b.wetness = 0f;
                b.dirtyness = 0f;
                b.overEncumberance = 0f;
                b.weightOffset = 0f;
            }
            catch { }
        }

        /// <summary>F4：跟随 ↔ 自由漫游。进漫游前先把 noClipPos 对到当前位置（不然第一帧会被拽回 0,0）。</summary>
        public static void ToggleFreeWalk()
        {
            FreeWalk = !FreeWalk;
            try
            {
                var cs = ConsoleScript.instance;
                var shell = ShellBody;
                if (FreeWalk)
                {
                    if (cs != null && shell != null)
                    {
                        cs.noClipPos = (Vector2)shell.transform.position;
                        cs.noClip = true;
                    }
                    if (shell != null) ResetShellState(shell);
                    ReplayLog.Info("replay: 自由漫游 开（游戏 noclip：WASD 悬浮，假身状态每帧重置）");
                }
                else
                {
                    if (cs != null) cs.noClip = false;
                    ReplayLog.Info("replay: 自由漫游 关（回到跟随）");
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 切换自由漫游失败 " + e.Message); }
        }

        /// <summary>
        /// 把观战目标的**整套生理状态**抄到假身（每帧）：
        /// 意识/疼痛/血氧/血压/心率/呼吸/体温/饥饿/感染/肢体伤口……
        /// 这样 buff 栏、屏幕特效、体检 UI（血压/心率/ECG 波形）看到的都是目标的真实数值。
        /// 以前只抄了 16 个字段，血压心率这些没抄，所以显示的是假身自己的默认值。
        /// </summary>
        static float _nextPainDiag;

        

        /// <summary>诊断：疼痛链路。受伤（肌肉/皮肤<100 或流血>0）时每帧都打，否则 10 秒一条。</summary>
        static void PainDiag(Body tgt, Body shell)
        {
            if (!ReplayPlugin.Diagnostics) return;
            try
            {
                var cam = PlayerCamera.main;
                var cb = cam != null ? cam.body : null;

                float cbPain = -1f, cbMinMuscle = 101f, cbBleed = -1f, cbMinSkin = 101f, tgMinMuscle = 101f;
                int cbN = 0, cbDism = 0, cbBroken = 0;
                if (cb != null && cb.limbs != null)
                {
                    cbN = cb.limbs.Length;
                    float sum = 0f, bl = 0f;
                    foreach (var l in cb.limbs)
                    {
                        if (l == null) continue;
                        sum += l.pain; bl += l.bleedAmount;
                        if (l.muscleHealth < cbMinMuscle) cbMinMuscle = l.muscleHealth;
                        if (l.skinHealth < cbMinSkin) cbMinSkin = l.skinHealth;
                        if (l.dismembered) cbDism++;
                        if (l.broken) cbBroken++;
                    }
                    if (cbN > 0) { cbPain = sum / cbN; cbBleed = bl; }
                }
                if (tgt != null && tgt.limbs != null)
                    foreach (var l in tgt.limbs)
                        if (l != null && l.muscleHealth < tgMinMuscle) tgMinMuscle = l.muscleHealth;

                bool hurt = cbMinMuscle < 99.5f || cbMinSkin < 99.5f || cbBleed > 0.001f || cbDism > 0 || cbBroken > 0;
                if (!hurt && Time.unscaledTime < _nextPainDiag) return;
                _nextPainDiag = Time.unscaledTime + 10f;

                Material pass = null;
                float painSmooth = -1f;
                if (cam != null)
                {
                    var t = cam.GetType();
                    pass = t.GetField("mainScreenPass", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(cam) as Material;
                    var f = t.GetField("painSmooth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (f != null) painSmooth = (float)f.GetValue(cam);
                }

                string mats = "";
                try
                {
                    if (cam != null)
                    {
                        foreach (var fi in cam.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                        {
                            if (fi.FieldType != typeof(Material)) continue;
                            var m = fi.GetValue(cam) as Material;
                            if (m == null) continue;
                            if (!m.HasProperty("_Pain")) continue;
                            mats += " " + fi.Name + ":_Pain=" + m.GetFloat("_Pain").ToString("0.000");
                        }
                    }
                }
                catch { }
                ReplayLog.Info("pain: mats=" + mats + " | camBody=" + (cb != null ? cb.name + "#" + cb.GetInstanceID() : "-")
                    + "=shell:" + (cb != null && cb == shell)
                    + " avgPain=" + (cb != null ? cb.averagePain.ToString("0.0") : "-")
                    + " 肢体均痛=" + cbPain.ToString("0.0")
                    + " 最低肌肉=" + (cbMinMuscle > 100f ? "-" : cbMinMuscle.ToString("0"))
                    + " 最低皮肤=" + (cbMinSkin > 100f ? "-" : cbMinSkin.ToString("0"))
                    + " 流血=" + cbBleed.ToString("0.00")
                    + " 断肢=" + cbDism + "/" + cbN + " 骨折=" + cbBroken
                    + " || painSmooth=" + painSmooth.ToString("0.000")
                    + " 材质_Pain=" + (pass != null ? pass.GetFloat("_Pain").ToString("0.000") : "-")
                    + " || 目标=" + (tgt != null ? tgt.name : "-")
                    + " 目标最低肌肉=" + (tgMinMuscle > 100f ? "-" : tgMinMuscle.ToString("0"))
                    + " freecam=" + ReplaySpectator.FreecamOn);
            }
            catch { }
        }

        static void CopyShellState(Body from, Body to)
        {
            if (from == null || to == null || from == to) return;
            try
            {
                EnsureVitalFields();
                float now = Time.unscaledTime;
                for (int i = 0; i < _bodyVitalFields.Length; i++)
                {
                    var f = _bodyVitalFields[i];
                    try
                    {
                        object raw = f.GetValue(from);
                        if (ReplayPlugin.SmoothVitals && raw is float fv)
                            f.SetValue(to, SmoothValue(f, fv, now));
                        else
                            f.SetValue(to, raw);
                    }
                    catch { }
                }

                // 肢体级：每根肢体的疼痛/皮肤/肌肉/感染/流血，体检 UI 和伤口界面都读这些
                if (from.limbs != null && to.limbs != null)
                {
                    int n = Mathf.Min(from.limbs.Length, to.limbs.Length);
                    for (int li = 0; li < n; li++)
                    {
                        var a = from.limbs[li]; var b = to.limbs[li];
                        if (a == null || b == null) continue;
                        for (int i = 0; i < _limbVitalFields.Length; i++)
                        {
                            var f = _limbVitalFields[i];
                            try { f.SetValue(b, f.GetValue(a)); } catch { }
                        }
                        MirrorLimbComponent(a, b, "TourniquetScript");
                        MirrorLimbComponent(a, b, "SplintLimb");
                        MirrorLimbComponent(a, b, "ChilledLimb");
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 生理量的阶梯平滑：服务端同步频率低（几十毫秒到秒级），数值是一次次跳变的。
        /// 这里按"延迟一小段 + 在两次采样之间线性插值"来渲染，看起来连续，误差不超过一个同步间隔。
        /// 真正的"提前读下一个包"需要把生理量单独高频录进录像（新通道），这里先做不依赖格式的版本。
        /// </summary>
        sealed class VitalSample
        {
            public float T0, V0, T1, V1;
            public bool Has;
        }

        static readonly System.Collections.Generic.Dictionary<System.Reflection.FieldInfo, VitalSample> _vitalSamples =
            new System.Collections.Generic.Dictionary<System.Reflection.FieldInfo, VitalSample>();

        static float SmoothValue(System.Reflection.FieldInfo f, float v, float now)
        {
            VitalSample s;
            if (!_vitalSamples.TryGetValue(f, out s))
            {
                s = new VitalSample();
                _vitalSamples[f] = s;
            }

            if (!s.Has) { s.T0 = s.T1 = now; s.V0 = s.V1 = v; s.Has = true; return v; }

            // 值没变：直接用（不用记新采样，避免抖动刷采样）
            if (Mathf.Abs(v - s.V1) < 0.0001f) return s.V1;

            s.T0 = s.T1; s.V0 = s.V1;
            s.T1 = now; s.V1 = v;

            float lag = Mathf.Max(0f, ReplayPlugin.SmoothVitalsLag);
            float at = now - lag;
            if (at <= s.T0 || s.T1 <= s.T0) return s.V1;
            if (at >= s.T1) return s.V1;
            float k = (at - s.T0) / (s.T1 - s.T0);
            return Mathf.Lerp(s.V0, s.V1, k);
        }

        static System.Reflection.FieldInfo[] _bodyVitalFields;
        static System.Reflection.FieldInfo[] _limbVitalFields;

        static readonly string[] BodyVitalNames =
        {
            "charType", "consciousness", "brainHealth", "bloodVolume", "bloodOxygen", "bloodPressure",
            "bloodPressureReadout", "bloodVesselSize", "bloodViscosity", "bloodScale", "bloodPressureChangeFromMedicine",
            "heartRate", "heartRatePressureOffset", "heartProg", "respiratoryRate", "breathing",
            "averagePain", "painShock", "shock", "censorPain", "adrenaline", "curAdrenaline",
            "radiationSickness", "sicknessAmount", "septicShock", "internalBleeding", "totalBleedSpeed",
            "temperature", "tempDiffFromNormal", "wetness", "dirtyness", "clawHealth",
            "stamina", "hunger", "thirst", "energy", "happiness",
            "overEncumberance", "totalEncumberance", "maxEncumberance", "weightOffset",
            "disfigured", "eyeGone", "bothEyesGone", "hasCargo",
            "infectionChanceMultiplier", "staminaGainMultiplier",
        };

        static readonly string[] LimbVitalNames =
        {
            "pain", "skinHealth", "muscleHealth", "infectionAmount", "infected",
            "bleedAmount", "blockedBleeding", "disinfectionTime", "furBloodAmount",
            // 体检面板的伤情图标依赖这些：破片/骨折/脱臼/夹板/感染/出血速度
            "shrapnel", "broken", "dislocated", "splinted", "bonusRot",
            "dislocationTimer", "boneHealTimer", "bleedSpeedMult", "bandageSlowAmount",
            "isVital", "isHead", "isAbdomen", "prostheticInfo",
        };


        static readonly System.Collections.Generic.Dictionary<string, Type> _compTypes =
            new System.Collections.Generic.Dictionary<string, Type>();

        /// <summary>止血带/夹板/冻伤这些在游戏里是**组件**而不是字段，图标/按钮靠 GetComponent 判断，需要把组件也镜像过去。</summary>
        static void MirrorLimbComponent(Limb from, Limb to, string typeName)
        {
            try
            {
                Type t;
                if (!_compTypes.TryGetValue(typeName, out t) || t == null)
                {
                    t = AccessTools.TypeByName(typeName);
                    _compTypes[typeName] = t;
                }
                if (t == null) return;
                var has = from.GetComponent(t) != null;
                var mine = to.GetComponent(t);
                if (has && mine == null)
                {
                    to.gameObject.AddComponent(t);
                }
                else if (!has && mine != null)
                {
                    UnityEngine.Object.Destroy(mine);
                }
            }
            catch { }
        }

        static void EnsureVitalFields()
        {
            if (_bodyVitalFields != null) return;
            var bt = typeof(Body);
            var lb = typeof(Limb);
            var lf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var list = new System.Collections.Generic.List<System.Reflection.FieldInfo>();
            foreach (var n in BodyVitalNames)
            {
                var f = bt.GetField(n, lf);
                if (f != null) list.Add(f);
            }
            _bodyVitalFields = list.ToArray();

            var llist = new System.Collections.Generic.List<System.Reflection.FieldInfo>();
            foreach (var n in LimbVitalNames)
            {
                var f = lb.GetField(n, lf);
                if (f != null) llist.Add(f);
            }
            _limbVitalFields = llist.ToArray();
        }


        static Body FirstLivingBody()
        {
            // 排除 spc（我们自己造的空壳），优先"活着 + 有名字"的身体
            Body aliveNamed = null, aliveAny = null, any = null;
            foreach (var kv in ScavPlayer.BodyToPlayerDict)
            {
                var b = kv.Key;
                if (b == null) continue;
                var n = kv.Value != null ? kv.Value.playerName : null;
                bool isSpc = n == "spc" || b.name == "spc";
                bool named = !isSpc && !string.IsNullOrWhiteSpace(n) && n != "None_Name_Player" && n != "None";
                if (named && b.alive && aliveNamed == null) aliveNamed = b;
                if (b.alive && !isSpc && aliveAny == null) aliveAny = b;
                if (named && any == null) any = b;
            }
            return aliveNamed != null ? aliveNamed : aliveAny != null ? aliveAny : any;
        }

        static int _povCycle;
        static float _nextRenderRepair;
        
        static float _nextCamDiag;
        static float _nextVisualClean;

        /// <summary>F3：在场景里的所有玩家身体之间循环切换视角。</summary>


        /// <summary>只保留指定身体可见。</summary>
        static void HideAllExcept(Body keep)
        {
            try
            {
                // 先把目标恢复到可见/可模拟（之前可能被隐藏过）
                if (keep != null)
                {
                    var krb = keep.GetComponent<Rigidbody2D>();
                    if (krb != null) krb.simulated = true;
                    foreach (var r in keep.GetComponentsInChildren<Renderer>(true))
                        if (r != null && !r.enabled) r.enabled = true;
                }

                int hidden = 0;
                foreach (var kv in ScavPlayer.BodyToPlayerDict)
                {
                    var b = kv.Key;
                    if (b == null || ReferenceEquals(b, keep)) continue;
                    var rb = b.GetComponent<Rigidbody2D>();
                    if (rb != null) { rb.velocity = Vector2.zero; rb.simulated = false; }
                    foreach (var r in b.GetComponentsInChildren<Renderer>(true))
                        if (r != null && r.enabled) { r.enabled = false; hidden++; }
                }
                if (hidden > 0) ReplayLog.Info("replay: 隐藏其余 " + hidden + " 个渲染器");
            }
            catch { }
        }



        static bool _randomChecked;
        static bool _loadTimed;

        /// <summary>
        /// 世界生成完成后，把当前 Random.state 和录像关键帧里存的对比。
        /// 不一致 = 回放的随机序列已经分叉，战利品必然对不上。
        /// </summary>
        static void LogRandomDivergence()
        {
            if (_randomChecked) return;
            try
            {
                if (WorldGeneration.world == null || !WorldGeneration.world.worldExists) return;

                if (!_loadTimed)
                {
                    _loadTimed = true;
                    if (ReplayPlugin.AutoSpectator) ReplaySpectator.Enable();
                    if (ReplayPlugin.AutoSpectate) ReplayPump.InjectForceSpectator();
                    float dt = Time.realtimeSinceStartup - ReplayPump.StartedAtRealtime;
                    ReplayLog.Info("replay: 进世界耗时 " + dt.ToString("0.0") + "s（从开始播放算起）");
                }

                if (!ReplayPump.TryGetFirstKeyframeRandom(out int r0, out int r1, out int r2, out int r3)) return;

                _randomChecked = true;
                ReplayRecorder.GetRandomState(out int c0, out int c1, out int c2, out int c3);
                bool same = c0 == r0 && c1 == r1 && c2 == r2 && c3 == r3;
                ReplayLog.Info("replay: 随机状态校验 " + (same ? "一致" : "已分叉")
                    + " | 录像=" + r0 + "," + r1 + "," + r2 + "," + r3
                    + " | 当前=" + c0 + "," + c1 + "," + c2 + "," + c3);
            }
            catch { }
        }

        static float _waitDiagAt;
        static System.Reflection.FieldInfo _fInstantiating2;
        static System.Reflection.FieldInfo _reminderField2;
        static System.Reflection.PropertyInfo _reminderProp2;
        static float _paramsFallbackAt;
        static float _spawnRedeliverAt;
        static int _spawnRedeliverLogs;
        static System.Reflection.PropertyInfo _pServerGen2;

        // 回放 Tick 内部分段计时（只在整段 >50ms 时打一行，定位“每 2 秒卡一下”用）
        static float _tkT0;
        static readonly float[] _tkGrp = new float[8];
        static void TkMark(int i)
        {
            float now = Time.realtimeSinceStartup;
            _tkGrp[i] += (now - _tkT0) * 1000f;
            _tkT0 = now;
        }

        static bool _waitTypesInit;
        static System.Reflection.PropertyInfo _pReminderWait;
        static System.Reflection.FieldInfo _fReminderWait, _fReminderWait2, _fFinishedWait, _fParamsUsedWait;

        /// <summary>只查一次模组类型/字段并缓存（AccessTools.TypeByName 会遍历全部程序集，很贵）。</summary>
        static void InitWaitTypes()
        {
            if (_waitTypesInit) return;
            _waitTypesInit = true;
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            try
            {
                var cm = AccessTools.TypeByName("Together.ClientMain");
                if (cm != null)
                {
                    if (_pServerGen2 == null) _pServerGen2 = cm.GetProperty("ServerIsGeneratingWorld", F);
                    _pReminderWait = cm.GetProperty("_last_reminderpack_while_generating_received", F);
                    _fReminderWait = cm.GetField("_last_reminderpack_while_generating_received", F);
                    _fReminderWait2 = cm.GetField("_last_reminderpack_while_generating_received__", F);
                }
                var wmp = AccessTools.TypeByName("Together.WorldMP");
                if (wmp != null)
                    _fFinishedWait = wmp.GetField("client_technically_finished_worldgen_now_just_waiting_for_server", F);
                var gp = AccessTools.TypeByName("Together.WorldGeneration_GenerateWorld_MultiplayerPatch");
                if (gp != null)
                    _fParamsUsedWait = gp.GetField("client_firstworldgenparams_are_used", F);
            }
            catch { }
        }

        /// <summary>每 2 秒打印客户端到底卡在哪个等待标志上（回放卡加载时用）。</summary>
        static void LogClientWaitState()
        {
            if (Time.unscaledTime < _waitDiagAt) return;
            _waitDiagAt = Time.unscaledTime + 2f;
            try
            {
                var w = WorldGeneration.world;
                string text = "?";
                try { if (w != null && w.loadingText != null) text = w.loadingText.text; } catch { }

                bool gen = w != null && w.generatingWorld;
                bool exists = w != null && w.worldExists;
                bool inst = false;
                try
                {
                    if (w != null)
                    {
                        if (_fInstantiating2 == null)
                            _fInstantiating2 = w.GetType().GetField("instantiatingWorld", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        if (_fInstantiating2 != null) inst = (bool)_fInstantiating2.GetValue(w);
                    }
                }
                catch { }

                int nz = 0;
                try
                {
                    var wb = Together.WorldChunkSync.worldBlocks;
                    if (wb != null)
                    {
                        int wx = wb.GetLength(0), wy = wb.GetLength(1);
                        for (int i = 0; i < 8; i++)
                        for (int j = 0; j < 8; j++)
                            if (wb[(i * wx / 8) + wx / 16, (j * wy / 8) + wy / 16] != 0) nz++;
                    }
                }
                catch { }

                bool wcWorldNull = true;
                try { wcWorldNull = Together.WorldChunkSync.world == null; } catch { }

                // AccessTools.TypeByName 每次都会遍历所有已加载程序集的全部类型（Assembly-CSharp 里几万个），
                // 这里原来每 2 秒调 3 次 → 实测整段 wait≈95ms，就是“每 2 秒卡一下”的真身。
                // 全部改成只查一次并缓存。
                InitWaitTypes();
                object serverGen = null, reminder = null, paramsUsed = null, finishedWaiting = null;
                try
                {
                    if (_pServerGen2 != null) serverGen = _pServerGen2.GetValue(null);
                    reminder = "p=" + (_pReminderWait != null ? _pReminderWait.GetValue(null) : null)
                        + " f1=" + (_fReminderWait != null ? _fReminderWait.GetValue(null) : null)
                        + " f2=" + (_fReminderWait2 != null ? _fReminderWait2.GetValue(null) : null);
                    if (_fFinishedWait != null) finishedWaiting = _fFinishedWait.GetValue(null);
                    if (_fParamsUsedWait != null) paramsUsed = _fParamsUsedWait.GetValue(null);
                }
                catch { }

                // 这三个 FindObjectsOfType 会走遍整个场景：实测在回放里每次 ~100ms，
                // 而这里又每 2 秒调用一次 → 就是“每 2 秒卡一下”的最后一块（2026-12-01 实测：
                // 25 条 `客户端等待状态` 与 25 条 mode>90ms 的帧一一对应）。
                // 默认只在开了 [Debug] Diagnostics 时才数，正常回放不再付这个代价。
                string nbText = "-", bodyText = "-", spText = "-", siText = "-";
                if (ReplayPlugin.Diagnostics)
                {
                    int nbCount = 0, bodyCount = 0, spCount = 0, siCount = 0;
                    try { foreach (var nb in UnityEngine.Object.FindObjectsOfType<Together.NetBody>()) if (nb != null && nb.gameObject.scene.IsValid()) nbCount++; } catch { }
                    try { foreach (var bd in UnityEngine.Object.FindObjectsOfType<Body>()) if (bd != null && bd.gameObject.scene.IsValid()) bodyCount++; } catch { }
                    try { foreach (var sp in UnityEngine.Object.FindObjectsOfType<ScavPlayer>()) if (sp != null) spCount++; } catch { }
                    try { siCount = Together.NetObjectRegistry.SyncRegistry != null ? Together.NetObjectRegistry.SyncRegistry.Count : 0; } catch { }
                    nbText = nbCount.ToString(); bodyText = bodyCount.ToString();
                    spText = spCount.ToString(); siText = siCount.ToString();
                }

                ReplayLog.Info("replay: 客户端等待状态 bodies=" + bodyText + " netBodies=" + nbText
                    + " scavPlayers=" + spText + " syncInfo=" + siText
                    + " text='" + text + "' gen=" + (gen ? 1 : 0)
                    + " exists=" + (exists ? 1 : 0) + " inst=" + (inst ? 1 : 0) + " wcWorldNull=" + (wcWorldNull ? 1 : 0)
                    + " blocks=" + nz + "/64 serverGen=" + serverGen + " reminder=" + reminder
                    + " paramsUsed=" + paramsUsed + " finishedWaiting=" + finishedWaiting);
            }
            catch (Exception e) { ReplayLog.Warn("replay: 等待状态诊断失败 " + e.Message); }
        }
        static void MirrorClientWaitFlags()
        {
            if (!_mirrorInit)
            {
                _mirrorInit = true;
                try
                {
                    var t = AccessTools.TypeByName("Together.ClientMain");
                    if (t != null)
                    {
                        _serverGenProp = t.GetProperty("ServerIsGeneratingWorld", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        var wg = AccessTools.TypeByName("Together.WorldGeneration_GenerateWorld_MultiplayerPatch");
                        if (wg != null)
                        {
                            // 回放里"世界参数已就绪"要恒为 false：客户端一旦置 true 就会等一份
                            // 只存在于真实对局里的新种子公告，单人开房的录像里没有 → 永久卡住。
                            _genParamsUsedField = wg.GetField("client_firstworldgenparams_are_used", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        }
                        _reminderProp = t.GetProperty("_last_reminderpack_while_generating_received", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (_reminderProp == null)
                            _reminderField = t.GetField("_last_reminderpack_while_generating_received", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (_reminderField == null)
                            _reminderField = t.GetField("_last_reminderpack_while_generating_received__", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        // 5.5.5 有“属性 + 两个同名/双下划线字段”：等待循环读的是属性，
                        // 只写普通字段没用，必须把 __ 字段和属性都置真。
                        _reminderField2 = t.GetField("_last_reminderpack_while_generating_received__", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        _reminderProp2 = t.GetProperty("_last_reminderpack_while_generating_received", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                        if (_serverGenProp != null && (_reminderProp != null || _reminderField != null))
                            ReplayLog.Info("replay: 等待标志已接管 ServerGen=prop reminder=" + (_reminderProp != null ? "prop" : "field"));
                        if (_serverGenProp == null || (_reminderProp == null && _reminderField == null))
                            ReplayLog.Warn("replay: 没找到客户端等待标志 ServerGen=" + (_serverGenProp != null)
                                + " reminderProp=" + (_reminderProp != null) + " reminderField=" + (_reminderField != null));
                    }
                }
                catch (Exception e) { ReplayLog.Warn("replay: 等待标志初始化失败 " + e.Message); }
            }

            // 按 5.5.5 的顺序：等录像里的种子公告自己放行，不抢跑；只在等不到时兜底。
            try
            {
                if (_genParamsUsedField != null)
                {
                    bool used = (bool)_genParamsUsedField.GetValue(null);
                    if (used)
                    {
                        if (_paramsFallbackAt <= 0f) _paramsFallbackAt = Time.unscaledTime;
                        else if (Time.unscaledTime - _paramsFallbackAt > 5f)
                        {
                            _genParamsUsedField.SetValue(null, false);
                            _paramsFallbackAt = 0f;
                            ReplayLog.Warn("replay: 5 秒没等到种子公告，兜底放行客户端生成（旧录像没有 58）");
                        }
                    }
                    else _paramsFallbackAt = 0f;
                }
            }
            catch { }

            // 客户端在等服务器给 spawn 位置时，把录像里录到的 BodyTeleportPacket 重发一次；
            // 不再直接改 _last_reminderpack_while_generating_received（那是客户端自己的状态）。
            try
            {
                bool serverGen = _serverGenProp != null && (bool)_serverGenProp.GetValue(null);
                bool gotSpawn = ReminderValue();
                if (serverGen && !gotSpawn && Time.unscaledTime >= _spawnRedeliverAt)
                {
                    _spawnRedeliverAt = Time.unscaledTime + 1f;
                    if (ReplayPump.TryRedeliverSpawnPacket() && _spawnRedeliverLogs++ < 5)
                        ReplayLog.Info("replay: 客户端等 spawn，重发录像里的 BodyTeleportPacket");
                }
            }
            catch { }
        }

        static bool ReminderValue()
        {
            try
            {
                if (_reminderProp != null) return (bool)_reminderProp.GetValue(null);
                if (_reminderField != null) return (bool)_reminderField.GetValue(null);
                if (_reminderField2 != null) return (bool)_reminderField2.GetValue(null);
                if (_reminderProp2 != null) return (bool)_reminderProp2.GetValue(null);
            }
            catch { }
            return false;
        }

        static readonly System.Collections.Generic.List<Behaviour> _modOpts = new System.Collections.Generic.List<Behaviour>();

        /// <summary>回放期间停用模组的优化器组件（可疑的每 2 秒卡顿源）。退出时恢复。</summary>
        static void SetModOptimizers(bool enable)
        {
            try
            {
                if (enable)
                {
                    foreach (var b in _modOpts) { try { if (b != null) b.enabled = true; } catch { } }
                    ReplayLog.Info("replay: 模组优化器已恢复 " + _modOpts.Count + " 个");
                    _modOpts.Clear();
                    return;
                }

                _modOpts.Clear();
                var all = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>();
                foreach (var mb in all)
                {
                    if (mb == null) continue;
                    var tn = mb.GetType().Name;
                    if (tn != "ChunkSleep" && tn != "ChunkSleepAnchor") continue;
                    if (!mb.enabled) continue;
                    mb.enabled = false;
                    _modOpts.Add(mb);
                }
                ReplayLog.Info("replay: 模组优化器已停用 " + _modOpts.Count + " 个（ChunkSleep/Anchor）");
            }
            catch (Exception e) { ReplayLog.Warn("replay: 优化器开关失败 " + e.Message); }
        }

        static readonly System.Collections.Generic.List<Behaviour> _disabledScripts = new System.Collections.Generic.List<Behaviour>();

        /// <summary>
        /// 二分排查用：回放开始时按配置批量停用脚本，退出回放恢复。
        ///   none          = 不停用（默认）
        ///   mod           = 停用所有模组组件（命名空间 Together.* / KrokV5Optimization.*，排除 Together.Replay）
        ///   逗号分隔类名  = 只停用这些类（例如 GuardScript,TurretScript）
        /// </summary>
        static void ApplyScriptBlacklist(bool enable)
        {
            try
            {
                if (enable)
                {
                    foreach (var b in _disabledScripts) { try { if (b != null && !b.enabled) b.enabled = true; } catch { } }
                    if (_disabledScripts.Count > 0) ReplayLog.Info("replay: 脚本二分已恢复 " + _disabledScripts.Count + " 个");
                    _disabledScripts.Clear();
                    return;
                }

                string mode = ReplayPlugin.DisableScriptsInReplay;
                if (string.IsNullOrWhiteSpace(mode) || mode.Trim().ToLowerInvariant() == "none") return;
                mode = mode.Trim();
                bool modMode = mode.Equals("mod", StringComparison.OrdinalIgnoreCase);
                var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!modMode)
                    foreach (var s in mode.Split(',')) if (!string.IsNullOrWhiteSpace(s)) names.Add(s.Trim());

                _disabledScripts.Clear();
                int matched = 0;
                var perType = new System.Collections.Generic.Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null || !mb.enabled) continue;
                    var t = mb.GetType();
                    var ns = t.Namespace ?? "";
                    bool hit;
                    if (modMode)
                        hit = (ns.StartsWith("Together", StringComparison.Ordinal) && !ns.StartsWith("Together.Replay", StringComparison.Ordinal))
                              || ns.StartsWith("KrokV5Optimization", StringComparison.Ordinal);
                    else
                        hit = names.Contains(t.Name);
                    if (!hit) continue;
                    mb.enabled = false;
                    _disabledScripts.Add(mb);
                    matched++;
                    int c; perType.TryGetValue(t.Name, out c); perType[t.Name] = c + 1;
                }
                ReplayLog.Info("replay: 脚本二分停用 " + matched + " 个（模式 " + mode + "）");
                int shown = 0;
                foreach (var kv in perType)
                {
                    if (shown++ >= 12) break;
                    ReplayLog.Info("replay:   停用 " + kv.Key + " x" + kv.Value);
                }
            }
            catch (Exception e) { ReplayLog.Warn("replay: 脚本二分失败 " + e.Message); }
        }

        public static void Enter()
        {
            Active = true;
            _ambientLogged = -99;
            _ambientResetCount = 0;
            _entitiesPlaced = false;
            _bgWallsDone = false;
            _nextBgWallCheck = 0f;
            _placeDiagAt = 0f;
            _climbReapplyAt = 0f;
            _shellMovedToSpawn = false;
            try { ReplayView.ResetForReplay(); } catch { }
            _bloomPhase = 0;
            _bloomComp = null;
            _bloomSetting = null;
            ReplayPump.FocusFromTarget = false;
            _nextPlaceEntities = 0f;
            _placeStage = 0;
            _skyAttempts = 0;
            _anchorLogs = 0;
            _nextAnchorLog = 0f;
            _vitalSamples.Clear();
            _lastChunkCount = 0;
            _chunkStableSince = 0f;
            _ambientDiagCount = 0;
            _nextAmbientDiag = 0f;
            FreeWalk = false;
            try { var cs0 = ConsoleScript.instance; if (cs0 != null) cs0.noClip = false; } catch { }
            try { ReplayRecorder.RemoveFakeClientNow(); } catch { }   // 回放里不能留着假客户端（UI 遍历会空引用）
            try { if (UIInGame.SpectatorModeActive) UIInGame.StopSpectatorMode(); } catch { }   // 回放不要观战面板
            _skyDone = false;
            _loadingHidden = false;
            _enterAt = Time.unscaledTime;
            // 每次 Begin（含 seek 重开）都要重置：旧空壳已被销毁，它们的 InstanceID 可能被新对象复用，
            // 不清就会把新空壳当成"已处理过"而跳过命名/noclip/LocalPlayer 绑定。
            _handledShells.Clear();
            try
            {
                // 这个 Unity 构建的枚举只有 Disabled/Enabled/Manual（没有 Incremental），
                // 增量 GC 只能在 Player Settings 里开；这里只把当前状态记进日志。
                ReplayLog.Info("replay: GC 模式=" + UnityEngine.Scripting.GarbageCollector.GCMode
                    + " 增量=" + UnityEngine.Scripting.GarbageCollector.isIncremental);
            }
            catch { }
            ReplayLoopProbe.Install();
            ApplyScriptBlacklist(false);
            try
            {
                if (ReplayPlugin.ManualGCNoCollect)
                {
                    UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Manual;
                    ReplayLog.Info("replay: GC 切到 Manual，播放期间完全不回收（实验）");
                }
            }
            catch (Exception eg) { ReplayLog.Warn("replay: Manual GC 设置失败 " + eg.Message); }
            if (ReplayPlugin.BlankRenderers) ReplayRenderBlank.Apply();
            // 2026-12-01 复盘：当时为了查 2 秒卡顿关掉了模组 ChunkSleep，后来实测场景里 0 个 → 纯空转。
            // 卡顿根因已定位（素材扫描 + TypeByName），这里恢复原状，不再动模组的优化器组件。
            // SetModOptimizers(false);
            ReplayLog.Info("replay: 进入回放模式");
        }

        public static void Exit()
        {
            Active = false;
            FreeWalk = false;
            try { var cs1 = ConsoleScript.instance; if (cs1 != null) cs1.noClip = false; } catch { }
            try { Cursor.lockState = CursorLockMode.None; Cursor.visible = true; } catch { }

            // 回放时我们把 PlayerCamera.body 换成了假身；退出后假身不再跟着玩家，
            // 如果不换回去，正常游玩时相机就会"不跟随"（跳跃时最明显）。
            try
            {
                var cam = PlayerCamera.main;
                var lp = ScavPlayer.LocalPlayer;
                if (cam != null && lp != null && lp.body != null && cam.body != lp.body)
                {
                    cam.body = lp.body;
                    ReplayLog.Info("replay: 相机已交还给本地玩家身体 #" + lp.body.GetInstanceID());
                }
            }
            catch { }

            // 回放里可能改过的全局状态：时间缩放 / 暂停（输入屏蔽由 Active 自动失效）
            try { if (Time.timeScale == 0f) Time.timeScale = 1f; } catch { }

            try
            {
                if (ReplayPlugin.ManualGCNoCollect || ReplayPlugin.ManualGCInReplay)
                {
                    UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Enabled;
                    System.GC.Collect();
                    ReplayLog.Info("replay: GC 恢复 Enabled 并回收一次");
                }
            }
            catch { }
            ReplayRenderBlank.Restore();
            ReplayCulling.RestoreAll();
            ReplayLoopProbe.Uninstall();
            ApplyScriptBlacklist(true);
            SetModOptimizers(true);
            try
            {
                if (ReplayPlugin.ManualGCInReplay)
                {
                    UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Enabled;
                    System.GC.Collect();
                }
            }
            catch { }
            ReplayLog.Info("replay: 退出回放模式");
        }

        public static void Tick()
        {
            if (!Active) return;
            _tkT0 = Time.realtimeSinceStartup;
            for (int i = 0; i < _tkGrp.Length; i++) _tkGrp[i] = 0f;

            // 引导消息没到之前不动任何标志，保证客户端的生成流程和正常联机一致
            if (!ReplayPlugin.NoWorldGenForce && ReplayPump.BootstrapDone) MirrorClientWaitFlags();
            if (ReplayPump.BootstrapDone) LogClientWaitState();
            TryBindPov();
            LogRandomDivergence();
            TkMark(0);   // 等待标志 + 等待状态日志
            if (!ReplayPlugin.NoWorldGenForce) WatchWorldGen();
            TickBloomRefresh();   // 地形加载完成后切一次泛光，刷新光照颜色
            DiagClimbables();     // 诊断：补跑后攀爬类实体有没有生成
            if (_climbReapplyAt > 0f && Time.unscaledTime >= _climbReapplyAt)
            {
                _climbReapplyAt = 0f;
                ReplayPump.ReapplyClimbablesForCurrentBiome();   // 补跑摆完后再按录像校正一次绳子（按当前层）
            }
            HideLoadingOverlay();
            KeepCheatsOn();
            TkMark(1);   // 生成看门狗 / 遮罩 / 作弊
            ReplaySpectator.Tick();
            CamModeDiag();
            TickShellAnchor();
            CleanNamelessPlayers();
            KillDuplicateShellsTick();
            TkMark(2);   // 相机 / 假身 / 全场景清理
            TickAmbient();
            SuppressLocalEarthquakes();
            TickObjectRegistration();
            TryPlaceWorldEntities();
            EnsureBackgroundWalls();
            TkMark(3);   // 环境光 / 地震 / 对象注册
            if (ReplayPump.IsActive) ReplayLightsApply.DiagScene();
            TickScheduledDump();
            KeepShellAlive();
            if (!ReplayPlugin.NoWorldGenForce) ApplyWorldState();
            EnsureParallaxBackgrounds();
            CalibrateBiomeArt();
            TkMark(4);   // 灯诊断 / 世界状态 / 背景

            if (!ReplayPlugin.SkipPeriodicTicks && Time.unscaledTime >= _inputLogAt)
            {
                _inputLogAt = Time.unscaledTime + 2f;
                try
                {
                    var cam = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                    var loc = ScavPlayer.LocalPlayer != null ? ScavPlayer.LocalPlayer.body : null;
                    var tgt = ReplaySpectator.Active ? ReplaySpectator.Current : null;
                    // 假身手里拿着什么：TraderScript.get_body() 实际返回的就是 PlayerCamera.body（我们的假身），
                    // 商人 MeetPlayer 里会检查 get_body().handSlot 的物品有没有 "gun" 标签 → hostility += 50。
                    string hand = "-";
                    try
                    {
                        if (cam != null)
                        {
                            var it = cam.GetItem(cam.handSlot);
                            if (it != null)
                            {
                                var st = it.Stats;
                                hand = it.gameObject.name
                                    + (st != null ? "[" + st.ToString() + (st.HasTag("gun") ? ",gun" : "") + "]" : "");
                            }
                            else hand = "空手";
                        }
                    }
                    catch { }
                    ReplayLog.Info("replay: 输入诊断 cam#" + (cam != null ? cam.GetInstanceID().ToString() : "-")
                        + " local#" + (loc != null ? loc.GetInstanceID().ToString() : "-")
                        + " 目标=" + (tgt != null ? tgt.name : "-")
                        + " 漫游=" + (FreeWalk ? "开" : "关") + " 手=" + hand);

                    // 目标模型的渲染状态：区分"渲染器被关"和"sprite 丢了"
                    if (tgt != null)
                    {
                        int tot = 0, on = 0, nul = 0;
                        foreach (var sr in tgt.GetComponentsInChildren<SpriteRenderer>(true))
                        {
                            if (sr == null) { continue; }
                            tot++;
                            if (sr.enabled) on++;
                            if (sr.sprite == null) nul++;
                        }
                        int lightOn = 0;
                        foreach (var l in tgt.GetComponentsInChildren<UnityEngine.Rendering.Universal.Light2D>(true))
                            if (l != null && l.enabled && l.intensity > 0.001f) lightOn++;
                        ReplayLog.Info("replay: 目标渲染 目标=" + tgt.name + "#" + tgt.GetInstanceID()
                            + " 渲染器=" + tot + " 开=" + on + " 空sprite=" + nul + " 灯亮=" + lightOn
                            + " standing=" + (tgt.standing ? 1 : 0) + " alive=" + (tgt.alive ? 1 : 0)
                            + " conscious=" + (tgt.conscious ? 1 : 0) + " ct=" + tgt.charType);

                        // 目标活着且站着，却有人把 sprite 渲染器关了 → 恢复它们。
                        // 不猜"谁关的"：先把模型救回来，日志里的"已恢复 N 个"就是证据。
                        if (!ReplayPlugin.SkipPeriodicTicks && tgt.alive && tgt.standing && Time.unscaledTime >= _nextRenderRepair)
                        {
                            _nextRenderRepair = Time.unscaledTime + 2f;
                            int fixedN = 0;
                            foreach (var sr in tgt.GetComponentsInChildren<SpriteRenderer>(true))
                            {
                                if (sr == null || sr.enabled || sr.sprite == null) continue;
                                try
                                {
                                    var lb = sr.GetComponentInParent<Limb>();
                                    if (lb != null && (lb.dismembered)) continue;   // 肢解部位是游戏故意关的
                                }
                                catch { }
                                sr.enabled = true;
                                fixedN++;
                            }
                            if (fixedN > 0)
                                ReplayLog.Info("replay: 目标渲染器被关闭 " + fixedN + " 个，已恢复");
                        }
                    }
                }
                catch { }
            }

            // 整段超过 50ms 就把分段打出来；正常帧不打。
            TkMark(5);   // 2 秒一次的输入/渲染诊断
            float tkTotal = 0f;
            for (int i = 0; i < _tkGrp.Length; i++) tkTotal += _tkGrp[i];
            if (tkTotal > 50f)
            {
                ReplayLog.Warn("ticksec:"
                    + " wait=" + _tkGrp[0].ToString("0.0")
                    + " gen=" + _tkGrp[1].ToString("0.0")
                    + " shell=" + _tkGrp[2].ToString("0.0")
                    + " amb=" + _tkGrp[3].ToString("0.0")
                    + " world=" + _tkGrp[4].ToString("0.0")
                    + " diag2s=" + _tkGrp[5].ToString("0.0")
                    + " total=" + tkTotal.ToString("0.0"));
            }

            // 相机不再走 customLookPos：假身每帧贴到目标身上，原版 HandleCameraPosition 自己跟（见 TickShellAnchor）
        }
    }
}
