using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace HMSync.Services;

// 取 Penumbra 的 Mod 根目录，用于自动探测其中的 8.0 资产包。直接绑定 IPC 标签，不引用 Penumbra.Api 包。
// 8.0 地图是否就绪由 Ex6ResourceRedirectService 判定（Penumbra 不会重定向 .lvb，查它会误报未挂载）。
public sealed class PenumbraStageProbe
{
    private const long CacheMs = 2000;

    private readonly IPluginLog log;
    private readonly ICallGateSubscriber<string> getModDirectory;

    private string? modDirectory;
    private long checkedAt = long.MinValue;

    public PenumbraStageProbe(IDalamudPluginInterface pi, IPluginLog log)
    {
        this.log = log;
        getModDirectory = pi.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
    }

    /// <summary>Penumbra 的 Mod 根目录；未安装、未加载或未设置时返回 null。结果缓存 2 秒。</summary>
    public string? GetModDirectory()
    {
        long now = Environment.TickCount64;
        if (checkedAt != long.MinValue && now - checkedAt < CacheMs) return modDirectory;
        checkedAt = now;
        try
        {
            var dir = getModDirectory.InvokeFunc();
            modDirectory = string.IsNullOrWhiteSpace(dir) ? null : dir;
        }
        catch (Exception ex)
        {
            modDirectory = null;
            log.Debug("[HMSync] Penumbra.GetModDirectory 不可用：" + ex.Message);
        }
        return modDirectory;
    }
}
