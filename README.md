# 自嗨产物

作者：**1010**

## 安装

在 Dalamud（卫月）的「自定义插件库」中添加以下地址即可安装或更新：

```text
https://raw.githubusercontent.com/SAD777A/1010/main/pluginmaster.json
```

## 插件列表

| 插件 | 适用范围 | 命令 | 简介 | 说明 |
| --- | --- | --- | --- | --- |
| **HuntSpawner** | 国服 / 国际服（API 15） | `/hsp` | 狩猎 S 怪（S 级恶名精英）自动触发插件。支持排点踩点、舍弃、采集、钓鱼、击杀计数、制作、自爆、坠落、运输陆行鸟、理符自动接取；支持跨服、精简小窗、持续待命、自定义触发阈值及 Server酱等外部通知。 | [详情](HuntSpawner/README.md) |
| **本地改名 LocalName** | 国服 / 国际服（API 15） | `/localname` | 纯本地修改自己、其他玩家与 NPC 的名字、称号、区服、部队显示，支持多种颜色特效、文字动画、PVE/PVP 场景头顶模板、好友分享码与 SyncName 云同步挂点。 | [详情](LocalName/README.md) |
| **SyncName** | 仅国服（API 15，测试版） | `/syncname` | LocalName 独立伴生云同步插件。支持亲友配对与 SyncShell 群组，同屏自动同步改名、称号、特效、挂件及自定义图片（需配合 LocalName 0.6.2.0+）。 | [详情](SyncName/README.md) |
| **本地改名 LocalName（API16）** | 国际服测试分支（API 16） | `/localname` | 仅适配卫月 API 16 的 LocalName 独立版，首次启动自动导入原有设置。 | [详情](LocalNameAPI16/README.md) |
| **HMapSync-CN** | 国服为主（API 15，开发中） | `/hms` | 基于 HMapSync 修改的本地场景探索与拍照工具，支持自由加载全游戏地图与过场场景，提供中文场景名、拍照收藏夹与分享码、天气 / 灯光 / 副本机关控制。不能与原版同时启用。 | [详情](HMapSync-CN/README.md) |
| **HDM-CN** | 仅国服（API 15） | `/hdm` | 基于 HDM 修改的国服适配版：支持自由幻化怪物 / Boss / 人形 NPC 外观、生成可操控傀儡与通用姿势演出，可与 HMapSync-CN 联机同步（AGPL-3.0）。不能与原版同时启用。 | [详情](HDM-CN/README.md) |
| **B怪猎手 MarkHunter** | 仅国服（API 15） | `/markhunter` | 自动刷 B 级恶名精英，支持「刷数量」和「刷种类」两种成就模式，沿刷新点飞行巡逻并落地开怪（需搭配 vnavmesh 与战斗循环插件）。 | [详情](MarkHunter/README.md) |
| **ReplaySanitizer（ARR 录像脱敏）** | 国服 / 国际服（API 15） | `/rsan` | A Realm Recorded 8 人高难录像（`.dat`）纯离线隐私脱敏工具。支持自动探测双服录像目录、只读隐私体检、三档脱敏与批量脱敏、同职业编号与 8 色分色、fail-closed 全文件回扫（MIT 开源）。 | [详情](ReplaySanitizer/README.md) · [源码](https://github.com/SAD777A/ReplaySanitizer) |
| **PrismStage（便携摄影棚）** | 国服 / 国际服（API 15） | `/prismstage` `/pstage` | 零 Penumbra / 外部 Mod 依赖的便携虚拟摄影棚。在任意地图与 GPose 一键生成纯色绿幕 / 白棚 / 黑棚或本地图片 / 全景图幕布（立方体 / 球体 / 平面 / 弧幕 / 无影墙），支持多图层、布景预设、独立地面、透明 PNG、H.264 MP4 视频（实验）、亮度压 Bloom、原生保留技能特效及 `InWater (4)` 半透明 Mod 兼容层（GPL-3.0 开源）。 | [详情](PrismStage/README.md) · [源码](https://github.com/SAD777A/PrismStage) |

## 其他

- **Chrysalism 模块源**：[`ChrysalismModules.json`](https://raw.githubusercontent.com/SAD777A/1010/main/ChrysalismModules.json)（内置 LocalName 模块版，启用前请先停用独立版）
- **PromeRotation 职业包**：[`1010/1010.json`](https://raw.githubusercontent.com/SAD777A/1010/main/1010/1010.json)（RDM / VPR）

## 赞助

如果觉得这些小工具好用，欢迎投喂支持：

- 爱发电：<https://afdian.com/a/sad1010>
