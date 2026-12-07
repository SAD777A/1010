using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace HMSync.Services;

// 内置的散装文件加载器：把 bg/ex6/（以及 8.0 地图内的 bgcommon/）的资源请求改指向磁盘文件。
// Penumbra 不允许重定向 .lvb / .lgb / .sgb，所以 8.0 抢先地图由这里直接读取。钩子签名与读取方式参照 Penumbra。
//
// 流程：GetResourceSync / Async 把请求路径换成磁盘绝对路径（连同哈希）→ 游戏以该路径建 ResourceHandle →
// ReadSqPack 认出本资产根目录下的路径，改走游戏自带的散装文件读取。
//
// 线程：钩子在任意资源线程上执行，只读取不可变快照；钩子的启停只在框架线程进行。
public sealed unsafe class Ex6ResourceRedirectService : IDisposable
{
    private const string GetResourceSyncSig = "E8 ?? ?? ?? ?? 48 8B C8 8B C3 F0 0F C0 81";
    private const string GetResourceAsyncSig = "E8 ?? ?? ?? 00 48 8B D8 EB ?? F0 FF 83 ?? ?? 00 00";
    private const string ReadSqPackSig = "40 56 41 56 48 83 EC ?? 0F BE 02";
    private const string ReadFileSig =
        "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 63 42";

    private const int MaxGamePathBytes = 512;
    private const int MaxDiskPathBytes = 500;      // 不含结尾 \0
    private const int MaxUtf16PathChars = 259;     // 游戏缓冲 260 字符，含结尾 \0
    private const int DescriptorPathOffset = 0x11; // 单位 char
    private const byte LoadUnpackedResource = 0;
    private const int MaxLoggedErrors = 5;

    [StructLayout(LayoutKind.Explicit)]
    private struct SeFileDescriptor
    {
        [FieldOffset(0x00)] public byte FileMode;             // 0 = 散装文件，0xB = SqPack
        [FieldOffset(0x30)] public void* FileDescriptor;
        [FieldOffset(0x50)] public ResourceHandle* ResourceHandle;
        [FieldOffset(0x70)] public char Utf16FileName;        // 变长缓冲的首字符
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct GetResourceParameters
    {
        [FieldOffset(16)] public uint SegmentOffset;
        [FieldOffset(20)] public uint SegmentLength;
        public bool IsPartialRead => SegmentLength != 0;
    }

    private delegate ResourceHandle* GetResourceSyncPrototype(ResourceManager* resourceManager, uint* pCategoryId,
        uint* pResourceType, int* pResourceHash, byte* pPath, GetResourceParameters* pGetResParams, byte* file, uint line);

    private delegate ResourceHandle* GetResourceAsyncPrototype(ResourceManager* resourceManager, uint* pCategoryId,
        uint* pResourceType, int* pResourceHash, byte* pPath, GetResourceParameters* pGetResParams, byte hasHandleLock,
        byte* file, uint line);

    private delegate byte ReadSqPackPrototype(nint resourceManager, SeFileDescriptor* pFileDesc, int priority,
        [MarshalAs(UnmanagedType.U1)] bool isSync);

    // 一次扫描的结果，发布后不再修改。
    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new();

        public string? Root;
        public string? RootPrefixLower;   // 小写、/ 分隔、带尾斜杠
        public readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);   // 游戏路径 → 磁盘路径
        public int Ex6Count;
        public int BgCommonCount;
        public int SkippedLongPathCount;
    }

    private readonly IPluginLog log;
    private readonly Func<bool> isEx6Active;
    private readonly Func<bool> redirectBgCommon;

    private readonly Hook<GetResourceSyncPrototype>? getResourceSyncHook;
    private readonly Hook<GetResourceAsyncPrototype>? getResourceAsyncHook;
    private readonly Hook<ReadSqPackPrototype>? readSqPackHook;
    private readonly delegate* unmanaged<nint, SeFileDescriptor*, int, byte, byte> readFile;

    private readonly object scanLock = new();
    private volatile Snapshot snapshot = Snapshot.Empty;
    private int scanGeneration;
    private volatile bool scanning;
    private volatile bool disposed;
    private int redirectHitCount;
    private int loggedErrors;

    public Ex6ResourceRedirectService(IGameInteropProvider interop, ISigScanner sigScanner, IPluginLog log,
        Func<bool> isEx6Active, Func<bool> redirectBgCommon)
    {
        this.log = log;
        this.isEx6Active = isEx6Active;
        this.redirectBgCommon = redirectBgCommon;

        try
        {
            readFile = (delegate* unmanaged<nint, SeFileDescriptor*, int, byte, byte>)sigScanner.ScanText(ReadFileSig);
            getResourceSyncHook = interop.HookFromSignature<GetResourceSyncPrototype>(GetResourceSyncSig, GetResourceSyncDetour);
            getResourceAsyncHook = interop.HookFromSignature<GetResourceAsyncPrototype>(GetResourceAsyncSig, GetResourceAsyncDetour);
            readSqPackHook = interop.HookFromSignature<ReadSqPackPrototype>(ReadSqPackSig, ReadSqPackDetour);
            HooksReady = true;
        }
        catch (Exception ex)
        {
            HooksError = "8.0 内置挂载器初始化失败（游戏版本更新后签名可能失效）：" + ex.Message;
            log.Error(ex, "[HMSync] [EX6] 资源钩子创建失败，8.0 抢先地图不可用。");
            DisposeHooks();
        }
    }

    public bool HooksReady { get; private set; }
    public string HooksError { get; private set; } = "";
    public bool RedirectActive => readSqPackHook is { IsDisposed: false, IsEnabled: true };
    public string? ResolvedRoot => snapshot.Root;
    public int Ex6FileCount => snapshot.Ex6Count;
    public int BgCommonFileCount => snapshot.BgCommonCount;
    public int SkippedLongPathCount => snapshot.SkippedLongPathCount;
    public int RedirectHitCount => Volatile.Read(ref redirectHitCount);
    public bool IsScanning => scanning;

    /// <summary>该舞台的 .lvb 已被索引且钩子可用。</summary>
    public bool IsStageReady(string stageBg, out string? diskLvbPath)
    {
        diskLvbPath = null;
        if (!HooksReady || !snapshot.Files.TryGetValue(EarlyAccessEx6.RequiredLvbGamePath(stageBg), out var path))
            return false;
        diskLvbPath = path;
        return true;
    }

    public int CountReadyStages()
    {
        int n = 0;
        foreach (var z in EarlyAccessEx6.Zones)
            if (IsStageReady(z.Bg, out _)) n++;
        return n;
    }

    /// <summary>
    /// 后台扫描资产目录并替换快照。<paramref name="configuredRoot"/> 为空时在 <paramref name="penumbraModDir"/> 下自动探测。
    /// 扫描完成后经 <paramref name="runOnMainThread"/> 回到框架线程启停钩子；被后续扫描取代的结果直接丢弃。
    /// </summary>
    public void StartReloadAsync(string? configuredRoot, string? penumbraModDir, Action<Action> runOnMainThread)
    {
        int generation;
        lock (scanLock)
        {
            if (disposed) return;
            generation = ++scanGeneration;
            scanning = true;
        }

        Task.Run(() =>
        {
            Snapshot result;
            try
            {
                var root = string.IsNullOrWhiteSpace(configuredRoot)
                    ? EarlyAccessEx6.FindAssetsRootUnderParent(penumbraModDir)
                    : EarlyAccessEx6.ResolveAssetsRoot(configuredRoot) ?? EarlyAccessEx6.FindAssetsRootUnderParent(configuredRoot);
                result = root == null ? Snapshot.Empty : BuildSnapshot(root);
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[HMSync] [EX6] 扫描 8.0 资产目录失败。");
                result = Snapshot.Empty;
            }

            lock (scanLock)
            {
                if (disposed || generation != scanGeneration) return;
                snapshot = result;
                scanning = false;
            }
            log.Information("[HMSync] [EX6] 资产扫描完成：root=" + (result.Root ?? "<未找到>") + " ex6=" + result.Ex6Count
                + " bgcommon=" + result.BgCommonCount + " 超长跳过=" + result.SkippedLongPathCount);
            runOnMainThread(SyncHookState);
        });
    }

    private static Snapshot BuildSnapshot(string root)
    {
        var result = new Snapshot
        {
            Root = root,
            RootPrefixLower = root.Replace('\\', '/').TrimEnd('/').ToLowerInvariant() + "/",
        };
        result.Ex6Count = IndexDirectory(result, root, Path.Combine(root, "bg", "ex6"));
        result.BgCommonCount = IndexDirectory(result, root, Path.Combine(root, "bgcommon"));
        return result;
    }

    private static int IndexDirectory(Snapshot target, string root, string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        int count = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", options))
        {
            // 游戏内的资源路径用 / 分隔且全小写；NTFS 不区分大小写，转小写后仍能打开。
            var diskPath = file.Replace('\\', '/').ToLowerInvariant();
            if (!EarlyAccessEx6.IsSafeWindowsPathLength(diskPath) || Encoding.UTF8.GetByteCount(diskPath) >= MaxDiskPathBytes - 1)
            {
                target.SkippedLongPathCount++;
                continue;
            }
            target.Files[EarlyAccessEx6.NormalizeGamePath(Path.GetRelativePath(root, file))] = diskPath;
            count++;
        }
        return count;
    }

    // 只在框架线程调用。
    private void SyncHookState()
    {
        if (disposed || !HooksReady) return;
        try
        {
            if (snapshot.Ex6Count > 0)
            {
                // 先开读取钩子：请求一旦被改指向磁盘，读取端必须已经就位。
                readSqPackHook!.Enable();
                getResourceSyncHook!.Enable();
                getResourceAsyncHook!.Enable();
            }
            else
            {
                getResourceSyncHook!.Disable();
                getResourceAsyncHook!.Disable();
                readSqPackHook!.Disable();
            }
        }
        catch (Exception ex)
        {
            HooksReady = false;
            HooksError = "8.0 内置挂载器启停失败：" + ex.Message;
            log.Error(ex, "[HMSync] [EX6] 资源钩子启停失败。");
        }
    }

    private ResourceHandle* GetResourceSyncDetour(ResourceManager* resourceManager, uint* pCategoryId, uint* pResourceType,
        int* pResourceHash, byte* pPath, GetResourceParameters* pGetResParams, byte* file, uint line)
    {
        if (IsBgPath(pPath))
        {
            byte* buffer = stackalloc byte[MaxGamePathBytes];
            if (TryRedirect(pPath, pGetResParams, buffer, out int newHash))
                return getResourceSyncHook!.Original(resourceManager, pCategoryId, pResourceType, &newHash, buffer,
                    pGetResParams, file, line);
        }
        return getResourceSyncHook!.Original(resourceManager, pCategoryId, pResourceType, pResourceHash, pPath,
            pGetResParams, file, line);
    }

    private ResourceHandle* GetResourceAsyncDetour(ResourceManager* resourceManager, uint* pCategoryId, uint* pResourceType,
        int* pResourceHash, byte* pPath, GetResourceParameters* pGetResParams, byte hasHandleLock, byte* file, uint line)
    {
        if (IsBgPath(pPath))
        {
            byte* buffer = stackalloc byte[MaxGamePathBytes];
            if (TryRedirect(pPath, pGetResParams, buffer, out int newHash))
                return getResourceAsyncHook!.Original(resourceManager, pCategoryId, pResourceType, &newHash, buffer,
                    pGetResParams, hasHandleLock, file, line);
        }
        return getResourceAsyncHook!.Original(resourceManager, pCategoryId, pResourceType, pResourceHash, pPath,
            pGetResParams, hasHandleLock, file, line);
    }

    // 零分配预检：绝大多数资源请求在这里就被放行。
    private static bool IsBgPath(byte* pPath)
        => pPath != null && (pPath[0] == (byte)'b' || pPath[0] == (byte)'B') && (pPath[1] == (byte)'g' || pPath[1] == (byte)'G');

    // 命中时把以 \0 结尾的磁盘路径写入 buffer（长度 MaxGamePathBytes）并算出对应哈希。
    private bool TryRedirect(byte* pPath, GetResourceParameters* pGetResParams, byte* buffer, out int newHash)
    {
        newHash = 0;
        try
        {
            int length = 0;
            while (length < MaxGamePathBytes && pPath[length] != 0) length++;
            if (length == MaxGamePathBytes) return false;

            var gamePath = EarlyAccessEx6.NormalizeGamePath(Encoding.UTF8.GetString(pPath, length));
            if (!snapshot.Files.TryGetValue(gamePath, out var diskPath)) return false;
            if (!EarlyAccessEx6.ShouldRedirect(gamePath, isEx6Active(), redirectBgCommon())) return false;
            if (!EarlyAccessEx6.IsSafeWindowsPathLength(diskPath)) return false;

            var destination = new Span<byte>(buffer, MaxGamePathBytes);
            if (!Encoding.UTF8.TryGetBytes(diskPath, destination[..(MaxDiskPathBytes - 1)], out int written)) return false;
            destination[written] = 0;

            bool partial = pGetResParams != null && pGetResParams->IsPartialRead;
            newHash = EarlyAccessEx6.ComputeResourceHash(destination[..written],
                partial ? pGetResParams->SegmentOffset : 0u, partial ? pGetResParams->SegmentLength : 0u);
            Interlocked.Increment(ref redirectHitCount);
            return true;
        }
        catch (Exception ex)
        {
            LogDetourError("GetResource", ex);
            return false;
        }
    }

    private byte ReadSqPackDetour(nint resourceManager, SeFileDescriptor* fileDescriptor, int priority, bool isSync)
    {
        try
        {
            if (fileDescriptor != null && fileDescriptor->ResourceHandle != null
                && TryGetOwnDiskPath(fileDescriptor->ResourceHandle->FileName.AsSpan(), out var windowsPath))
            {
                fileDescriptor->FileMode = LoadUnpackedResource;

                // 游戏的 ReadFile 从 FileDescriptor + 0x21 读 UTF-16 路径，即这里的 fd + 0x11。
                char* fd = stackalloc char[DescriptorPathOffset + MaxUtf16PathChars + 2];
                new Span<char>(fd, DescriptorPathOffset).Clear();
                WriteUtf16(windowsPath, fd + DescriptorPathOffset);
                fileDescriptor->FileDescriptor = (byte*)fd + 1;
                WriteUtf16(windowsPath, &fileDescriptor->Utf16FileName);

                return readFile(resourceManager, fileDescriptor, priority, isSync ? (byte)1 : (byte)0);
            }
        }
        catch (Exception ex)
        {
            LogDetourError("ReadSqPack", ex);
        }
        return readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
    }

    // 只认本资产根目录下的 bg/ex6/ 与 bgcommon/，其他盘符路径（Penumbra 的 Mod 文件）一律放行。
    // 不在这里判断是否身处 8.0 地图：能走到这里的路径都是此前改指向过的，离图后才读到也必须按散装文件读。
    private bool TryGetOwnDiskPath(ReadOnlySpan<byte> fileName, out string windowsPath)
    {
        windowsPath = "";
        if (fileName.Length < 3 || fileName[1] != (byte)':' || (fileName[2] != (byte)'\\' && fileName[2] != (byte)'/'))
            return false;

        var prefix = snapshot.RootPrefixLower;
        if (prefix == null) return false;

        var path = Encoding.UTF8.GetString(fileName).Replace('\\', '/').ToLowerInvariant();
        if (path.Length > MaxUtf16PathChars || !path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (!EarlyAccessEx6.ShouldRedirect(path[prefix.Length..], inEx6Stage: true, redirectBgCommon: true)) return false;

        windowsPath = path.Replace('/', '\\');
        return true;
    }

    private static void WriteUtf16(string value, char* destination)
    {
        value.AsSpan().CopyTo(new Span<char>(destination, value.Length));
        destination[value.Length] = '\0';
    }

    private void LogDetourError(string where, Exception ex)
    {
        if (Interlocked.Increment(ref loggedErrors) <= MaxLoggedErrors)
            log.Error(ex, "[HMSync] [EX6] " + where + " 重定向出错，已回退原始读取。");
    }

    private void DisposeHooks()
    {
        getResourceSyncHook?.Dispose();
        getResourceAsyncHook?.Dispose();
        readSqPackHook?.Dispose();
    }

    public void Dispose()
    {
        lock (scanLock)
        {
            if (disposed) return;
            disposed = true;
            scanning = false;
        }
        DisposeHooks();   // Dispose 会先停用；顺序为先停请求改写、后停读取
        snapshot = Snapshot.Empty;
    }
}
