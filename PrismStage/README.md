# PrismStage

FFXIV 便携虚拟摄影棚插件（零 Penumbra / 外部 Mod 依赖，国服 / 国际服双服通用，Dalamud API 15）。

- **开源源码与详细文档**：<https://github.com/SAD777A/PrismStage>（GPL-3.0）
- **命令**：`/prismstage` 或 `/pstage`（支持 `on` / `off` / `toggle` / `restore` / `undo` / `template green`，输入 `/pstage help` 查看全部）


## 实机效果对比

| 开启前（任意实景地图） | 开启后（原地一键展开 PrismStage 纯色棚） |
| :---: | :---: |
| ![VFX 特效开启前](https://raw.githubusercontent.com/SAD777A/PrismStage/main/docs/images/showcase-vfx-before.jpg) | ![VFX 特效开启后](https://raw.githubusercontent.com/SAD777A/PrismStage/main/docs/images/showcase-vfx-after.jpg) |
| ![半透明 Mod 开启前](https://raw.githubusercontent.com/SAD777A/PrismStage/main/docs/images/showcase-rift-before.jpg) | ![半透明 Mod 开启后](https://raw.githubusercontent.com/SAD777A/PrismStage/main/docs/images/showcase-rift-after.jpg) |

> 上图展示 `BaseLower (3)` 完整保留脚底魔法阵与悬浮星环特效；下图展示 `InWater (4)` 同时保留半透明材质 Mod（次元裂缝、尾毛、光环与羽毛）。
## 功能简介

1. **任意地图 & GPose 一键出棚**：通过内存合成原生 AVFX 3D 网格，无需切进专门地图，原地即可拉出纯色摄影棚，支持大世界 ↔ GPose 无缝衔接与 `Scroll Lock` 隐藏 UI 拍照。
2. **纯色绿幕 / 白棚 / 黑棚**：内置绿幕、纯蓝、纯白、纯黑、中灰、洋红 6 组一键预设 + RGB 拾色器 + 亮度压制滑块（压低亮度可有效避免游戏自带 Bloom 泛光溢色到人物边缘）与不透明度调节。
3. **三种 3D 形态随时切**：
   - **封闭立方体（Cube）**：360° 包住角色，可选是否包含地板面；
   - **封闭球体（Sphere）**：无墙角折线，任意转镜头背后均为纯色；
   - **平面幕布（Plane）**：自由摆放与俯仰倾斜，支持双面可见与「一键放到角色身后」（距离 0.5~30 m 滑块可调，放置后拖动实时移动）。
4. **图片幕布（0.2 新增）**：从本地文件（PNG / JPG / BMP / WebP）或剪贴板（截图、资源管理器复制的图片）加载背景，后台解码不卡游戏；支持透明 PNG、等比裁切铺满 / 按原图调宽、水平 / 垂直镜像、UV 偏移与平铺、叠色滤镜；球体可贴 360° 全景图，附镜头安全半径提示与一键等径球体。
5. **技能特效与半透明 Mod 兼容**：
   - **特效底层 `BaseLower (3)`**（默认）：保留技能粒子与光效在幕布前方，且不影响场景曝光；
   - **半透明 Mod 兼容 `InWater (4)`**：可同时保留开启 `EnableTranslucency` 的半透明材质 Mod（如薄纱、次元裂缝等）与技能特效（建议在 GPose 内开启手动亮度锁定曝光）。
6. **图层与布景（0.4 新增）**：主幕布之外最多再加三个平面，每层可用独立图片列表。平面可弯成弧幕或延伸为无影墙。「预设」页提供绿幕、白色无影墙、纯黑和弧形蓝幕模板，也可保存自己的布景并撤销切换。GPose 中可导出透明 PNG（实验）。
7. **视频（实验）与地面**：视频仍是实验功能，电脑负载高时可能卡顿，之后要过一会儿才能追上。4K 默认关闭，长时间播放和声音同步尚未完整验证。在「幕布」页选择「视频」，导入本地 H.264 MP4（最高 1080p 30fps）。每次播放默认静音，支持独立音量。需要 Windows Media Foundation、.NET 10 x64 和安装包内的 Video 文件夹。「地面」页可调节遮蔽高度、范围和颜色。平面默认放在角色身后。顶部可单独切换幕布和地面，点击「全部关闭」或输入 `/pstage off` 可同时关闭两层和音视频。
8. **安全清理**：切图、普通过场动画、登出及卸载插件时自动清理，无残留。

## 致谢

思路与技术参考了 [MnFeN/Simulant（仿生石）](https://github.com/MnFeN/Simulant)（GPL-3.0）、[0ceal0t/Dalamud-VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor)（MIT）与 [Etheirys/Brio](https://github.com/Etheirys/Brio)（MIT）。
