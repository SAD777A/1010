# HDM-CN

基于上游 [HDM](https://github.com/Enceladeum/HDM)（作者 The Enceladeum，上游 `1.0.9.1`）的国服适配修改版：客户端本地幻化任意怪物 / Boss / 剧情 NPC / 坐骑外观、生成可操控的布景傀儡与动作演出，并可与 **HMapSync-CN** 无缝联动同步。

## 安装

在 Dalamud 的自定义插件仓库中添加以下地址，搜索 **「HDM-CN」** 安装，输入 `/hdm` 打开窗口（`/hdm bar` 开关悬浮控制条）：

```text
https://raw.githubusercontent.com/SAD777A/1010/main/pluginmaster.json
```

## 使用前须知

- 与原版 HDM 的内部名相同（`HDM`），请勿与原版 HDM 同时启用；已装原版请先卸载（保留配置）再安装本仓库版本。
- 人形 NPC（`c0000`）外观依赖 **Glamourer** 套用；在傀儡上套用个人模组与部分跨体型通用姿势依赖 **Penumbra**；怪物 / 亚人（绝大多数 Boss 如绝亚活水、正义号、巡航驱逐者、亚历山大本体、完美亚历山大）无需额外依赖，装上即可直接生成。
- 支持中英双语检索（例如搜 `完美亚历山大` 或 `Perfect Alexander`、搜 `有生命活水` 或 `Living Liquid` 均可直接命中）。
- 配套 **HMapSync-CN** 使用时，房间内可同步变身、傀儡位置、动作、定格与强调色。

## 更新记录

- **1.0.9.2**（2026-12-09）：
  - 同步上游 `1.0.9.1`：修复跨体型重定向的姿势有时没有交给 Penumbra 的问题（例如“保持倒地”失效）。现在每次都能正常加载。
  - 上游这次也用了 `1.0.9.1`，与国服版重名，所以国服版顺延为 `1.0.9.2`。
- **1.0.9.1**（2026-12-07）：
  - 基于上游 `1.0.9.0` 重构国服移植：引入 `mob-name-pairs.csv` 修复旧版 `1.0.3` 约 1200 个 `BNpcBase ↔ NameId` 错配导致的人形 NPC 名称与外观不一致问题；补齐舞台标签页、悬浮控制条、Boss 技能名、手持道具、全种族姿势适配与傀儡个人模组。
  - 国服数据与双语检索：怪物/别名/剧情 NPC/坐骑/动作/职业技能与唯一映射的怪物特技自动使用国服中文名，保留英文原名供中英双语搜索与离线地点索引匹配；修复国服 `ContentType.Name` 导致的副本分类错位。
  - 全界面简体中文汉化，内置与 **HMapSync-CN** 一致的实心「柔雾玫瑰（Velvet Rose）」黑粉皮肤（含主窗口与悬浮控制条，可在设置中切回原版，并支持与 HMapSync 同步强调色）。

## 源码与许可

安装包对应的完整源码在 [source](source)，许可全文见 [LICENSE](LICENSE)（AGPL-3.0），国服移植细节见 [CN-PORT.md](source/CN-PORT.md)。

需要 .NET 10 SDK 和国服 Dalamud 开发文件：

```powershell
cd source
dotnet build HDM.csproj -c Release
```

- HDM-CN 是 [HDM](https://github.com/Enceladeum/HDM)（作者 The Enceladeum，AGPL-3.0）的修改版，与原作者无关，国服适配相关问题请不要反馈给上游。
