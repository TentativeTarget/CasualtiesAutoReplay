using System;
using System.IO;
using UnityEngine;

namespace Together.Replay
{
    /// <summary>
    /// UI 贴图加载：把 PNG 放到 BepInEx/plugins/Together/replay_ui/ 下即可覆盖默认外观。
    /// 支持：panel.png（面板底）、btn_start.png、btn_stop.png、btn_mark.png、
    ///       btn_play.png、btn_delete.png、dot_rec.png（录制指示点）
    /// </summary>
    internal static class ReplayUiAssets
    {
        public static Texture2D Panel, BtnBase, BtnStart, BtnStop, BtnMark, BtnPlay, BtnDelete, DotRec, DotIdle;
        public static Texture2D DotRecA, DotRecB;   // 录制指示灯两帧（闪烁）
        public static Texture2D IconIn, IconOut, IconSave, IconStandby;
        /// <summary>按钮底图边角像素（12x12 底图用 4）。</summary>
        public static float ButtonBorder = 2f;   // btn_base 的实际边角
        /// <summary>槽位按钮的边框粗细倍率（1 = 原始，2/3 = 细三分之一）。</summary>
        public static float SlotBorderScale = 2f / 3f;

        static bool _loaded;
        public static string Dir => Path.Combine(Path.GetDirectoryName(typeof(ReplayUiAssets).Assembly.Location), "replay_ui");

        /// <summary>热重载贴图（改图后不用重启游戏）。</summary>
        public static void Reload()
        {
            _loaded = false;
            Panel = BtnBase = BtnStart = BtnStop = BtnMark = BtnPlay = BtnDelete = DotRec = DotIdle = DotRecA = DotRecB = null;
            IconIn = IconOut = IconSave = IconStandby = null;
            EnsureLoaded();
            ReplayLog.Info("ui: 贴图已热重载");
        }

        // ---- 生态区背景（Resources 里现成的层的图） ----
        static readonly string[] BiomeSprites =
        {
            "wastelandBackground", "rockBackground", "sandBackground", "soilBackground",
            "iceBackground", "fungalBackground", "ventsBackground", "wwmrBackground",
            "grassBackground", "steelBackground",
        };
        static readonly System.Collections.Generic.Dictionary<int, Texture2D> _biomeArt =
            new System.Collections.Generic.Dictionary<int, Texture2D>();

        // ---- 加载界面（Generation）那套分层素材 ----
        static readonly System.Collections.Generic.Dictionary<string, Texture2D> _genArt =
            new System.Collections.Generic.Dictionary<string, Texture2D>();

        /// <summary>取一张 gen* 素材：先试 Resources，再用加载遮罩里抓到的缓存。</summary>
        static readonly System.Collections.Generic.Dictionary<int, Texture2D> _loadBanner =
            new System.Collections.Generic.Dictionary<int, Texture2D>();

        /// <summary>优先用你提供的加载图 load_N.png（按层号），没有则回退到 QoL 横幅。</summary>
        /// <summary>
        /// 层号 → 加载原画文件。写死映射，别再靠偏移猜：
        ///   depth 0（砾石荒原）复用 load_2（素材没有 load_1）；
        ///   depth d ≥ 1 → load_{d+1}（depth4 深林丛渊 = load_5）；
        ///   训练场 = load_12（教程结构那张）。
        /// </summary>
        public static string LoadArtName(int depth)
        {
            if (depth <= 0) return "load_2";
            return "load_" + (depth + 1);
        }

        public static Texture2D LoadBanner(int layer)
        {
            if (layer < 0) layer = 0;
            Texture2D cached;
            if (_loadBanner.TryGetValue(layer, out cached)) return cached;

            // 写死映射：depth0 → load_2（素材没有 load_1），depth d≥1 → load_{d+1}
            string[] candidates =
            {
                LoadArtName(layer),
                LoadArtName(layer + 1),
            };
            foreach (var key in candidates)
            {
                if (string.IsNullOrEmpty(key)) continue;
                var t = Load(key + ".png") ?? Load(key + ".jpg") ?? Load(key + ".webp");
                if (t == null) continue;
                t.filterMode = FilterMode.Bilinear;
                _loadBanner[layer] = t;
                ReplayLog.Info("art: 层 " + layer + " 用 " + key + " 已载入 " + t.width + "x" + t.height);
                return t;
            }
            ReplayLog.Info("art: 层 " + layer + " 没有可用原画");
            return null;
        }

        // ---- 开锁 minigame 的手（用户指定：用它当"能读到你的按键"的反馈，自带悬浮/按下两态）----
        static Sprite[] _handSprites;
        static bool _handTried;

        /// <summary>返回 [悬浮, 按下] 两张手部精灵；取不到返回 null。</summary>
        /// <summary>重置"手部精灵只找一次"的缓存：进设置页时调用，这样刚抓到的手图不用重启就能出现。</summary>
        public static void ResetHandCache()
        {
            _handTried = false;
            _handSprites = null;
        }

        public static Sprite[] MinigameHand()
        {
            if (_handSprites != null && _handSprites.Length > 0) return _handSprites;
            if (_handTried) return _handSprites;
            _handTried = true;
            try
            {
                // 0) 先看包里有没有（跑过一次开锁后会自动存进去）
                // 优先用"实际显示过"的那两张（handidle/handclick），旧的 hand_hover/hand_click 是取错下标的产物
                var h1 = Load("handidle.png") ?? Load("hand_hover.png");
                var h2 = Load("handclick.png") ?? Load("hand_click.png");
                if (h1 != null)
                {
                    _handSprites = new Sprite[] { MakeSprite("hand_idle", h1), h2 != null ? MakeSprite("hand_click", h2) : MakeSprite("hand_click", h1) };
                    ReplayLog.Info("ui: minigame 手部精灵来自 pak");
                    return _handSprites;
                }
                // 1) 最直接：prefab 里带 MinigameBase 的那份（手部精灵是它的序列化字段）
                var go = Resources.Load<GameObject>("Special/LockpickMinigame");
                Sprite[] arr = go != null ? ReadHand(go) : null;

                // 2) 扫 Special 下所有 prefab
                if (arr == null)
                {
                    var all = Resources.LoadAll<GameObject>("Special");
                    for (int i = 0; i < all.Length && arr == null; i++) arr = ReadHand(all[i]);
                }

                // 3) 扫内存里所有已加载组件（含 prefab 资源），找类型名是 MinigameBase 的
                if (arr == null)
                {
                    var comps = Resources.FindObjectsOfTypeAll<MonoBehaviour>();
                    int hits = 0;
                    for (int i = 0; i < comps.Length; i++)
                    {
                        var c = comps[i];
                        if (c == null) continue;
                        var t = c.GetType();
                        if (t.Name != "MinigameBase") continue;
                        hits++;
                        arr = ReadFields(c);
                        if (arr != null) break;
                    }
                    ReplayLog.Info("ui: 手部精灵第 3 路扫描：MinigameBase 组件 " + hits + " 个，prefab=" + (go != null ? "有" : "无"));
                }

                if (arr != null && arr.Length > 0)
                {
                    _handSprites = arr;
                    ReplayLog.Info("ui: minigame 手部精灵 " + arr.Length + " 张（" + arr[0].name + " …）");
                    return _handSprites;
                }

                // 4) 全失败：把候选精灵名打出来，方便下一步按名字挑
                ReplayLog.Info("ui: 没找到 minigame 手部精灵");
                try
                {
                    var sprites = Resources.FindObjectsOfTypeAll<Sprite>();
                    var sb = new System.Text.StringBuilder();
                    int n = 0;
                    for (int i = 0; i < sprites.Length && n < 24; i++)
                    {
                        var sp = sprites[i];
                        if (sp == null) continue;
                        string lo = (sp.name ?? "").ToLowerInvariant();
                        if (lo.IndexOf("hand") < 0 && lo.IndexOf("arm") < 0 && lo.IndexOf("pick") < 0) continue;
                        sb.Append(sp.name).Append(" | "); n++;
                    }
                    ReplayLog.Info("ui: 候选手部精灵 " + n + " 个：" + (n > 0 ? sb.ToString() : "（无）")
                        + "；内存精灵总数=" + sprites.Length);
                }
                catch { }
            }
            catch (Exception e) { ReplayLog.Warn("ui: 手部精灵加载失败 " + e.Message); }
            return _handSprites;
        }

        /// <summary>算一张精灵"指尖"的归一化锚点：取最上面一行不透明像素的 x 质心。</summary>
        public static bool SpriteAlphaTip(Sprite s, out float nx, out float ny)
        {
            nx = 0.5f; ny = 0.5f;
            try
            {
                if (s == null || s.texture == null) return false;
                var tex = s.texture;
                var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(tex, rt);
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var full = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false);
                full.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0);
                full.Apply();
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);

                var r = s.textureRect;
                int w = Mathf.Max(1, (int)r.width), h = Mathf.Max(1, (int)r.height);
                int x0 = Mathf.Clamp((int)r.x, 0, Mathf.Max(0, tex.width - w));
                int y0 = Mathf.Clamp((int)r.y, 0, Mathf.Max(0, tex.height - h));
                var px = full.GetPixels(x0, y0, w, h);
                UnityEngine.Object.Destroy(full);

                int topRow = -1;
                for (int y = h - 1; y >= 0 && topRow < 0; y--)
                    for (int x = 0; x < w; x++)
                        if (px[y * w + x].a > 0.25f) { topRow = y; break; }
                if (topRow < 0) return false;

                // 取顶部 3 行里不透明像素的 x 质心，抗锯齿/毛边不会把锚点带偏
                float sum = 0f; int cnt = 0;
                for (int y = topRow; y >= Mathf.Max(0, topRow - 2); y--)
                    for (int x = 0; x < w; x++)
                        if (px[y * w + x].a > 0.25f) { sum += x; cnt++; }
                if (cnt == 0) return false;
                nx = Mathf.Clamp01((sum / cnt) / w);
                ny = Mathf.Clamp01((topRow + 0.5f) / h);
                return true;
            }
            catch { return false; }
        }

        /// <summary>按相对路径取一张散图/包内图并转成 Sprite（手部姿势用）。</summary>
        public static Sprite LoadPoseSprite(string relPath)
        {
            try
            {
                var tex = Load(relPath);
                if (tex == null) return null;
                var sp = MakeSprite(relPath, tex);
                if (sp != null)
                {
                    // 名字要还原成"姿势名"（handPointIdle2），HandPivotTable 按它查表；
                    // Sprite.Create 不带名字会让所有姿势都叫空串，锚点覆盖就永远不生效（2026-12-04 踩过）。
                    string baseName = Path.GetFileNameWithoutExtension(relPath);
                    int cut = baseName.IndexOf('_');
                    while (cut >= 0)
                    {
                        var head = baseName.Substring(0, cut);
                        if (head != "handpose" && head != "pool" && head != "normal" && head != "furless" && !int.TryParse(head, out _)) break;
                        baseName = baseName.Substring(cut + 1);
                        cut = baseName.IndexOf('_');
                    }
                    sp.name = baseName;
                }
                return sp;
            }
            catch { return null; }
        }

        static Sprite MakeSprite(string name, Texture2D tex)
        {
            try { return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f); }
            catch { return null; }
        }

        static Sprite _capIdle, _capClick;

        /// <summary>从"当前实际显示的那张"抓：idle=handClicking 为 false 时图上的精灵，click=按下时那张。
        /// 直接读 16 张表的下标会取错（首张是 handGraspIdle1alt），所以只认游戏自己贴上去的那张。</summary>
        public static void CaptureHandShown(Sprite cur, bool clicking, Sprite[] pool, Vector2 rtPivot = default(Vector2))
        {
            try
            {
                if (cur == null) return;

                // 拿到当前这张的名字后，按名字在表里找"同一套的另一态"：
                // handGraspIdle2 ↔ handGraspClick2（大小写/后缀都对上才用），
                // 这样两态一定是同一套手型，不会 idle 用 alt 版、click 用普通版。
                var mate = FindMate(cur, pool, !clicking);
                Sprite idle = clicking ? mate : cur;
                Sprite click = clicking ? cur : mate;

                if (idle != null && idle != _capIdle)
                {
                    _capIdle = idle;
                    SaveSpritePng(idle, "handidle.png");
                }
                if (click != null && click != _capClick)
                {
                    _capClick = click;
                    SaveSpritePng(click, "handclick.png");
                }

                if (_capIdle != null && _capClick != null)
                {
                    _handSprites = new Sprite[] { _capIdle, _capClick };
                    ReplayLog.Info("ui: 手部精灵（同名配对）就绪：" + _capIdle.name + " / " + _capClick.name);

                    // 记下指尖锚点：**用 UI 的 RectTransform.pivot**（小游戏就是靠它把手贴到鼠标点上），
                    // 而不是 Sprite.pivot——后者是空图集里切出来的，跟放置位置无关。
                    try
                    {
                        float nx = rtPivot.x, ny = rtPivot.y;
                        bool valid = nx > 0.001f || ny > 0.001f;
                        if (!valid)
                        {
                            float pw = _capIdle.rect.width, ph = _capIdle.rect.height;
                            if (pw > 1f && ph > 1f) { nx = _capIdle.pivot.x / pw; ny = _capIdle.pivot.y / ph; }
                        }
                        ReplayLog.Info("ui: 手部精灵锚点 = (" + nx.ToString("0.000") + ", " + ny.ToString("0.000") + ")");
                        if (Mathf.Abs(nx - 0.5f) > 0.02f || Mathf.Abs(ny - 0.5f) > 0.02f)
                        {
                            ReplayPlugin.HandPivotX = Mathf.Clamp01(nx);
                            ReplayPlugin.HandPivotY = Mathf.Clamp01(ny);
                            try
                            {
                                if (ReplayPlugin.HandPivotXCfg != null) ReplayPlugin.HandPivotXCfg.Value = ReplayPlugin.HandPivotX;
                                if (ReplayPlugin.HandPivotYCfg != null) ReplayPlugin.HandPivotYCfg.Value = ReplayPlugin.HandPivotY;
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
                else if (_capIdle == null || _capClick == null)
                {
                    ReplayLog.Info("ui: 手部精灵只拿到一张（" + cur.name + "，配对=" + (mate != null ? mate.name : "无") + "）");
                }
            }
            catch { }
        }

        /// <summary>在 16 张表里找同一套的另一态：Idle ↔ Click 互换、其余字符完全一致。</summary>
        static Sprite FindMate(Sprite cur, Sprite[] pool, bool wantIdle)
        {
            if (cur == null || pool == null) return null;
            string nm = cur.name ?? "";
            string want = wantIdle ? nm.Replace("Click", "Idle") : nm.Replace("Idle", "Click");
            if (want == nm) return null;   // 名字里没有状态词，配不了
            for (int i = 0; i < pool.Length; i++)
            {
                var s = pool[i];
                if (s == null || s == cur) continue;
                if (string.Equals(s.name, want, StringComparison.Ordinal)) return s;
            }
            // 退一步：忽略大小写
            for (int i = 0; i < pool.Length; i++)
            {
                var s = pool[i];
                if (s == null || s == cur) continue;
                if (string.Equals(s.name, want, StringComparison.OrdinalIgnoreCase)) return s;
            }
            return null;
        }

        /// <summary>开锁小游戏跑起来后调用：把手部精灵抓住，并尽量存进 pak（下次不用再跑）。</summary>
        public static void CaptureHand(Component c)
        {
            try
            {
                if (c == null || (_handSprites != null && _handSprites.Length > 0)) return;
                var arr = ReadFields(c);
                if (arr == null || arr.Length == 0) return;
                _handSprites = arr;
                ReplayLog.Info("ui: 抓到 minigame 手部精灵 " + arr.Length + " 张（" + arr[0].name + "）");

                // 存包：只有可读贴图才存得下来，失败就算了（缓存仍在内存里）
                try
                {
                    SaveSpritePng(arr[0], "hand_hover.png");
                    SaveSpritePng(arr.Length > 1 ? arr[1] : arr[0], "hand_click.png");
                }
                catch { }
            }
            catch { }
        }

        static void SaveSpritePng(Sprite s, string name)
        {
            try
            {
                if (s == null || s.texture == null) return;
                if (ReplayArtPack.Has(name)) return;
                var png = s.texture.EncodeToPNG();
                if (png != null && png.Length > 0) { ReplayArtPack.Add(name, png); ReplayLog.Info("ui: 手部精灵已存入 pak：" + name); }
            }
            catch (Exception e) { ReplayLog.Warn("ui: 手部精灵存包失败 " + name + " " + e.Message); }
        }

        /// <summary>把整套手部精灵导出成散图（replay_ui/hand_dump），方便挑形态；按 sprite.rect 裁剪，不是整张图集。</summary>
        public static void DumpHandPool(Sprite[] pool, string tag)
        {
            if (pool == null || pool.Length == 0) return;
            try
            {
                string dir = System.IO.Path.Combine(Dir, "hand_dump");
                // 同时写一份进 pak：handpose_<tag>_<index>_<name>.png（打包后不再依赖散图）
                System.IO.Directory.CreateDirectory(dir);
                var idx = new System.Text.StringBuilder();
                idx.AppendLine("tag\tindex\tname\tw\th\tfile");
                for (int i = 0; i < pool.Length; i++)
                {
                    var sp = pool[i];
                    if (sp == null) continue;
                    string nm = (sp.name ?? "noname").Replace('/', '_').Replace('\\', '_').Replace(':', '_');
                    string file = System.IO.Path.Combine(dir, tag + "_" + i.ToString("00") + "_" + nm + ".png");
                    idx.AppendLine(tag + "\t" + i + "\t" + nm + "\t" + (int)sp.rect.width + "\t" + (int)sp.rect.height + "\t" + System.IO.Path.GetFileName(file));
                    if (System.IO.File.Exists(file)) continue;
                    var png = SpriteRegionPng(sp);
                    if (png != null && png.Length > 0)
                    {
                        System.IO.File.WriteAllBytes(file, png);
                        string pakName = "handpose_" + System.IO.Path.GetFileNameWithoutExtension(file) + ".png";
                        if (!ReplayArtPack.Has(pakName)) ReplayArtPack.Add(pakName, png);
                    }
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "index_" + tag + ".txt"), idx.ToString());
                ReplayLog.Info("ui: 手部精灵整套导出 → " + dir + "（" + tag + "，" + pool.Length + " 张）");
            }
            catch (Exception e) { ReplayLog.Warn("ui: 手部导出失败 " + e.Message); }
        }

        /// <summary>按 sprite.textureRect 裁出精灵区域（图集也能只导一张）。</summary>
        public static byte[] SpriteRegionPng(Sprite s)
        {
            try
            {
                if (s == null || s.texture == null) return null;
                var tex = s.texture;
                var r = s.textureRect;
                int w = Mathf.Max(1, (int)r.width), h = Mathf.Max(1, (int)r.height);
                int x = Mathf.Clamp((int)r.x, 0, Mathf.Max(0, tex.width - w));
                int y = Mathf.Clamp((int)r.y, 0, Mathf.Max(0, tex.height - h));

                // 先整张图拷到可读纹理（Blit 到 RT，能处理不可读图集）
                var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(tex, rt);
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                var full = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false);
                full.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0);
                full.Apply();
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);

                var part = new Texture2D(w, h, TextureFormat.RGBA32, false);
                part.SetPixels(full.GetPixels(x, y, w, h));
                part.Apply();
                var png = part.EncodeToPNG();
                UnityEngine.Object.Destroy(full);
                UnityEngine.Object.Destroy(part);
                return png;
            }
            catch (Exception e) { ReplayLog.Warn("ui: 精灵裁剪失败 " + e.Message); return null; }
        }

        static Sprite[] ReadFields(Component c)
        {
            try
            {
                var bfs = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var t = c.GetType();
                for (var ty = t; ty != null; ty = ty.BaseType)
                {
                    var f1 = ty.GetField("handSpritesFurless", bfs) ?? ty.GetField("handSprites", bfs);
                    var arr = f1 != null ? f1.GetValue(c) as Sprite[] : null;
                    if (arr != null && arr.Length > 0) return arr;
                }
            }
            catch { }
            return null;
        }


        static Sprite[] ReadHand(GameObject go)
        {
            try
            {
                var comps = go.GetComponentsInChildren<Component>(true);
                var bfs = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (c == null) continue;
                    var t = c.GetType();
                    if (t.Name != "MinigameBase") continue;
                    var arr = ReadFields(c);
                    if (arr != null && arr.Length > 0) return arr;
                }
            }
            catch { }
            return null;
        }

        /// <summary>训练场固定用 load_12（教程结构那张），取不到再退回 genground / 启动背景。</summary>
        static Texture2D _padArt;
        static bool _padTried;

        /// <summary>设置页用手柄示意图（replay_ui/Joystick_DS.png），没有就返回 null。</summary>
        public static Texture2D GamepadArt()
        {
            if (_padTried) return _padArt;
            _padTried = true;
            try
            {
                // 先查容器（replay_art.pak），再退散文件——和 Load() 同一套顺序，
                // 这样分发时只需要一个 pak，不会因为漏拷 png 整块面板消失。
                var tex = Load("Joystick_DS.png");
                if (tex != null)
                {
                    tex.name = "Joystick_DS";
                    _padArt = tex;
                    ReplayLog.Info("ui: 手柄示意图已加载 " + tex.width + "x" + tex.height);
                }
                else ReplayLog.Info("ui: 没有 Joystick_DS.png（pak 与散文件都没有，" + Dir + "）");
            }
            catch (Exception e) { ReplayLog.Warn("ui: 手柄示意图加载失败 " + e.Message); }
            return _padArt;
        }

        public static Texture2D TrainingArt()
        {
            var t = Load("load_12.png") ?? Load("load_12.jpg");
            if (t != null) return t;
            t = GenArt("genground");
            if (t != null) return t;
            return GenArt("genbacknew");
        }

        /// <summary>按物种名取加载界面角色图：Dune/Milky/Experiment…</summary>
        public static Texture2D SpeciesArt(string species)
        {
            if (string.IsNullOrEmpty(species)) return null;
            string s = species.ToLowerInvariant();
            bool alt = s.Contains("alt");   // 物种名带 alt 时用 alt 立绘
            string name = s.Contains("dune") ? (alt ? "gendunenewalt" : "gendunenew")
                        : s.Contains("milk") ? (alt ? "genmilknewalt" : "genmilknew")
                        : s.Contains("exp") ? (alt ? "genexpnewalt" : "genexpnew")
                        : null;
            if (name == null) return null;
            // 1) 你直接放的图：species_<name>.png
            var file = Load("species_" + name + ".png") ?? Load("species_" + name + ".webp");
            if (file != null) { file.filterMode = FilterMode.Bilinear; return file; }

            // 2) 运行时从加载界面抓到的
            var got = GenArt(name) ?? CaptureSpecies(name);
            if (got != null) return got;

            // 兜底：从场景里任意 gen* 图按名字找
            try
            {
                foreach (var img in Resources.FindObjectsOfTypeAll<UnityEngine.UI.Image>())
                {
                    if (img == null || img.sprite == null || img.sprite.texture == null) continue;
                    if (img.sprite.name == name) { CacheGenArt(name, img.sprite.texture); return img.sprite.texture; }
                }
            }
            catch { }

            if (!_speciesMissLogged)
            {
                _speciesMissLogged = true;
                ReplayLog.Warn("art: 取不到 " + name + "，已缓存 gen 素材: "
                    + string.Join(",", new System.Collections.Generic.List<string>(_genArt.Keys)));
            }
            return null;
        }

        static bool _speciesMissLogged;

        static Texture2D CaptureSpecies(string name)
        {
            try
            {
                foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    if (sp == null || sp.texture == null) continue;
                    if (sp.name == name) { CacheGenArt(name, sp.texture); return sp.texture; }
                }
            }
            catch { }
            return null;
        }

        public static Texture2D GenArt(string name)
        {
            Texture2D t;

            // 直接从 replay_ui 下的 gen_*.png 读（稳妥，不依赖加载界面是否出现过）
            t = Load("gen_" + name + ".png");
            if (t != null)
            {
                t.filterMode = FilterMode.Point;
                _genArt[name] = t;
                return t;
            }

            if (_genArt.TryGetValue(name, out t)) return t;
            try
            {
                var sp = Resources.Load<Sprite>(name);
                if (sp != null && sp.texture != null)
                {
                    _genArt[name] = sp.texture;
                    return sp.texture;
                }
            }
            catch { }
            return null;
        }

        internal static void CacheGenArt(string name, Texture2D tex)
        {
            if (string.IsNullOrEmpty(name) || tex == null) return;
            if (!_genArt.ContainsKey(name)) _genArt[name] = tex;
        }

        static float _nextGenScan;
        static bool _genScanDone;

        /// <summary>周期性扫描场景，抓加载界面那套 gen* 图（它们不在 Resources 里）。</summary>
        public static void TickGenArt()
        {
            // 先做落盘扫描：它不能被下面的 _genScanDone 挡住
            CacheArtToDisk();

            if (_genScanDone) return;
            if (Time.unscaledTime < _nextGenScan) return;
            _nextGenScan = Time.unscaledTime + 2f;

            try
            {
                var images = Resources.FindObjectsOfTypeAll<UnityEngine.UI.Image>();
                int found = 0;
                foreach (var img in images)
                {
                    if (img == null || img.sprite == null || img.sprite.texture == null) continue;
                    string n = img.gameObject.name;
                    // 任何 gen* 命名图都缓存下来（含角色 genexpnew/genmilknew/gendunenew）
                    string sn = img.sprite.name;
                    if (!string.IsNullOrEmpty(sn) && sn.StartsWith("gen")) { CacheGenArt(sn, img.sprite.texture); found++; }

                    else if (n == "GenPod") { CacheGenArt("genpodnew", img.sprite.texture); found++; }
                    else if (n == "GenSit") { CacheGenArt("genground", img.sprite.texture); found++; }
                    else if (n == "GenOver") { CacheGenArt("genover", img.sprite.texture); found++; }
                    else if (n == "Image" && img.sprite.name == "genairlines") { CacheGenArt("genairlines", img.sprite.texture); found++; }
                }

                if (_genArt.Count >= 4)
                {
                    _genScanDone = true;
                    ReplayLog.Info("art: 已缓存加载界面素材 " + _genArt.Count + " 张");
                }
            }
            catch { }
        }

        static bool _diskScanDone;

        /// <summary>把 Sprite 的矩形区域渲染出来存成 PNG（图集里的一小块）。</summary>
        static byte[] SpritePng(Sprite sp)
        {
            try
            {
                var tex = sp.texture;
                var rect = sp.textureRect;
                int w = Mathf.RoundToInt(rect.width);
                int h = Mathf.RoundToInt(rect.height);
                if (w <= 0 || h <= 0) return null;

                var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                var prev = RenderTexture.active;
                Graphics.Blit(tex, rt,
                    new Vector2(rect.width / tex.width, rect.height / tex.height),
                    new Vector2(rect.x / tex.width, rect.y / tex.height));
                RenderTexture.active = rt;

                var outTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                outTex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                outTex.Apply();

                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);

                var png = outTex.EncodeToPNG();
                UnityEngine.Object.Destroy(outTex);
                return png;
            }
            catch { return null; }
        }

        /// <summary>
        /// 把游戏内存里现成的层原画（worldgenN）和 gen* 贴图存成 png，
        /// 这样玩家不需要任何外部工具就能有卡片素材。
        /// </summary>
        static float _nextDiskScan;

        static void CacheArtToDisk()
        {
            if (_diskScanDone) return;
            // 这里原来是**每帧**两次 `Resources.FindObjectsOfTypeAll`（Texture2D + Sprite），
            // 而且完成判据看的是磁盘上的 load_N.png —— 但素材其实是写进 replay_art.pak 的，
            // 那些文件永远不会存在 → 判据永不成立 → 每帧全资源扫描 + 每秒几 MB 分配，
            // 这就是回放期“每 2 秒一次 ~130ms GC 停顿”的可疑来源（2026-12-01）。
            // 改成 5 秒扫一次，判据也改成查 pak。
            if (Time.unscaledTime < _nextDiskScan) return;
            _nextDiskScan = Time.unscaledTime + 5f;
            try
            {
                int saved = 0;

                // 1) 层原画：整张 Texture2D
                foreach (var tex in Resources.FindObjectsOfTypeAll<Texture2D>())
                {
                    if (tex == null) continue;
                    string n = tex.name;
                    if (string.IsNullOrEmpty(n)) continue;
                    if (!n.StartsWith("worldgen", StringComparison.OrdinalIgnoreCase)) continue;

                    string idx = n.Substring(8);
                    if (idx.Length == 0 || !int.TryParse(idx, out int layer)) continue;

                    string key = "load_" + layer + ".png";
                    if (ReplayArtPack.Has(key)) continue;

                    try
                    {
                        var png = tex.EncodeToPNG();
                        if (png != null && png.Length > 0) { ReplayArtPack.Add(key, png); saved++; }
                    }
                    catch { }
                }

                // 2) 角色/背景：必须按 Sprite 的矩形裁切（否则存的是整张图集）
                foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    if (sp == null || sp.texture == null) continue;
                    string n = sp.name;
                    if (string.IsNullOrEmpty(n) || !n.StartsWith("gen", StringComparison.OrdinalIgnoreCase)) continue;

                    string key = "gen_" + n + ".png";
                    if (ReplayArtPack.Has(key)) continue;

                    try
                    {
                        var png = SpritePng(sp);
                        if (png != null) { ReplayArtPack.Add(key, png); saved++; }
                    }
                    catch { }
                }

                if (saved > 0) ReplayLog.Info("art: 已从游戏内存缓存 " + saved + " 张素材到 replay_ui");

                // 只有"该有的都齐了"才停。注意：素材进的是 replay_art.pak，
                // 磁盘上并没有 load_N.png（旧判据 `File.Exists` 永远为假 → 扫描永不停止）。
                int have = 0;
                for (int L = 2; L <= 12; L++)
                    if (ReplayArtPack.Has("load_" + L + ".png")) have++;
                if (have >= 11)
                {
                    _diskScanDone = true;
                    ReplayLog.Info("art: 层原画已全部缓存（11 层），停止扫描");
                }
            }
            catch { }
        }

        /// <summary>用游戏里实际背景图校准"层号→贴图"的映射。</summary>
        public static void NoteBiomeArt(int biome, Texture2D tex)
        {
            if (tex == null || biome < 0) return;
            if (_biomeArt.ContainsKey(biome)) return;
            _biomeArt[biome] = tex;
            ReplayLog.Info("art: 校准 层 " + biome + " -> " + tex.name + " " + tex.width + "x" + tex.height);
        }

        // ---- 加载界面大图（用作卡片背景） ----
        public static Texture2D LoadingArt;
        static bool _loadingArtTried;

        /// <summary>在加载遮罩还活着的时候，从里面挑一张最大的图存下来。</summary>
        public static void CaptureLoadingArt(Transform root)
        {
            if (root == null) return;
            try
            {
                Texture2D best = null;
                int bestArea = 0;
                foreach (var img in root.GetComponentsInChildren<UnityEngine.UI.Image>(true))
                {
                    if (img == null || img.sprite == null || img.sprite.texture == null) continue;
                    var tex = img.sprite.texture;
                    int area = tex.width * tex.height;
                    if (area <= bestArea) continue;
                    best = tex; bestArea = area;
                }
                // 先把遮罩里所有图片的资源名打出来（用来定位加载界面那套图）
                try
                {
                    foreach (var img in root.GetComponentsInChildren<UnityEngine.UI.Image>(true))
                    {
                        if (img == null) continue;
                        var sp = img.sprite;
                        if (sp != null && sp.texture != null) CacheGenArt(sp.name, sp.texture);
                        ReplayLog.Info("art: image '" + img.gameObject.name + "' sprite="
                            + (sp != null ? sp.name : "null")
                            + (sp != null && sp.texture != null ? (" tex=" + sp.texture.name + " " + sp.texture.width + "x" + sp.texture.height) : ""));
                    }
                }
                catch { }

                if (best == null) { ReplayLog.Warn("art: 加载遮罩里没找到图片"); return; }

                LoadingArt = best;
                ReplayLog.Info("art: 已截取加载背景 " + best.width + "x" + best.height);

                // 存一份到磁盘，下次直接复用
                try
                {
                    var png = best.EncodeToPNG();
                    var path = Path.Combine(Dir, "loading_art.png");
                    Directory.CreateDirectory(Dir);
                    File.WriteAllBytes(path, png);
                    ReplayLog.Info("art: 已保存 " + path + " (" + (png.Length / 1024) + "KB)");
                }
                catch (Exception e) { ReplayLog.Warn("art: 保存失败 " + e.Message); }
            }
            catch (Exception e) { ReplayLog.Warn("art: 截取失败 " + e.Message); }
        }


        // ---- 从游戏里直接借图（存档卡片底） ----
        static bool _cardTried;


        /// <summary>游戏自带字体（unifont 覆盖中英文）</summary>
        public static Font GameFont;
        /// <summary>细体（次要信息用）</summary>
        public static Font GameFontThin;

        static void LoadGameFont()
        {
            // 直接拿 MP mod 自己的像素字体（CoopModAssets.gamefont）
            try
            {
                var t2 = System.Type.GetType("Together.CoopModAssets, CasualtiesMP") ?? HarmonyLib.AccessTools.TypeByName("Together.CoopModAssets");
                var fld = t2?.GetField("gamefont", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
                                                  | System.Reflection.BindingFlags.NonPublic);
                var f = fld?.GetValue(null) as Font;

                // 细体（RetroGaming_100）优先用于次要信息
                try
                {
                    var assetsField = t2.GetField("assets", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    var dict = assetsField?.GetValue(null) as System.Collections.IDictionary;
                    if (dict != null)
                    {
                        foreach (System.Collections.DictionaryEntry e in dict)
                        {
                            string key = e.Key as string;
                            if (key == null) continue;
                            if (key.IndexOf("retrogaming_100", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            var thin = e.Value as Font;
                            if (thin != null)
                            {
                                GameFontThin = thin;
                                ReplayLog.Info("font: 细体 " + thin.name);
                                break;
                            }
                        }
                    }
                }
                catch (Exception e2) { ReplayLog.Warn("font: 取细体失败 " + e2.Message); }

                if (f != null)
                {
                    GameFont = f;
                    ReplayLog.Info("font: 使用 MP mod 字体 " + f.name);
                    return;
                }
                ReplayLog.Warn("font: 没拿到 CoopModAssets.gamefont");
            }
            catch (Exception e) { ReplayLog.Warn("font: 取 mod 字体失败 " + e.Message); }
            return;
            // 1) 直接按名字
            string[] names = { "unifont-17.0.04", "RetroGamingFIXED", "PerfectDOSVGA437" };
            foreach (var n in names)
            {
                try
                {
                    var f = Resources.Load<Font>(n);
                    if (f != null) { GameFont = f; ReplayLog.Info("font: 使用游戏字体 " + n); return; }
                }
                catch { }
            }

            // 2) 枚举所有已加载/资源中的字体
            try
            {
                var all = Resources.LoadAll<Font>("");
                var sb = new System.Text.StringBuilder();
                Font best = null;
                foreach (var f in all)
                {
                    if (f == null) continue;
                    if (sb.Length > 0) sb.Append(",");
                    sb.Append(f.name);
                    if (best == null && f.name.ToLower().Contains("unifont")) best = f;
                }
                ReplayLog.Info("font: 可用字体 = " + (sb.Length > 0 ? sb.ToString() : "(无)"));
                if (best != null) { GameFont = best; ReplayLog.Info("font: 使用 " + best.name); return; }
            }
            catch (Exception e) { ReplayLog.Warn("font: 枚举失败 " + e.Message); }

            // 2.5) 随包 unifont（AssetBundle，不装系统字体）
            try
            {
                var bundlePath = System.IO.Path.Combine(Dir, "unifont.bundle");
                if (System.IO.File.Exists(bundlePath))
                {
                    var ab = AssetBundle.LoadFromMemory(System.IO.File.ReadAllBytes(bundlePath));
                    if (ab != null)
                    {
                        var fonts = ab.LoadAllAssets<Font>();
                        if (fonts != null && fonts.Length > 0)
                        {
                            GameFont = fonts[0];
                            ReplayLog.Info("font: 使用随包 unifont.bundle（" + GameFont.name + "）");
                            return;
                        }
                        ReplayLog.Warn("font: bundle 里没有 Font");
                    }
                    else ReplayLog.Warn("font: bundle 加载失败");
                }
            }
            catch (Exception e) { ReplayLog.Warn("font: bundle 读取失败 " + e.Message); }

            // 3) 系统字体（优先像素/点阵风且含中文的）
            try
            {
                string[] os = { "Unifont", "SimSun", "NSimSun", "Fixedsys", "Microsoft YaHei", "MS Gothic" };
                var installed = Font.GetOSInstalledFontNames();
                var hit = new System.Text.StringBuilder();
                foreach (var cand in os)
                {
                    foreach (var name in installed)
                    {
                        if (name == null || name.IndexOf(cand, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (hit.Length > 0) hit.Append(",");
                        hit.Append(name);
                    }
                }
                ReplayLog.Info("font: 系统候选中匹配 = " + (hit.Length > 0 ? hit.ToString() : "(无)"));

                foreach (var cand in os)
                {
                    foreach (var name in installed)
                    {
                        if (name == null || name.IndexOf(cand, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var f = Font.CreateDynamicFontFromOSFont(name, 32);
                        if (f != null) { GameFont = f; ReplayLog.Info("font: 使用系统字体 " + name); return; }
                    }
                }
            }
            catch (Exception e) { ReplayLog.Warn("font: 系统字体枚举失败 " + e.Message); }

            ReplayLog.Warn("font: 没找到游戏字体，用默认");
        }

        static bool _fontTried;

        /// <summary>启动后尝试一次字体安装（避免在 OnGUI 里做系统调用）。</summary>
        static float _fontNextTry;

        public static void TickFont()
        {
            // 5.5.5 起模组的资源包是懒加载的：插件启动时 CoopModAssets.gamefont 还是 null。
            // 没拿到就每秒重试一次（最多 30 秒），拿到就停。
            if (GameFont != null) return;
            if (Time.unscaledTime < _fontNextTry) return;
            _fontNextTry = Time.unscaledTime + 1f;
            try
            {
                EnsureLoaded();
                if (GameFont == null) LoadGameFont();
            }
            catch (Exception e) { ReplayLog.Warn("font: TickFont 失败 " + e.Message); }
        }

        static Font CreateOs(string name)
        {
            try
            {
                foreach (var n in Font.GetOSInstalledFontNames())
                    if (n != null && n.Equals(name, StringComparison.OrdinalIgnoreCase))
                        return Font.CreateDynamicFontFromOSFont(n, 32);
            }
            catch { }
            return null;
        }

        /// <summary>把 replay_ui/hand_dump 里的散图并入 pak（名为 handpose_&lt;文件名&gt;.png），之后不再依赖散文件。</summary>
        public static void MigrateHandDump()
        {
            try
            {
                string dir = Path.Combine(Dir, "hand_dump");
                if (!Directory.Exists(dir)) return;
                int added = 0;
                foreach (var fp in Directory.GetFiles(dir, "*.png"))
                {
                    string baseName = Path.GetFileNameWithoutExtension(fp);
                    string pakName = "handpose_" + baseName + ".png";
                    if (ReplayArtPack.Has(pakName)) continue;
                    var bytes = File.ReadAllBytes(fp);
                    if (bytes == null || bytes.Length == 0) continue;
                    ReplayArtPack.Add(pakName, bytes);
                    added++;
                }
                if (added > 0) ReplayLog.Info("art: hand_dump 已并入 pak " + added + " 张");
            }
            catch (Exception e) { ReplayLog.Warn("art: hand_dump 并入失败 " + e.Message); }
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                MigrateHandDump();
                Panel = Load("panel.png");
                BtnBase = Load("btn_base.png") ?? Load("recBG.png");
                if (BtnBase != null && BtnBase.width > 0) ButtonBorder = Mathf.Max(1f, Mathf.Round(BtnBase.width / 6f));   // 12px 底图 -> 2px
                BtnStart = Load("btn_start.png");
                BtnStop = Load("btn_stop.png");
                BtnMark = Load("btn_mark.png");
                BtnPlay = Load("btn_play.png");
                BtnDelete = Load("btn_delete.png");
                DotRec = Load("dot_rec.png");
                DotIdle = Load("dot_idle.png");
                IconIn = Load("icon_in.png") ?? Load("in.png");
                IconOut = Load("icon_out.png") ?? Load("out.png");
                IconSave = Load("icon_save.png") ?? Load("saveIns.png");
                IconStandby = Load("icon_standby.png") ?? Load("stdby.png");
                DotRecA = Load("dot_rec_a.png") ?? Load("onairA.png");
                DotRecB = Load("dot_rec_b.png") ?? Load("onairB.png");
                MigrateLooseArt();
                LoadGameFont();
                if (Panel != null || BtnStart != null)
                    ReplayLog.Info("ui: 已加载自定义贴图 (" + Dir + ")");
            }
            catch (Exception e) { ReplayLog.Warn("ui: 贴图加载失败 " + e.Message); }
        }

        static Texture2D Load(string name)
        {
            try
            {
                // 1) 容器（加密的单文件包）
                var packed = ReplayArtPack.Get(name);
                if (packed != null)
                {
                    var t1 = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    if (t1.LoadImage(packed))
                    {
                        t1.filterMode = FilterMode.Point;
                        t1.wrapMode = TextureWrapMode.Clamp;
                        return t1;
                    }
                }

                // 2) 散文件（玩家手动放的覆盖图）
                var p = Path.Combine(Dir, name);
                if (!File.Exists(p)) return null;
                var bytes = File.ReadAllBytes(p);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!tex.LoadImage(bytes)) return null;
                tex.filterMode = FilterMode.Point;   // 像素风
                tex.wrapMode = TextureWrapMode.Clamp;
                return tex;
            }
            catch { return null; }
        }

        /// <summary>把已经存在的散图迁进容器，然后删掉散图（只做一次）。</summary>
        static void MigrateLooseArt()
        {
            try
            {
                if (!Directory.Exists(Dir)) return;
                // 所有散图都收进容器（图标 icon_*、按钮 btn_*、红灯 dot_rec_* 也算），
                // 这样只需分发一个 replay_art.pak，不会再出现"漏拷几个 png"的情况。
                foreach (var f in Directory.GetFiles(Dir, "*.png"))
                {
                    string bn = Path.GetFileName(f);
                    if (bn.StartsWith("icon_") || bn.StartsWith("btn_") || bn.StartsWith("dot_")
                        || bn.StartsWith("gen_") || bn.StartsWith("load_") || bn == "recBG.png"
                        || bn == "onairA.png" || bn == "onairB.png" || bn == "stdby.png"
                        || bn == "in.png" || bn == "out.png" || bn == "saveIns.png"
                        || bn == "Joystick_DS.png")
                    {
                        var bytes = File.ReadAllBytes(f);
                        ReplayArtPack.Add(bn, bytes);
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch { }
        }
    }
}