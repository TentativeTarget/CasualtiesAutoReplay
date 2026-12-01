# Casualties: Replay

A replay companion mod for **Casualties: Unknown** with **Casualties: Together**.
给 **Casualties: Unknown** 的多人 Mod **Casualties: Together** 做的战局回放插件。

We record the raw network stream from the **server's point of view** and feed it back into the **vanilla client pipeline** through a fake transport.
录制的是**服务器视角的完整网络消息流**，回放时用一个假传输层把这股流灌回**原版客户端管线**——

So there's no per-entity serialization to write, and the game doesn't need to be deterministic.
所以不用给任何实体写序列化，也不要求游戏具备确定性。

| | |
|---|---|
| Game / 游戏 | Casualties: Unknown 1.0.2 |
| Needs / 依赖 | BepInEx 5.4.23.5 · Casualties: Together **v5.5.5** · CUCoreLib 1.1 |
| Replay format / 录像格式 | `.ctrp` v7.7 |
| Version / 当前版本 | 0.3.0-e5362d4 |

> ⚠️ **Heads up: because of how this thing works, replay is never flagged as cheating.**
> If the replay you're watching never used a console command (or you watch the part before it), those actions still count toward achievements. Care about your save? Use a command first, or watch on a throwaway save.
>
> ⚠️ **警告：由于插件的实现方式，回放过程中不会被判定为作弊。**
> 如果看的录像里没用过指令（或看的是用指令之前那段），那些操作照样会计进成就。在意存档的话，先用指令再回放，或者拿个随便的存档看。

Version matching is strict: the mod version is baked into the replay header, and mismatched files get rejected instead of playing back as garbage.
兼容性是**硬校验**的：录像头里记了模组版本，对不上的文件会被明确拒绝，而不是放进去播出一堆错位的东西。

---

## 1. What you get / 都有啥

### Recording / 录制
- **Omniscient recording** — turn it on (it's automatic on a host/dedicated server) and it captures entity state, broadcast messages and the whole map.
  **全知录制**——主机/专用服务器上自动开录：实体状态、广播消息、全图地形，一次不落（大概？）。
- **Fake client injection** — messages that only go to "other clients" get recorded too, so hosting a lobby no longer means missing angles.
  **假客户端注入**——只发给「其他客户端」的消息也能录到，开房玩的时候不会缺视角。
- **Local event capture** — attacks, attack FX, muzzle flashes, debris, tracers, recoil, ragdoll poses, dialogue, SFX, music.
  **本地事件补录**——攻击、攻击特效、枪口火焰、碎屑、弹道、后坐、布娃娃姿态、台词、音效、音乐。

### Playback / 回放
- **Fake transport** — messages are fed back in the original timing, so terrain, entities, items and traders all line up.
  **假传输层**——消息按录制时的时序灌回原版管线，地形/实体/物品/商人全部一致。
- **State channels** — light color/intensity, crystal tinting (only the ones that actually matter), wall decorations, trader state, worldgen events, climbables (ropes/vines).
  **状态通道**——灯光颜色/强度、水晶染色（目前只染了有效果的水晶）、背景墙装饰、商人状态、生成事件、攀爬实体（绳/藤蔓）。
- **Seeking** — jump anywhere; it reloads the scene and fast-forwards from a keyframe (not exactly silent, but close).
  **跳转**——任意位置 seek（场景重载 + 关键帧（并不）静默的快进）。
- **Camera** — follow / spectator / free roam, and you can bind it to the recorded player's view.
  **相机**——跟随 / 观战 / 自由漫游，可绑定录像玩家视角。
- **Zoom** — mouse wheel or L2/R2, 0.2×–4.0× with smoothing. Range, speed and curve live in the settings card.
  **视角缩放**——滚轮或手柄扳机 L2/R2，默认 0.2×（拉近）–4.0×（拉远），带平滑；范围/速度/曲线在设置卡片里调。

### UI / 界面
- **F8 Lightbox** — a wall of cards: layer art, character portrait, length, player name/species, seed. Double-click to load.
  **F8 光箱**——录像卡片列表：层原画、角色立绘、时长、玩家名/种族、种子，双击载入。
- **F9 Editor** — timeline, keyframe ticks, drag to seek, markers, speed, clip in/out points.
  **F9 剪辑器**——时间线、关键帧刻度、拖拽跳转、标记点、倍速、片段打点。
- **Record panel** — recording state, start/stop.
  **录制面板**——录制状态、开始/停止。

### Clips / 片段
- Set in/out points and export a clip that *may or may not* carry its bootstrap pack. It works sometimes and is still experimental — keep the full replay if the footage matters.
  打入点/出点，导出**不一定包含引导包**的片段。功能不一定可用且仍属实验，重要素材建议保留原始整场录像。

---

## 2. Installing / 装一下

1. Casualties: Unknown 1.0.2 + BepInEx 5.4.23.5.
   游戏本体 1.0.2 + BepInEx 5.4.23.5。
2. Casualties: Together **5.5.5** and its dependency `CUCoreLib.dll`.
   Casualties: Together **5.5.5** 及其依赖 `CUCoreLib.dll`。
3. Drop this plugin in the same folder:
   把本插件放进 Together 目录：

```
BepInEx/plugins/Together/
├── CasualtiesReplay.dll
└── replay_ui/                 # optional art (layer art, portraits, button sprites)
                               # 可选素材（层原画、角色图、按钮图）
```

No `replay_ui/`? It still runs — cards just fall back to in-game textures.
`replay_ui/` 缺失也能跑，只是卡片背景改用游戏内贴图。

Layer art and portraits are game assets, so they're not in the repo. The plugin caches them from the game's memory, so after you've loaded into a world once, everything's there — no external tools needed.
层原画和角色立绘是游戏资源，仓库不包含；插件会**自动从游戏内存缓存**，进过一次世界就齐了，不需要外部工具。

Replays live in `%LocalAppData%Low\Orsoniks\CasualtiesUnknown\mp_replays\` (`*.ctrp`).
录像目录：`%LocalAppData%Low\Orsoniks\CasualtiesUnknown\mp_replays\`（`*.ctrp`）。

---

## 3. Keys / 按键

Only a handful of keys are taken by default. Everything else is a button in a panel, or you can bind it yourself in **Settings → Input** (works immediately).
默认只占下面这几个键，其余都在面板里点或自己绑（**设置 → 输入**，改完即时生效）：

| Key / 键 | What it does / 作用 |
|---|---|
| **F5** | Start/stop recording (host only) <br> 开始 / 停止录制（仅主机或专用服务器） |
| **F8** | Lightbox <br> 光箱（录像列表） |
| **F9** | Editor / overlay toggle <br> 剪辑器 / 覆盖层开关 |
| **F4** | Follow ↔ free roam (`Shift+F4` = the old free camera, kept as a backup) <br> 跟随 ↔ 自由漫游（`Shift+F4` = 旧自由相机，应急） |
| **Wheel / 滚轮** | Zoom <br> 视角缩放 |

Everything else is unbound by default and lives in the editor: play/pause, speed (0.25×–8×), ±10s, next spectator target, free roam, clip in/out, zoom reset.
其余操作默认都无键，剪辑器里都有按钮：播放/暂停、倍速（0.25×–8×）、±10 秒、观战切目标、自由漫游、打点/导出、缩放归位。

`F6`/`F7` don't take keys anymore — clip in/out moved to buttons in the record panel.
`F6`/`F7` 已经不占键了（片段打点改由录制面板的「入点/出点」按钮）。

### Gamepad / 手柄

I use a DualSense, wired, straight over HID.
我用的 DualSense，直连 HID。

| Key / 键 | What it does / 作用 |
|---|---|
| **L2 / R2** | Zoom (real linear triggers — the harder you press, the faster it goes) <br> 缩放（线性扳机：按多深就有多快） |
| **Left stick / 左摇杆** | Free-roam movement (curved; full push = top speed) <br> 自由漫游移动（带曲线，推到底 = 速度上限） |
| ○ | Editor toggle — **always ours**, the game can't take it <br> 开关剪辑器（**永远归插件**，游戏抢不走） |
| × / □ / △ | Pause / lightbox / record panel (only while a panel is open) <br> 暂停继续 / 光箱 / 录制面板（面板开着时才拦） |
| Share | Zoom back to 1.0 <br> 缩放归位 1.0 |
| Options | Free roam on/off <br> 自由漫游开关 |
| L1 / R1 | Nothing (no longer a zoom key) <br> 空（不再兼做缩放） |

With panels closed, everything except ○ goes straight to the game, so your character still plays normally.
面板关着时，除 ○ 以外全部按键都输出给游戏，角色照常操作。

> ⚠️ For the pad to work you **must turn off Steam Input for this game**. If it's on, Steam grabs the HID device and the triggers/stick read nothing (the `HID 枚举到的设备：` log line will be empty).
> ⚠️ 想让手柄生效，**Steam 里这个游戏的「输入转换」必须关掉**——开着时 Steam 会独占 HID，扳机和摇杆都读不到（日志里 `HID 枚举到的设备：` 后面会是空的）。

---

## 4. Building / 编译

You need **.NET SDK 8** (the SDK alone — no Visual Studio).
前置：**.NET SDK 8**（只需 SDK，不需要 VS）。

```powershell
# Game dir resolution: -p:GameDir → CU_GAME_DIR env → Steam default
# 游戏目录解析顺序：-p:GameDir → 环境变量 CU_GAME_DIR → Steam 默认路径
dotnet build CasualtiesReplay.csproj -c Release

# Or point it somewhere / 或者指定路径：
dotnet build CasualtiesReplay.csproj -c Release -p:GameDir="D:\Games\Casualties Unknown"
```

The DLL is copied to `$(GameDir)/BepInEx/plugins/Together/` automatically.
产物自动复制到 `$(GameDir)/BepInEx/plugins/Together/`。

**No NuGet required** — BepInEx, 0Harmony, CasualtiesMP, LiteEntitySystem, LiteNetLib, K4os.LZ4 and the Unity modules are all plain file references into your game folder.
**不依赖 NuGet 联网**：BepInEx、0Harmony、CasualtiesMP、LiteEntitySystem、LiteNetLib、K4os.LZ4、Unity 各模块全部是对游戏目录的文件引用。

---

## 5. Config / 配置

`BepInEx/config/casualties.together.replay.cfg`

| Section / 段 | Key / 项 | Default / 默认 | What it does / 说明 |
|---|---|---|---|
| Recording | `AutoRecordOnSession` | true | Auto-start recording when a host enters a world <br> 主机进世界自动开录 |
| Recording | `EnablePhantomPlayer` | true | Use a phantom player to receive entity state <br> 用幽灵玩家接收实体状态 |
| Recording | `InjectFakeClient` | true | Inject a fake client id to catch client-only messages <br> 注入假客户端 id，录到只发给别人的消息 |
| Recording | `FakeClientId` | 250 | Fake client id (don't collide with real players) <br> 假客户端 id（不要和真实玩家冲突） |
| Recording | `CaptureAllEffects` | true | Also record spawned FX and every animation state (bigger files) <br> 连实例化特效与全部动画状态一起录（体积会涨） |
| Recording | `OutputDir` | empty | Replay folder; empty = persistentDataPath <br> 录像目录，空则用 persistentDataPath |
| Playback | `FreezeUntilTerrain` | true | Freeze the clock until terrain is laid down <br> 地形铺完之前冻结时钟 |
| Playback | `AllowVersionMismatch` | false | Play replays from a different mod version (not recommended) <br> 允许播放版本不符的录像（不建议） |
| Replay | `AutoSpectator` | true | Go into HUD-less spectator when a replay starts <br> 进入回放后自动开无 HUD 观战 |
| Replay | `BlockMoveInput` | false | Block movement input so you can't drive the recorded character <br> 屏蔽移动输入，防止操纵录像里的角色 |
| Replay | `ZoomEnabled` | true | Wheel / gamepad zoom <br> 滚轮 / 手柄缩放 |
| Replay | `ZoomMin` / `ZoomMax` | 0.2 / 4.0 | Max zoom-in / zoom-out <br> 拉近上限 / 拉远上限 |
| Replay | `ZoomTriggerRate` | 3.7 | Trigger zoom speed (multiplier per second at full press) <br> 扳机缩放速度（推到底时每秒的倍率） |
| Replay | `ZoomSmoothRate` | 8 | Zoom smoothing (higher = snappier) <br> 缩放平滑速率（越大越跟手） |
| Replay | `PadEnabled` | true | Gamepad support <br> 手柄支持 |
| Replay | `FreeWalkSpeed` | 50 | Free-roam top speed (left stick full push, world units/s) <br> 自由漫游速度上限（左摇杆推到底，世界单位/秒） |
| Replay | `MusicFallback` | false | Play a track when the replay has no music (off = strictly vanilla) <br> 录像里没音乐时补播一首（关=严格按原版） |
| Debug | `Diagnostics` | false | Probes and dumps (writes files — keep it off normally) <br> 诊断探针与 dump（会写文件，平时保持关闭） |
| Debug | `PatchDisable` | empty | Comma-separated patch names to skip (diagnostics) <br> 逗号分隔的补丁名，跳过安装（诊断用） |

Zoom range/speed/curve and free-roam speed/curve also have sliders under the **Casualties: Replay** group in the game settings — drag, done, no file editing needed.
缩放范围/扳机速度/曲线、漫游速度/曲线这几项，在游戏设置的「**Casualties: Replay**」分组里都有滑条，拖动即生效并写回 cfg，不用改文件。

---

## 6. Known issues / 已知问题

- **Clip export** is still experimental — don't make it your only copy.
  **片段导出**仍属实验，不建议作为唯一保存手段。
- **Music** is only partly captured (background tracks, threat themes, achievement stingers); a few scenes may end up quiet.
  **音乐**只记录了部分（背景曲、威胁主题、成就音效序列），少数场景可能安静。
- The format moves with versions (currently 7.7) — old replays need the matching build.
  录像格式随版本前进（当前 7.7），老录像需用对应版本播放。

---

## 7. Versions / 版本

| Plugin / 插件 | Casualties: Together | Format / 录像格式 |
|---|---|---|
| 0.3.0 | 5.5.5 | 7.7 |
| 0.2.2 | 5.5.2 | 7.3 |
| 0.2.1 | 5.5.2 | 7.2 |
| 0.2.0 | 5.5.2 | 7.1 |

0.2.0–0.2.2 all ran on Together 5.5.2; CUCoreLib 1.1 has been required since 5.5.2.
（0.2.0–0.2.2 都跑在 Together 5.5.2 上；CUCoreLib 1.1 是 Together 5.5.2 起就要求的依赖。）

---

## 8. Docs / 文档

- [docs/STATUS.md](docs/STATUS.md) — progress, verified findings, open issues / 进度、已验证结论、已知问题
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — how recording and playback work / 录制回放原理
- [docs/FORMAT.md](docs/FORMAT.md) — the `.ctrp` binary format / `.ctrp` 二进制格式
- [docs/PITFALLS.md](docs/PITFALLS.md) — **every hole we fell into** (read this first if you want to hack on it) / **踩过的坑**（想改这个 Mod 的话先读）

---

## 9. Fine print / 声明

A personal mod. No compatibility promises. Replays only contain in-game data — no account info.
个人使用的 Mod，未做兼容性保证。录像只包含游戏内数据，不含任何账号信息。
