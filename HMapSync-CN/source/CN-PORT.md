# HMapSync-CN 移植说明

基于 [Enceladeum/HMapSync](https://github.com/Enceladeum/HMapSync) 1.1.0.5（2026-11-20 浅克隆），适配国服客户端 2026.11.03。**开发中。** 上游许可证为 AGPL-3.0，本目录的修改同样以 AGPL-3.0 发布；分发构建结果时需要一并提供源码。

## 构建

- 保留 `Dalamud.NET.Sdk/15.0.0`，`Directory.Build.props` 把 `DALAMUD_HOME` 指向 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev`，引用国服 Dalamud。
- `dotnet build -c Release`，输出 `bin\Release\HMSync.dll`。
- 显示名是 HMapSync-CN，InternalName 与原版相同（`HMSync`），只能装一个；重载插件前先 `/hms stop`。

## 依赖

- MessagePack 固定为 2.5.303（修复 GHSA-qhrr-8q5h-9q3h）。该漏洞需要反序列化到 `object`；本插件现有 18 个协议类型未发现此类公开成员。
- 1.1.1.0（2026-11-22）起随包 2.5.303。

## 国服适配

- `QuestSpoofService.SigGetQuestSequence` 改为 `E8 ?? ?? ?? ?? 3A 43 06`（原特征码在国服第一处匹配到错误函数）。其余特征码已在国服 exe 中扫过。
- 地图分类改按 ContentType RowId 判断，房区名改从 PlaceName 读取（原代码按英文名，国服失效）。
- `HMSyncUI.cs` 界面与命令说明汉化；分类键保持英文，显示走 `CatLabel()`。场景名和任务名走 `SceneNames`；聊天提示（`chat.Print`）未翻译。
- 深层迷宫展开后的楼层组按副本（ContentFinderCondition）行号排序（1.1.4.1）。原来按地图 ID 排，天之御柱的 ID 不随层数递增（31-40 层是 782，排在 41-50 层的 773 之后）。
- `/hms load <id>` 支持直接输入地图编号。同名地图（如诗想空间 968 / 1166）在列表中显示“副本名 · 编号”。

## 新增功能（“地图控制”页 → 场地机关与区域）

| 功能 | 实现位置 | 说明 |
| --- | --- | --- |
| 场地机关 | `Services/MapEffectService.cs`、`ZoneLoadService.SetupInstanceContentForZone` | 只对 ContentLinkType==1、战斗类 IntendedUse 且有 ContentDirectorManagedSG 的副本创建 director；加载约 2 秒后自动套开场状态（同图重载也会）：已录制的流程用录制值；其余依次取明确命名的默认态、SGB 自动播放态、状态 4，不按名字里的 off/hide 猜 |
| 阶段预设 | `MapEffectService.FlowPresets` / `SgbFlowPresets`、`HMSyncConfig.MapPhasePresets` | 内置：光暗未来、欧米茄、妖星乱舞、巴哈、神兵、龙诗、亚历山大、M11/M11S；可自存机关 + 天气 + 节日 + 隐藏图层 |
| 过场场景变体 | `MapEffectService.GetStageSceneKey`、`ZoneLoadService.CreateSceneDetour` | 替身加载匹配不到场景过滤表时游戏会叠加全部变体，改为选保留场景物体最多的一套；已有 `StageHideStates` 手调的场景保持原样 |
| 区域跳转 | `MapEffectService.GetZoneAreas` | 读 planmap/planevent 的 `LVD_*` 图层（深层迷宫终点、Boss 区等） |
| 环境天气 | `MapEffectService.GetZoneWeathers` | 解析 `.lvb` → `.envb` 的 ENVS 表，原生写入 |
| 布局版本 | `MapEffectService.GetLayoutKeys`、插件 `LoadWithLayoutKey` | 原始解析 LGB 图层集键；同图时先经旅馆 177 再冷加载；名称按图层名推断（阶段 vN）；只列 `.lvb` 过滤表里存在的键；过场场景按自身地图列出 |
| 节日装饰 | `MapEffectService.Get/SetFestivals`、`Services/FestivalNames.cs` | 名称表由 Hyperborea festivals.yaml 生成 |
| 场景图层 | `MapEffectService.GetSceneLayers`、`ZoneLoadService.ApplyIdSet` | 显示路径补上 SharedGroup 子物体恢复；每次加载清空全部逐帧隐藏；重新显示时恢复碰撞 |
| 穿墙速度 | `NoclipService.SpeedMultiplier` | 1–6 倍；仅在已加载虚拟地图且封包拦截开启时生效。飞行、穿墙、浮空地板（原“地毯”）本身是上游功能 |
| 中文场景名 | `scene-names.zh.json`、`Services/SceneNames.cs` | 209 个场景名、719 个任务名。两服客户端按 RowId 对照；场景名里 112 个是官方译名，69 个按官方术语手译，28 个由前两者派生。搜索中英文都可用，同步协议仍传英文名 |
| 切歌延迟 | `MapSettingsService.PlayBgm` | 切歌前设自定义淡入淡出 100ms |

## 界面用词（2026-12-01，1.1.4.0）

- 统一改了一批生硬或不准确的选项名：“地毯”→“浮空地板”、“无 - 环境音”→“无天气”、“切换环境灯光”→“熄灭场景灯光”、“加载副本时启用场地机关”→“启用副本机关”、“加载后隐藏机关物体”→“进图时隐藏机关”等；分类名对齐国服官方叫法（迷宫挑战、讨伐歼灭战）；过场场景按“重生/苍穹/…”分组，不再显示 ARR、HW 等代码；修正“苍天”→“苍穹”。
- 场景内物体名（`Services/ObjectNames.cs` + 词表 `object-names.zh.json`）：机关槽位、机关状态、场景图层、区域跳转原本显示开发用名（`sgbg_n4g8_a1_gmc12`、`floor_def_a`、`n4gw_phs01_lig`、`LVD_boss3_room_m`），现在按词表逐词翻译，例如“#28 地板 — 4：默认”、“阶段 1 灯光”、“Boss 3 房间 M”。规则：去掉地图代码（`n4gw`）；词后数字转成编号（`wall01` → 墙 1）；状态名末尾的 `_a` 显示为“（动画）”；槽位按状态名里最常出现的物体命名，状态里不再重复这个词；单字母只在同一槽位成套出现时才当方位（n/s/e/w）或左右（l/r）；词表里没有的词保持原样，一个词都认不出就显示原名。原名保留：槽位和状态在悬停提示里，场景图层以灰字跟在后面，图层筛选中英文都能搜。图层和槽位的分类也写在词表里（`layerGroups`、`slotGroups`，按顺序取第一个命中的分类）：图层依次看季节活动、名称里的阶段、八成以上物体的类型、名称里的词，都没命中归“其他”；野外、主城和住宅区地图的 `p1` 是地块编号，不算阶段。多关键词匹配和副本俗称在 `Services/SearchText.cs`；俗称按地图 ID 对照，和客户端语言无关，出新零式或绝本时在那里补一行。
- 离线覆盖率（国服 2026.11.03 客户端全部地图）：机关状态 22194 个中约 7% 保持原名，场景图层 10697 个中约 25%，区域 2856 个中约 11%；剩下的多是无法确认含义的缩写（如 `m_i01_non`、`wflor01`），不猜。

## 柔雾玫瑰皮肤与拍照收藏夹（未发版，2026-12-06）

- 皮肤：`HMSyncUI.PushWindowTheme` 返回 `ThemeScope`（`IDisposable`），主窗口和 6 个独立小窗口都在 `Begin` 前 `using`，`End` 后按推入数量弹出。`HMSyncConfig.UseVelvetRoseTheme` 关闭时只推原版标题栏强调色。主窗口仍把 `TabActive` 设为透明来去掉系统分割线，Tab 栏底部只有自绘的 1.5px 主色线。
- 卡片面板：柔雾玫瑰模式下 `BeginPanel` 对窗口 draw list 做 `ChannelsSplit(2)`，`EndPanel` 在背景通道补卡片底和描边。现有调用点都不嵌套；误嵌套时内层不再拆分，不会留下未合并的通道。收藏卡片自己拆分通道，不放在 `BeginPanel` 里。
- 主色迁移：`MigrateVelvetRoseDefault` 只执行一次，把旧默认金色（容差 0.02）或空值改成 `#F080A8`，用户自选的颜色不动。
- 收藏数据：`Services/PhotoBookmarkModels.cs`（`PhotoBookmark`、`PhotoBookmarkCaptureRequest`，以及从 `HMSyncConfig.cs` 移来的 `MapPhaseEffect` / `MapPhaseFestival`，类名和命名空间不变）；纯逻辑在 `Services/PhotoBookmarkCodec.cs`，测试项目直接链接这两个文件。
- 分享码 `HMS1:` + Base64(GZip(JSON))。解码前限 128000 字符、解压后限 512000 字节、每个码最多 500 条；逐条清洗，丢弃无地图又无舞台的条目，坐标含 NaN / Infinity 或不足 3 位时清空并关闭机位还原，时间夹紧到 0-23 / 0-59。导入按（名称、地图 ID、舞台、布局版本）去重，新条目重新分配 Id。
- 抓取（`HMSyncPlugin.CapturePhotoBookmark`）：舞台 Key 与 `CutsceneStageService.Stage.Key` 同格式（`bg` 或 `bg#布景行`）；真实地图上的布景（TT 非 0 的过场条目）按 地图 + 布景行 反查。嫁接来源、BGM 和时间冻结只在房主实况（`MapApplyLive`）下读 config，避免读到上一次会话留下的值。机关与图层只在已加载虚拟地图时保存。
- 载入（`LoadPhotoBookmark` / `TickPendingBookmark` / `ApplyBookmarkSceneState`）：已在同一场景时直接还原；否则加载后等 90 帧，再等加载后的 Reassert（会重写天气、BGM、NPC 隐藏）和开场机关状态落地后才还原。经旅馆 177 中转换布局版本时不算到达。等待加载最多 600 帧，整个流程最多 3600 帧。天气按收藏时的写入方式路由，原生写入但天气不在当前天气库时改走自动路由；天气、时间、氛围最后只广播一次，显式天气按原值透传。朝向在传送保持的 12 帧里一并保持。
- 未在游戏内实测：皮肤各窗口的观感、卡片通道拆分与表格/弹窗的组合、跨场景载入的等待时机、过场舞台与布局版本收藏的还原、分享码在聊天框粘贴后的导入。

## 来源

- 第三方许可全文见 `THIRD_PARTY_NOTICES.md`。
- 机关槽位 / SGB 状态名解析、节日、剧情进度思路：[Hyperborea](https://github.com/kawaii/Hyperborea)（BSD-3-Clause，© kawaii & NightmareXIV），源文件头已保留声明。
- 绝本各阶段的天气与机关状态：[AnoMech](https://github.com/anomek/AnoMech) 的实战回放数据。

## 实测状态（2026-11-20）

- 已验证：国服加载地图；光暗未来通关花海；至福乐土（1073）布局版本切换。
- 2026-11-22 离线核对：心跳、发包、交互、飞行四个特征码在国服 exe 中均唯一；/say 放行默认关闭，未在国服重新学习前不会放行该包。
- 未验证：中文场景名显示、穿墙调速、布局切换的中途取消、欧米茄、妖星乱舞、M11S 流程，亚历山大分阶段图层隐藏，龙诗阶段天气，切歌淡入淡出，换图释放隐藏记录。
- 2026-11-22 缺地板 / 叠模修复（随 1.1.2.0 发布，尚未在游戏内实测）：开场状态误关静止态场景（离线扫描 327 个槽位、73 个副本，修后为 0）；亚历山大分阶段图层隐藏此前未写入预设、从未生效；隐藏记录跨图残留；同图重载不重套开场状态；7 个过场场景叠加多套变体；布局下拉框在 204 张地图列出无效键。
- 2026-11-25 Brio 家具修复（随 1.1.2.0 发布，国际服实测通过）：加载地图后的家具隐藏扫描会把所有 `bgcommon/hou/` 模型当成原地房屋漏出来的家具，Brio 在 GPose 里生成的家具道具因此一出现就被藏掉。现在 GPose 期间只维持进 GPose 前已藏的物体（`ZoneLoadService.deDrawnRoots`）。已知缺口：加载后约 1 秒内就进 GPose，原地家具可能露出。
- 2026-11-25 国际服实机：同一构建在国际服（Dalamud 15.0.4.1）加载、全部钩子初始化、加载 1238、`/hms stop` 均正常；25 个特征码两服匹配数一致。
- 1.1.3.0（2026-11-25）：“启用副本机关”（原名“加载副本时启用场地机关”）改为默认开启，并对已有配置一次性开启（`HMSyncConfig.MigrateMapEffectsDefault`）。之前新配置默认关闭，导致不套开场状态、机关全部按默认显示。
- 仍未解决：龙诗等靠天气或服务器切换的多阶段场地可能叠加，缺少各阶段对应关系，不猜测，需进游戏取证。
- 多人同步：官方中继需要封测密钥，计划自建中继，未实现。
