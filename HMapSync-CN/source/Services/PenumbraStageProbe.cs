using System;
using System.Collections.Generic;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace HMSync.Services;

// 检测 8.0 抢先地图的资产是否已由 Penumbra 挂载：查默认合集对 bg/<stage>.lvb 的重定向结果，并核验磁盘文件存在。
// 直接绑定 Penumbra v5 的 IPC 标签，不引用 Penumbra.Api 包。结果缓存 2 秒，避免 UI 每帧跨插件调用；
// 未安装或未加载 Penumbra 时所有查询返回 false，不抛异常。调用方需在框架线程 / UI 绘制线程上使用。
public sealed class PenumbraStageProbe
{
    private const long CacheMs = 2000;

    private readonly IPluginLog log;
    private readonly ICallGateSubscriber<(int, int)> apiVersion;
    private readonly ICallGateSubscriber<string, string> resolveDefaultPath;

    private bool available;
    private long availableCheckedAt = long.MinValue;
    private readonly Dictionary<string, (bool Mounted, string? Path, long At)> stageCache = new(StringComparer.Ordinal);
    private string lastError = "";

    public PenumbraStageProbe(IDalamudPluginInterface pi, IPluginLog log)
    {
        this.log = log;
        apiVersion = pi.GetIpcSubscriber<(int, int)>("Penumbra.ApiVersion.V5");
        resolveDefaultPath = pi.GetIpcSubscriber<string, string>("Penumbra.ResolveDefaultPath");
    }

    /// <summary>Penumbra 是否在线且 API 主版本 ≥ 5。</summary>
    public bool PenumbraAvailable
    {
        get
        {
            long now = Environment.TickCount64;
            if (now - availableCheckedAt < CacheMs) return available;
            availableCheckedAt = now;
            try
            {
                available = apiVersion.InvokeFunc().Item1 >= 5;
                lastError = "";
            }
            catch (Exception ex)
            {
                available = false;
                if (lastError != ex.GetType().Name)
                {
                    lastError = ex.GetType().Name;
                    log.Debug("[HMSync] Penumbra IPC 不可用（" + lastError + "），8.0 抢先地图挂载检测返回未挂载。");
                }
            }
            return available;
        }
    }

    /// <summary>清空缓存，下次查询立即重新走 IPC（UI「刷新检测」按钮）。</summary>
    public void ForceRefresh()
    {
        availableCheckedAt = long.MinValue;
        stageCache.Clear();
    }

    /// <summary>默认合集是否把该舞台的 .lvb 重定向到磁盘上真实存在的文件。</summary>
    public bool IsStageMounted(string stageBg, out string? resolvedDiskPath)
    {
        resolvedDiskPath = null;
        var gamePath = EarlyAccessEx6.RequiredLvbGamePath(stageBg);
        long now = Environment.TickCount64;
        if (stageCache.TryGetValue(gamePath, out var c) && now - c.At < CacheMs)
        {
            resolvedDiskPath = c.Path;
            return c.Mounted;
        }

        bool mounted = false;
        string? path = null;
        if (PenumbraAvailable)
        {
            try
            {
                var resolved = resolveDefaultPath.InvokeFunc(gamePath);
                if (EarlyAccessEx6.IsResolvedToExistingFile(resolved))
                {
                    mounted = true;
                    path = resolved;
                }
            }
            catch (Exception ex)
            {
                log.Debug("[HMSync] Penumbra ResolveDefaultPath(" + gamePath + ") 失败：" + ex.Message);
            }
        }
        stageCache[gamePath] = (mounted, path, now);
        resolvedDiskPath = path;
        return mounted;
    }

    public int CountMountedEx6Zones()
    {
        int n = 0;
        foreach (var z in EarlyAccessEx6.Zones)
            if (IsStageMounted(z.Bg, out _)) n++;
        return n;
    }
}
