# HDM 国服移植说明（HDM-CN 1.1.0.0）

基于上游 HDM 1.0.9.1（The Enceladeum，提交 85492fb），适配国服客户端。插件显示名为 `HDM-CN`，`InternalName` 仍为 `HDM`，所以配置文件沿用原版；请勿与原版 HDM 同时启用。

## 许可证与源码

上游许可证为 AGPL-3.0，本修改版同样以 AGPL-3.0 发布。完整源码随包发布在同一仓库：<https://github.com/SAD777A/1010/tree/main/HDM-CN>。分发构建结果时需要一并提供对应源码。

## 构建

- `Directory.Build.props` 与 HMapSync-CN 相同，把 `DALAMUD_HOME` 指向 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev`，引用国服 Dalamud / FFXIVClientStructs / Lumina。
- `dotnet build -c Release`，输出 `bin\Release\HDM.dll`。

## 1.1.0.0 技能目标与中文名

- 手持道具名中文化：新增 `Data/props-cn.csv`（`Name,NameCn`），为 `props.csv` 的 684 个英文道具名提供人工译名。这些是过场专用的 w9xxx 模型，名字来自 Anamnesis，游戏表里没有对应条目（Item 表按模型只能对上 16 个，且一个模型对应多种食物），所以只能人工翻译。
- `PoseLibrary.cs`：`HandProp.Name` 为显示名（中文，缺译名时为英文），新增 `HandProp.En` 保存英文原名；`PropOverrides`、`AutoPropRules` 仍按英文名查找，不受影响。道具列表按中文拼音排序；按 NPC 统计得到的自动道具直接沿用已加载的道具。
- `MainWindow.cs`：“手持”下拉的搜索同时匹配中文名和英文原名，悬停显示英文原名。手持选择按模型保存（`prop:Set,Base,Variant`），旧配置不受影响。
- 专有名词已按国服客户端表核对（Item / BNpcName / ENpcResident，与国际服英文表按行号对照）：人物和地名用官方译名，灵魂水晶用游戏内物品名“××之证”。国服表里查不到的少数名字（阿谢姆、帕修塔洛特、丢达拉丰、艾默洛罗斯等无影之石，图普西玛蒂、凯洛斯、八尺琼勾玉等）仍是常见译名。
- 姿势名中文化：新增 `Data/pose-names-cn.csv`（`Stem,NameCn`），为 999 个未精选事件姿势中的 998 个提供人工译名（`aettch` 含义不明，保留英文）。情感动作表只能对上其中 8 个，所以同样是人工翻译。
- `PoseLibrary.cs`：`LibEntry` 新增 `En`，保存由键名生成的英文原名；英文名按原逻辑单独去重（含 “(2)” 后缀），与 1.0.9.x 的英文名一致。
- 技能目标：HMapSync 虚拟地图中，本机生成的傀儡可设为可选中的敌对目标，用来施放需要目标的技能（`SpawnService` 的 `SetSkillTarget` / `UpdateSkillTargets`）。只在 HMapSync-CN 的封包过滤生效时可用（IPC `HMSync.IsServerIsolated`），隔离结束立即撤销；不计算伤害。“+ 生成”新增“木人”按钮，生成的木人默认开启。队友端暂不同步技能目标。
- `Plugin.cs`：隐藏傀儡头顶的内部名字（“Hdm Aa”）和图标，对象本身的名字不变（Glamourer 靠它识别傀儡）。
- “绘制层脱落”警告附带角色状态（含 `ModelCharaId_2`），用于排查生成后仍是玩家模型的问题。
- 主窗口标题由 `HDM v…` 改为 `HDM-CN v…`，与插件名一致；窗口 ID `###HDMMain` 不变，窗口位置和大小沿用。
- `MainWindow.cs`：姿势搜索同时匹配中文名和英文原名；`/hdm play <名字>` 宏也接受英文原名，旧宏不受影响；悬停提示第一行显示英文原名。

## 1.0.9.2 同步上游

- 合并上游 1.0.9.1（`85492fb`，refitted poses load every time）：缓存命中时，跨体型重定向（refit）这一步可能比借用动画的交接先完成；它当时看不到交换表，就直接退出，于是重定向生成的姿势全都没交给 Penumbra（例如“保持倒地”失效）。现在两次交接共用同一张交换表，先后顺序不再有影响；交接和进度提示也各自用 try/catch 包住了。
- 上游这次也把版本号定为 1.0.9.1，与国服版重名，所以国服版顺延为 1.0.9.2。

## 1.0.9.1 移植内容

### 中文数据与双语检索

- `MobIndex.cs`：新增 `localName` 参数，`Plugin.cs` 传入 `nid => npc.ResolveBNpcName(nid)`。先按 `mob-name-pairs.csv` 选定主 NameId，再取客户端语言（国服为中文）的名字；英文原名保存在 `MobRow.OriginalName`。别名行同样处理。
- 目录、舞台的“外观 / 生成”选择器、`/hdm apply|spawn <名称>` 都同时匹配中文名和英文原名。
- 离线英文数据（副本词干表、GamerEscape 补充表）改用 `MobRow.EnglishName` 匹配，避免名字中文化后出现地点丢失。
- `ContentIndex.cs`：国服 `ContentType.Name` 是中文，内容分类改为按 ContentType RowId 判断（映射与 HMapSync-CN 一致）；资料片和分类显示中文名。
- `TimelineIndex.cs`：构造时扫描一次客户端 `Action` 表，为技能动作建立 ActionTimeline id → 本地技能名的映射，只在名字唯一时使用：
  - 专属骨骼特技（`mon_sp/mNNNN/...`）：按 `AnimationEnd` 唯一命中，其次按 `ActionTimelineHit` 唯一命中。
  - `common-skill-names.csv` 的职业施法动作：仅限职业技能，按 `AnimationEnd` 唯一命中，其次按 `AnimationStart → ActionCastTimeline` 唯一命中；`_loop` 行显示为“技能名（循环）”。
  - 跨怪物共用的 `mon_sp/[SKL_ID]/...` 模板行（`boss-skill-names.csv`）不做替换，仍显示英文 Boss 技能名，避免张冠李戴。
  - 被替换的行在 `TimelineRow.OriginalName` 中保留英文名，用于悬停提示、搜索和旧宏兼容。情感动作沿用 Emote 表本身的中文名。
- `PoseLibrary.cs`：分组显示名中文化（内部键不变，见 `DisplayGroupName`），“Level” 改为“等级”，受伤 / 说话手势 / 登场退场的精选姿势名中文化。
- `UniversalPoses.cs`：提示与状态文本、种族名中文化。

### c0000 人形 NPC 外观与名称对不上

- 原因：旧移植（1.0.3）在 `mob-name-pairs.csv` 修正 NameId 之前，就按 `mob-model-index.csv` 里的 NameId 取中文名。一个 BaseId 有多个 NameId 时，中文名对应的是另一个 NPC，约 1.2k 行出现 BaseId 与名称错配，所以“名字看到的是 A，生成出来的是 B”。
- 1.0.9.1 改为先确定主 NameId，再本地化，名称与外观的 BaseId 一致。
- 审计结论：`NpcSource.Battle / Event / Mount` 在 EventNpcIndex → MobRow → MainWindow.ApplyGuise / 舞台 / HdmIpc（含 `RowForAtom` 的 id 区间推断）→ HumanGuise → NpcData / GuiseService 的整条调用链上传递一致，没有发现使用无 Source 重载读错表（BNpcBase / ENpcBase）的情况，因此没有改动这部分代码。

### 全界面汉化

- `MainWindow.cs`、`MainWindow.Stage.cs`、`MainWindow.PuppetBar.cs`、`HmUi.cs`、`Plugin.cs` 的界面与聊天回执中文化；标签页为“目录 / 舞台 / 设置”。
- 筛选条和配置的内部键（`All`、`Monster`、`Demihuman`、`Human`、`World` 等）不变，只改显示名。
- 斜杠命令（`/hdm`、`/hguise`、`/hdmt`）和所有 IPC 标签（`HDM.*`、`HMS.*`、`Glamourer.*`、`Penumbra.*`、`Moniker.*`、`HOutfits.*`）保持原样。
- 开发用的 `/hdm ipc` 调试命令保持英文输出。

### 柔雾玫瑰皮肤

- 配色和圆角与 HMapSync-CN 的柔雾玫瑰皮肤一致：暗莓底色、玫瑰粉强调色，面板为实色卡片加玫瑰描边。
- 主窗口在 `PreDraw` / `PostDraw` 中成对推入和弹出主题，弹出数量取自推入时的记录，不会因中途切换皮肤而失衡；傀儡浮动栏在 `Begin` 之前推入、`End` 之后弹出。
- 设置页：“柔雾玫瑰皮肤”开关、强调色选择器、“重置为柔雾玫瑰”、“与 HMapSync 同步强调色”。关闭皮肤后恢复上游原样式。
- 默认强调色改为柔雾玫瑰（0.941, 0.502, 0.659）。旧配置仍是上游金色默认值的，首次加载时一次性迁移（`VelvetRoseAccentMigrated`）；自定义过颜色的保持不变。

## 已知问题与限制

- 跨怪物共用的模板 Boss 技能名仍为英文。上游重新生成 `props.csv` 后新增的道具、游戏更新后新增的事件姿势，在补上译名前显示英文。
- 姿势和道具译名按键名或英文名人工翻译，个别动作可能与实际画面不完全对应。
- 人形 NPC 的外观靠 Glamourer 套用，生成后要等 Glamourer 准备好才会变样。
- “操控时隐藏自己”开启后操控傀儡，自己的角色会消失，按 Esc 或“解除操控”恢复。
