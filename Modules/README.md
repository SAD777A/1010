# LocalName Chrysalism 模块 0.6.2.1

从上一级目录的同版本独立插件源码生成模块核心，不再依赖旧版预编译输入。国服、国际服分别编译，共享功能与素材；外层模块及设置页均为 0.6.2.1。

本版同步独立版 0.6.2.1：新增顶部「云同步」独立分页与好友改名名牌左上角金色星标提示，包含 0.6.2.0 的快速过图重绘修复、按角色保存小号同步替换及 SyncName 图片同步 IPC v1.1（纯本地零网络，不影响原有功能）。素材仍为两个核心共用的 `LocalName.Assets.dll`，加载器先加载它再检查和加载核心。模块加载器调用不带缓存的 `HostSelection.Select`，每次启用都做完整检查，不写兼容缓存。

脚本需要 PowerShell 7（`pwsh`）。`Verify-Module.ps1` 在 `Build-Module.ps1` 之后运行，用 `wrapper-check` 对着两服和 Chrysalism 接口编译外层 cs，并检查最终加载器、来源清单和内嵌数据。重新构建前先删除 `generated`。

`Prepare-Core.ps1` 创建独立的 `generated` 构建目录，通过明确的锚点与调用数量检查适配配置保存、数据目录和生命周期。源码变化导致锚点或调用数不符时停止构建，必须审查后更新适配器。生成目录已存在时拒绝覆盖。

`ModuleConfiguration.cs` 兼容原模块 JSON；损坏配置拒绝加载，避免默默覆盖用户设置。`ModuleCoreBridge.cs` 使用模块状态回调保存配置，数据写入模块目录；不注册独立插件命令或接管宿主设置入口。停止回调后逐项清理游戏状态与图片资源，重复卸载无效，不把卸载时的临时禁用状态保存为用户配置。

`Build-Module.ps1` 参数为 Dotnet、GlobalDalamud、CnDalamud，可选 SharedSource 和 AdditionalGlobalHosts。首次构建需使用空的 generated 目录；UsePreparedCore 只复用来源和生成内容均未改变的核心，不执行重新适配，也不能跳过来源校验。构建两个核心、功能测试、兼容清单和模块加载器后，生成 output/LocalName.cs。Wrapper.cs.template 保持模块状态键、冲突检查及隔离加载上下文。

`Core-Provenance.ps1` 在生成开始前记录共享源码和适配器输入，生成完成时确认输入未变化，并写入 `generated/.localname-core-provenance.json`。清单仅含相对路径和 SHA256，不含用户路径。覆盖共享 src、tests、compat-tests、loader 及根目录文件（包含 Build.ps1），适配器脚本、模板、测试和资源，以及生成后的代码与资源；bin、obj、payload、output、modules、Plugin 等对应构建输出不纳入。文件新增、删除、内容变化、清单缺失都会停止；适配器输入或版本更新后必须在新的 generated 目录重新生成。

构建前、核心构建后、模块加载器构建后及最终写包前都会复查清单。Build.ps1 只在首次生成时复制，复用时不会覆盖它来掩盖差异。`Test-CoreProvenance.ps1` 用独立小型夹具测试正常复用、源文件／适配器／生成文件变化、资源变化、缺失或损坏清单、构建中修改以及实际 UsePreparedCore 入口；失败场景确认在运行 dotnet 或打包前被拒绝，不修改真实源码与生成目录。

发布时须再用本机 Chrysalism 接口编译外层 cs，并用共享 compat-tests 检查最终模块加载器，更新在线清单 Version 与整个 cs 文件 SHA256，校验内嵌压缩数据及下载一致性。不要发布 generated、payload、bin、obj 或任何用户配置。

发布检查包括国际服、国服完整构建与离线兼容检查，以及模块配置回调对新增字段的持久化、旧配置迁移和统一文字保存检查；来源清单测试只验证构建输入一致性，不能替代真实游戏内启用、卸载与显示确认。GPL-3.0-only。

加载与卸载保护：与独立版共用进程内防重复加载和卸载清理，不再由模块另写一套 Dispose。停止回调后恢复名牌并归还图标引用；引用异常时保留资源并要求重启。

移除结算诊断导出后，共有 35 处配置保存、8 处数据目录调用。适配器以此为严格校验基线。
