using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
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
// 读取描述符里的路径缓冲区是定长的，异步请求放不下完整路径（模型、贴图因此全部读取失败）。
// 做法同 Penumbra：缓冲区里只写“前缀 + 指向 ResourceHandle 文件名的指针 + 长度”，
// 游戏最终调用 CreateFileW 时再由本类的钩子还原成真实路径。前缀与 Penumbra 的不同，两者互不干扰。
//
// 线程：钩子在任意资源线程上执行，只读取不可变快照；钩子的启停只在框架线程进行。
public sealed unsafe class Ex6ResourceRedirectService : IDisposable
{
    private const string GetResourceSyncSig = "E8 ?? ?? ?? ?? 48 8B C8 8B C3 F0 0F C0 81";
    private const string GetResourceAsyncSig = "E8 ?? ?? ?? 00 48 8B D8 EB ?? F0 FF 83 ?? ?? 00 00";
    private const string ReadSqPackSig = "40 56 41 56 48 83 EC ?? 0F BE 02";
    private const string ReadFileSig =
        "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 63 42";

    // 模型、贴图、音效在读取前会按文件名的 CRC64 查 SqPack 索引，查不到就判定读取失败；做法同 Penumbra 的 RsfService，
    // 对本资产根目录下的文件改走游戏自带的本地加载函数。
    private const string CheckFileStateSig = "E8 ?? ?? ?? ?? 48 85 C0 74 ?? 4C 8B C8 44 0F B6 C5";
    private const string LoadMdlFileExternSig = "E8 ?? ?? ?? ?? EB 02 B0 F1";
    private const string LoadMdlFileLocalSig =
        "48 89 5C 24 ?? 55 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 45 ?? 48 8B 72 ?? 4C 8B EA";
    private const string TexHandleOnLoadSig = "40 53 55 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 48 8B D9";
    private const string LoadTexFileLocalSig =
        "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC ?? 49 8B E8 44 88 4C 24";
    private const string TexHandleUpdateCategorySig = "0F B7 41 ?? FF C8";
    private const string SoundOnLoadSig =
        "40 56 57 41 54 48 81 EC ?? ?? ?? ?? 80 3A ?? 45 0F B6 E0 48 8B F2 48 8B F9 75 ?? 83 BA ?? ?? ?? ?? ?? 72 ?? 48 8B 01 FF 90 ?? ?? ?? ?? 3C";
    private const string LoadScdFileLocalSig = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 8B 79 ?? 48 8B DA 8B D7";
    // CheckFileState 对本类模型返回此标记，LoadMdlFileExtern 见到它就改调本地加载；与 Penumbra 取值相同，两边都按本地文件处理。
    private static readonly nint LocalModelFlag = new(0xDEADBEEF);
    private const byte LocalLoadMdl = 1;
    private const byte LocalLoadTex = 2;
    private const byte LocalLoadScd = 3;

    private const int MaxGamePathBytes = 512;
    private const int MaxDiskPathBytes = 500;      // 不含结尾 \0
    private const int MaxUtf16PathChars = 259;     // 游戏缓冲 260 字符，含结尾 \0
    private const int DescriptorPathOffset = 0x11; // 单位 char
    private const byte LoadUnpackedResource = 0;

    // 指针标记：首个 char 为前缀，之后在偶数字节里写 8 字节指针和 4 字节长度，其余填 0xFF，最后以两个 0 结尾，
    // 保证游戏的 wcscpy 不会提前截断。'H' | '?' << 8 不是合法路径字符组合，Penumbra 用的是 'P'。
    private const char PathMarkerPrefix = (char)((byte)'H' | ('?' << 8));
    private const int PathMarkerBytes = 28;
    private const int LongPathPrefixChars = 4;     // \\?\
    private const int CreateFileBufferChars = LongPathPrefixChars + MaxDiskPathBytes + 1;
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

    private delegate nint CheckFileStatePrototype(nint unk, ulong crc64);

    private delegate byte LoadMdlFileExternPrototype(ResourceHandle* handle, nint unk1, byte unk2, nint flag);

    private delegate byte TexHandleOnLoadPrototype(ResourceHandle* handle, SeFileDescriptor* descriptor, byte unk);

    private delegate byte SoundOnLoadPrototype(ResourceHandle* handle, SeFileDescriptor* descriptor, byte unk);

    private delegate nint CreateFileWPrototype(char* fileName, uint access, uint shareMode, nint security, uint creation,
        uint flags, nint template);

    // 一次扫描的结果，发布后不再修改。
    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new();

        public string? Root;
        public string? RootPrefixLower;   // 小写、/ 分隔、带尾斜杠
        public readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);   // 游戏路径 → 磁盘路径
        public readonly HashSet<string> NewBgCommon = new(StringComparer.Ordinal);       // 客户端里没有的 bgcommon 游戏路径
        public readonly Dictionary<ulong, byte> LocalLoadCrc = new();                    // 磁盘路径 CRC64 → 模型 / 贴图 / 音效
        public int Ex6Count;
        public int BgCommonCount;
        public int MusicCount;              // 8.0 曲子（EarlyAccessEx6.Tracks）
        public int MusicFromBenchmarkCount; // 其中从 Benchmark 提取到缓存目录的
        public string? CachePrefixLower;        // 插件缓存目录（Benchmark 曲子、过滤后的 LGB），小写、/ 分隔、带尾斜杠
        public int StrippedLgbFileCount;    // 过滤过实例的 LGB 文件数
        public int StrippedLgbInstanceCount; // 去掉的事件 NPC / 事件物体实例数
        public string? BenchmarkSqpack;         // 读取曲子用的 Benchmark sqpack 目录（指定或自动找到）
        public int SkippedLongPathCount;
        public int SkippedMappingCount;     // Penumbra 映射指向根目录之外或文件不存在
        public bool FromPenumbraMeta;       // 按 Penumbra Mod 描述建立的索引
    }

    private readonly IPluginLog log;
    private readonly Func<bool> isEx6Active;
    private readonly Func<bool> redirectBgCommon;
    private readonly Func<string, bool> gameFileExists;
    private readonly Func<int, uint, bool> lgbRowExists;

    private readonly Hook<GetResourceSyncPrototype>? getResourceSyncHook;
    private readonly Hook<GetResourceAsyncPrototype>? getResourceAsyncHook;
    private readonly Hook<ReadSqPackPrototype>? readSqPackHook;
    private readonly Hook<CreateFileWPrototype>? createFileWHook;
    private readonly Hook<CheckFileStatePrototype>? checkFileStateHook;
    private readonly Hook<LoadMdlFileExternPrototype>? loadMdlFileExternHook;
    private readonly Hook<TexHandleOnLoadPrototype>? texHandleOnLoadHook;
    private readonly Hook<SoundOnLoadPrototype>? soundOnLoadHook;
    private readonly delegate* unmanaged<nint, SeFileDescriptor*, int, byte, byte> readFile;
    private readonly delegate* unmanaged<ResourceHandle*, nint, byte, byte> loadMdlFileLocal;
    private readonly delegate* unmanaged<ResourceHandle*, int, SeFileDescriptor*, byte, byte> loadTexFileLocal;
    private readonly delegate* unmanaged<ResourceHandle*, void> texHandleUpdateCategory;
    private readonly delegate* unmanaged<ResourceHandle*, SeFileDescriptor*, byte, byte> loadScdFileLocal;

    // CheckFileState 命中本类贴图 / 音效时记下类型，同一线程上的 OnLoad 钩子据此改调本地加载。
    private readonly ThreadLocal<byte> pendingLocalLoad = new(() => 0);

    // CreateFileW 在任意文件线程上调用，每个线程一块还原路径用的缓冲区，开头固定为 \\?\。
    private readonly ThreadLocal<nint> createFileBuffers = new(AllocCreateFileBuffer, true);

    private readonly object scanLock = new();
    private volatile Snapshot snapshot = Snapshot.Empty;
    private int scanGeneration;
    private volatile bool scanning;
    private volatile bool disposed;
    private int redirectHitCount;
    private int loggedErrors;
    private bool hooksDisposed;

    public Ex6ResourceRedirectService(IGameInteropProvider interop, ISigScanner sigScanner, IPluginLog log,
        Func<bool> isEx6Active, Func<bool> redirectBgCommon, Func<string, bool> gameFileExists, Func<int, uint, bool> lgbRowExists)
    {
        this.log = log;
        this.isEx6Active = isEx6Active;
        this.redirectBgCommon = redirectBgCommon;
        this.gameFileExists = gameFileExists;
        this.lgbRowExists = lgbRowExists;

        try
        {
            readFile = (delegate* unmanaged<nint, SeFileDescriptor*, int, byte, byte>)sigScanner.ScanText(ReadFileSig);
            getResourceSyncHook = interop.HookFromSignature<GetResourceSyncPrototype>(GetResourceSyncSig, GetResourceSyncDetour);
            getResourceAsyncHook = interop.HookFromSignature<GetResourceAsyncPrototype>(GetResourceAsyncSig, GetResourceAsyncDetour);
            readSqPackHook = interop.HookFromSignature<ReadSqPackPrototype>(ReadSqPackSig, ReadSqPackDetour);
            createFileWHook = interop.HookFromImport<CreateFileWPrototype>(null, "KERNEL32.dll", "CreateFileW", 0, CreateFileWDetour);
            loadMdlFileLocal = (delegate* unmanaged<ResourceHandle*, nint, byte, byte>)sigScanner.ScanText(LoadMdlFileLocalSig);
            loadTexFileLocal = (delegate* unmanaged<ResourceHandle*, int, SeFileDescriptor*, byte, byte>)sigScanner.ScanText(LoadTexFileLocalSig);
            texHandleUpdateCategory = (delegate* unmanaged<ResourceHandle*, void>)sigScanner.ScanText(TexHandleUpdateCategorySig);
            checkFileStateHook = interop.HookFromSignature<CheckFileStatePrototype>(CheckFileStateSig, CheckFileStateDetour);
            loadMdlFileExternHook = interop.HookFromSignature<LoadMdlFileExternPrototype>(LoadMdlFileExternSig, LoadMdlFileExternDetour);
            texHandleOnLoadHook = interop.HookFromSignature<TexHandleOnLoadPrototype>(TexHandleOnLoadSig, TexHandleOnLoadDetour);
            loadScdFileLocal = (delegate* unmanaged<ResourceHandle*, SeFileDescriptor*, byte, byte>)sigScanner.ScanText(LoadScdFileLocalSig);
            soundOnLoadHook = interop.HookFromSignature<SoundOnLoadPrototype>(SoundOnLoadSig, SoundOnLoadDetour);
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
    public int MusicFileCount => snapshot.MusicCount;
    public int MusicFromBenchmarkCount => snapshot.MusicFromBenchmarkCount;
    public string? BenchmarkSqpack => snapshot.BenchmarkSqpack;
    public int NewBgCommonFileCount => snapshot.NewBgCommon.Count;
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
    /// 资产包里没有的 8.0 曲子从 <paramref name="benchmarkPath"/>（Benchmark 安装位置）读出，解压到 <paramref name="cacheDir"/>；
    /// 8.0 LGB 里引用当前客户端没有的 NPC / 事件物体时，过滤后的副本也写在这里。
    /// </summary>
    public void StartReloadAsync(string? configuredRoot, string? penumbraModDir, string? benchmarkPath, string cacheDir,
        float musicGain, Action<Action> runOnMainThread)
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
                result = BuildSnapshot(root, benchmarkPath, cacheDir, musicGain);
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
                + " bgcommon=" + result.BgCommonCount + "（客户端没有 " + result.NewBgCommon.Count + "）BGM=" + result.MusicCount
                + "（Benchmark " + result.MusicFromBenchmarkCount + "）LGB 过滤=" + result.StrippedLgbFileCount + " 个文件 / "
                + result.StrippedLgbInstanceCount + " 个实例 超长跳过=" + result.SkippedLongPathCount
                + (result.FromPenumbraMeta ? " 索引=Penumbra 映射（跳过 " + result.SkippedMappingCount + "）" : " 索引=目录结构"));
            runOnMainThread(SyncHookState);
        });
    }

    private Snapshot BuildSnapshot(string? root, string? benchmarkPath, string cacheDir, float musicGain)
    {
        var result = new Snapshot { CachePrefixLower = ToPrefixLower(cacheDir) };
        if (root != null)
        {
            result.Root = root;
            result.RootPrefixLower = ToPrefixLower(root);
            // Penumbra Mod 的映射里可能有“游戏路径指向另一个文件”的替代项，有描述文件时以映射为准，否则按目录结构索引。
            if (!IndexPenumbraMod(result, root))
            {
                IndexDirectory(result, root, Path.Combine(root, "bg", "ex6"));
                IndexDirectory(result, root, Path.Combine(root, "bgcommon"));
                IndexMusic(result, root);
            }
        }
        IndexBenchmarkMusic(result, benchmarkPath, cacheDir, musicGain);
        StripMissingLgbInstances(result, cacheDir);
        foreach (var gamePath in result.Files.Keys)
        {
            if (gamePath.StartsWith("bg/ex6/", StringComparison.Ordinal)) result.Ex6Count++;
            else if (EarlyAccessEx6.IsEx6MusicPath(gamePath)) result.MusicCount++;
            else result.BgCommonCount++;
        }

        // 客户端里没有的 bgcommon 文件（8.0 新增）在 8.0 地图内总是重定向；查询失败按“没有”处理，宁可多转发。
        foreach (var gamePath in result.Files.Keys)
        {
            if (!gamePath.StartsWith("bgcommon/", StringComparison.Ordinal)) continue;
            bool exists;
            try { exists = gameFileExists(gamePath); }
            catch { exists = false; }
            if (!exists) result.NewBgCommon.Add(gamePath);
        }
        return result;
    }

    // 目录模式只收 EarlyAccessEx6.Tracks 列出的曲子，music/ 下其他文件不重定向。
    private static void IndexMusic(Snapshot target, string root)
    {
        foreach (var track in EarlyAccessEx6.Tracks)
        {
            var file = Path.Combine(root, track.GamePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(file)) AddFile(target, track.GamePath, file);
        }
    }

    private static string ToPrefixLower(string directory)
        => directory.Replace('\\', '/').TrimEnd('/').ToLowerInvariant() + "/";

    // 资产包里没有的曲子从 Benchmark 的 SqPack 读出，按 musicGain 调整混音音量后写入缓存目录（内容相同就不重写，游戏可能正开着它）。
    private void IndexBenchmarkMusic(Snapshot target, string? benchmarkPath, string cacheDir, float musicGain)
    {
        // 资产包已带齐曲子就不必找 Benchmark。
        bool allInPack = true;
        foreach (var track in EarlyAccessEx6.Tracks)
            if (!target.Files.ContainsKey(track.GamePath)) { allInPack = false; break; }
        if (allInPack) return;

        string? sqpack;
        if (string.IsNullOrWhiteSpace(benchmarkPath))
        {
            sqpack = AutoDetectBenchmark();
            if (sqpack == null) return;
        }
        else
        {
            sqpack = EarlyAccessEx6.ResolveBenchmarkSqpack(benchmarkPath);
            if (sqpack == null)
            {
                log.Warning("[HMSync] [EX6] 未在 " + benchmarkPath + " 找到 Benchmark 的 game/sqpack（需含 ex6），跳过 8.0 BGM。");
                return;
            }
        }
        target.BenchmarkSqpack = sqpack;

        foreach (var track in EarlyAccessEx6.Tracks)
        {
            if (target.Files.ContainsKey(track.GamePath)) continue;
            var file = Path.Combine(cacheDir, track.GamePath.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                var data = EarlyAccessEx6.ReadSqPackFile(sqpack, track.GamePath);
                if (data == null)
                {
                    log.Warning("[HMSync] [EX6] Benchmark 里没有可读的 " + track.GamePath + "。");
                    continue;
                }
                EarlyAccessEx6.ScaleScdVolume(data, musicGain);
                if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(data))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var temp = file + ".tmp";
                    File.WriteAllBytes(temp, data);
                    File.Move(temp, file, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[HMSync] [EX6] 从 Benchmark 提取 " + track.GamePath + " 失败。");
                if (!File.Exists(file)) continue;   // 之前提取过的仍可用
            }
            int before = target.Files.Count;
            AddFile(target, track.GamePath, file);
            if (target.Files.Count > before) target.MusicFromBenchmarkCount++;
        }
    }

    // 资产包的 bg/ex6 LGB 若引用当前客户端没有的 NPC / 事件物体（ENpcBase、EObj 缺行），进图后 NPC 生成时会崩溃。
    // 逐个检查，需要过滤的写一份副本到缓存目录（内容相同就不重写）并改指向它；其余照旧读资产包。
    private void StripMissingLgbInstances(Snapshot target, string cacheDir)
    {
        var lgbs = new List<KeyValuePair<string, string>>();
        foreach (var entry in target.Files)
            if (entry.Key.StartsWith("bg/ex6/", StringComparison.Ordinal) && entry.Key.EndsWith(".lgb", StringComparison.Ordinal))
                lgbs.Add(entry);

        foreach (var (gamePath, diskPath) in lgbs)
        {
            try
            {
                var data = File.ReadAllBytes(diskPath);
                int removed = EarlyAccessEx6.StripMissingLgbInstances(data, lgbRowExists);
                if (removed == 0) continue;
                var file = Path.Combine(cacheDir, gamePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(data))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var temp = file + ".tmp";
                    File.WriteAllBytes(temp, data);
                    File.Move(temp, file, overwrite: true);
                }
                AddFile(target, gamePath, file);
                target.StrippedLgbFileCount++;
                target.StrippedLgbInstanceCount += removed;
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[HMSync] [EX6] 过滤 " + gamePath + " 失败，仍读资产包原文件。");
            }
        }
    }

    // 未指定目录时自动查找 Benchmark：先看下载、桌面、文档，再看各固定磁盘的前几层。找到后本次会话内复用。
    private string? autoBenchmarkSqpack;

    private string? AutoDetectBenchmark()
    {
        var cached = autoBenchmarkSqpack;
        if (cached != null && EarlyAccessEx6.ResolveBenchmarkSqpack(cached) != null) return cached;

        var roots = new List<string>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile)) roots.Add(Path.Combine(profile, "Downloads"));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
                if (drive.DriveType == DriveType.Fixed && drive.IsReady) roots.Add(drive.RootDirectory.FullName);
        }
        catch (Exception ex) { log.Warning(ex, "[HMSync] [EX6] 枚举磁盘失败。"); }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var found = EarlyAccessEx6.FindBenchmarkSqpack(roots);
        log.Information("[HMSync] [EX6] 自动查找 Benchmark：" + (found ?? "<未找到>") + "（" + sw.ElapsedMilliseconds + " ms）");
        autoBenchmarkSqpack = found;
        return found;
    }

    private static void IndexDirectory(Snapshot target, string root, string directory)
    {
        if (!Directory.Exists(directory)) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(directory, "*", options))
            AddFile(target, EarlyAccessEx6.NormalizeGamePath(Path.GetRelativePath(root, file)), file);
    }

    // 资产根目录是 Mod 的 files 子目录时，按上一级的 Penumbra 描述文件建立索引。没有可用映射返回 false。
    private bool IndexPenumbraMod(Snapshot target, string root)
    {
        var modRoot = string.Equals(Path.GetFileName(root), "files", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(root)
            : root;
        if (modRoot == null) return false;

        Dictionary<string, string> map;
        try
        {
            var texts = new List<string>();
            foreach (var path in EarlyAccessEx6.FindPenumbraDescriptorFiles(modRoot))
                texts.Add(File.ReadAllText(path));
            map = EarlyAccessEx6.CollectPenumbraFileMap(texts);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[HMSync] [EX6] 读取 Penumbra Mod 描述失败，改按目录结构索引。");
            return false;
        }
        if (map.Count == 0) return false;

        var rootPrefix = target.RootPrefixLower!;
        foreach (var (gamePath, relative) in map)
        {
            var file = Path.GetFullPath(Path.Combine(modRoot, relative));
            // 读取钩子只认资产根目录下的文件，映射到根目录之外或文件不存在的条目跳过。
            if (!file.Replace('\\', '/').ToLowerInvariant().StartsWith(rootPrefix, StringComparison.Ordinal) || !File.Exists(file))
            {
                target.SkippedMappingCount++;
                continue;
            }
            AddFile(target, gamePath, file);
        }
        target.FromPenumbraMeta = true;
        return true;
    }

    private static void AddFile(Snapshot target, string gamePath, string file)
    {
        // 游戏内的资源路径用 / 分隔且全小写；NTFS 不区分大小写，转小写后仍能打开。
        var diskPath = file.Replace('\\', '/').ToLowerInvariant();
        if (!EarlyAccessEx6.IsSafeWindowsPathLength(diskPath) || Encoding.UTF8.GetByteCount(diskPath) >= MaxDiskPathBytes - 1)
        {
            target.SkippedLongPathCount++;
            return;
        }
        target.Files[gamePath] = diskPath;
        byte kind = gamePath.EndsWith(".mdl", StringComparison.Ordinal) ? LocalLoadMdl
            : gamePath.EndsWith(".tex", StringComparison.Ordinal) ? LocalLoadTex
            : gamePath.EndsWith(".scd", StringComparison.Ordinal) ? LocalLoadScd : (byte)0;
        if (kind != 0) target.LocalLoadCrc[EarlyAccessEx6.ComputeFileCrc64(Encoding.UTF8.GetBytes(diskPath))] = kind;
    }

    // 只在框架线程调用。
    private void SyncHookState()
    {
        if (disposed || !HooksReady) return;
        try
        {
            if (snapshot.Ex6Count > 0 || snapshot.MusicCount > 0)
            {
                // 由内向外开启：请求一旦被改指向磁盘，读取端和路径还原必须已经就位。
                createFileWHook!.Enable();
                loadMdlFileExternHook!.Enable();
                texHandleOnLoadHook!.Enable();
                soundOnLoadHook!.Enable();
                checkFileStateHook!.Enable();
                readSqPackHook!.Enable();
                getResourceSyncHook!.Enable();
                getResourceAsyncHook!.Enable();
            }
            else
            {
                getResourceSyncHook!.Disable();
                getResourceAsyncHook!.Disable();
                readSqPackHook!.Disable();
                // 已排队的异步读取可能还带着本类的指针标记，CreateFileW 与模型 / 贴图 / 音效钩子保持开启（未命中时直接放行）。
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
        if (IsCandidatePath(pPath))
        {
            byte* buffer = stackalloc byte[MaxGamePathBytes];
            if (TryRedirect(pPath, *pCategoryId, pGetResParams, buffer, out int newHash, out uint newCategory))
                return getResourceSyncHook!.Original(resourceManager, &newCategory, pResourceType, &newHash, buffer,
                    pGetResParams, file, line);
        }
        return getResourceSyncHook!.Original(resourceManager, pCategoryId, pResourceType, pResourceHash, pPath,
            pGetResParams, file, line);
    }

    private ResourceHandle* GetResourceAsyncDetour(ResourceManager* resourceManager, uint* pCategoryId, uint* pResourceType,
        int* pResourceHash, byte* pPath, GetResourceParameters* pGetResParams, byte hasHandleLock, byte* file, uint line)
    {
        if (IsCandidatePath(pPath))
        {
            byte* buffer = stackalloc byte[MaxGamePathBytes];
            if (TryRedirect(pPath, *pCategoryId, pGetResParams, buffer, out int newHash, out uint newCategory))
                return getResourceAsyncHook!.Original(resourceManager, &newCategory, pResourceType, &newHash, buffer,
                    pGetResParams, hasHandleLock, file, line);
        }
        return getResourceAsyncHook!.Original(resourceManager, pCategoryId, pResourceType, pResourceHash, pPath,
            pGetResParams, hasHandleLock, file, line);
    }

    // 零分配预检：绝大多数资源请求在这里就被放行。只看 bg* 与 mu*（8.0 曲子在 music/ 下）。
    private static bool IsCandidatePath(byte* pPath)
    {
        if (pPath == null) return false;
        byte c0 = (byte)(pPath[0] | 0x20);
        if (c0 != (byte)'b' && c0 != (byte)'m') return false;   // 先判首字节，空串不会读到结尾之后
        byte c1 = (byte)(pPath[1] | 0x20);
        return c0 == (byte)'b' ? c1 == (byte)'g' : c1 == (byte)'u';
    }

    // 命中时把以 \0 结尾的磁盘路径（或顶替用的客户端游戏路径）写入 buffer（长度 MaxGamePathBytes），并算出对应哈希与分类。
    private bool TryRedirect(byte* pPath, uint categoryId, GetResourceParameters* pGetResParams, byte* buffer, out int newHash,
        out uint newCategory)
    {
        newHash = 0;
        newCategory = categoryId;
        try
        {
            int length = 0;
            while (length < MaxGamePathBytes && pPath[length] != 0) length++;
            if (length == MaxGamePathBytes) return false;

            var gamePath = EarlyAccessEx6.NormalizeGamePath(Encoding.UTF8.GetString(pPath, length));
            var current = snapshot;
            if (!current.Files.TryGetValue(gamePath, out var diskPath))
                return TrySubstitute(gamePath, categoryId, pGetResParams, buffer, out newHash, out newCategory);
            if (!EarlyAccessEx6.ShouldRedirect(gamePath, isEx6Active(), redirectBgCommon(), current.NewBgCommon.Contains(gamePath)))
                return false;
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

    // 资产包里缺的 bg/ex6 文件改指向客户端里的替代路径，走原版 SqPack 读取（替代路径不存在时按普通加载失败处理）。
    private bool TrySubstitute(string gamePath, uint categoryId, GetResourceParameters* pGetResParams, byte* buffer,
        out int newHash, out uint newCategory)
    {
        newHash = 0;
        newCategory = categoryId;
        var substitute = EarlyAccessEx6.MissingFileSubstitute(gamePath);
        if (substitute == null) return false;

        // 分类 ID 里的扩展号决定读哪个 SqPack，必须随路径一起改，否则仍会去开不存在的 ex6 包。
        newCategory = EarlyAccessEx6.WithExpansionOf(categoryId, substitute);

        var destination = new Span<byte>(buffer, MaxGamePathBytes);
        int written = Encoding.UTF8.GetBytes(substitute, destination);
        destination[written] = 0;
        bool partial = pGetResParams != null && pGetResParams->IsPartialRead;
        newHash = EarlyAccessEx6.ComputeResourceHash(destination[..written],
            partial ? pGetResParams->SegmentOffset : 0u, partial ? pGetResParams->SegmentLength : 0u);
        if (Interlocked.Increment(ref substituteLogCount) <= 50)
            log.Information($"[HMSync] [EX6] 资产包缺 {gamePath}，改读 {substitute}（分类 {categoryId:X8} → {newCategory:X8}）。");
        return true;
    }

    private int substituteLogCount;

    private byte ReadSqPackDetour(nint resourceManager, SeFileDescriptor* fileDescriptor, int priority, bool isSync)
    {
        try
        {
            if (fileDescriptor != null && fileDescriptor->ResourceHandle != null)
            {
                // 文件名存放在 ResourceHandle 里，整个加载过程中都有效，指针标记直接指向它。
                var fileName = fileDescriptor->ResourceHandle->FileName.AsSpan();
                if (IsOwnDiskPath(fileName))
                {
                    fileDescriptor->FileMode = LoadUnpackedResource;
                    var namePtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(fileName));

                    // 游戏的 ReadFile 从 FileDescriptor + 0x21 读 UTF-16 路径，即这里的 fd + 0x11。
                    char* fd = stackalloc char[DescriptorPathOffset + PathMarkerBytes / 2 + 2];
                    new Span<char>(fd, DescriptorPathOffset).Clear();
                    WritePathMarker(fd + DescriptorPathOffset, namePtr, fileName.Length);
                    fileDescriptor->FileDescriptor = (byte*)fd + 1;
                    WritePathMarker(&fileDescriptor->Utf16FileName, namePtr, fileName.Length);

                    return readFile(resourceManager, fileDescriptor, priority, isSync ? (byte)1 : (byte)0);
                }
            }
        }
        catch (Exception ex)
        {
            LogDetourError("ReadSqPack", ex);
        }
        return readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
    }

    // 只认本资产根目录下的 bg/ex6/、bgcommon/ 与 8.0 曲子，其他盘符路径（Penumbra 的 Mod 文件）一律放行。
    // 不在这里判断是否身处 8.0 地图：能走到这里的路径都是此前改指向过的，离图后才读到也必须按散装文件读。
    private bool IsOwnDiskPath(ReadOnlySpan<byte> fileName)
    {
        if (fileName.Length < 3 || fileName.Length > MaxDiskPathBytes
            || fileName[1] != (byte)':' || (fileName[2] != (byte)'\\' && fileName[2] != (byte)'/'))
            return false;

        var current = snapshot;
        if (current.RootPrefixLower == null && current.CachePrefixLower == null) return false;

        var path = Encoding.UTF8.GetString(fileName).Replace('\\', '/').ToLowerInvariant();
        if (current.RootPrefixLower is { } prefix && path.StartsWith(prefix, StringComparison.Ordinal))
            return EarlyAccessEx6.ShouldRedirect(path[prefix.Length..], inEx6Stage: true, redirectBgCommon: true);
        // 插件缓存目录按游戏路径存放 Benchmark 曲子与过滤后的 bg/ex6 LGB。
        if (current.CachePrefixLower is { } cachePrefix && path.StartsWith(cachePrefix, StringComparison.Ordinal))
            return EarlyAccessEx6.ShouldRedirect(path[cachePrefix.Length..], inEx6Stage: true, redirectBgCommon: true);
        return false;
    }

    private static void WritePathMarker(char* buffer, byte* address, int length)
    {
        buffer[0] = PathMarkerPrefix;
        var bytes = (byte*)buffer;
        new Span<byte>(bytes + 2, PathMarkerBytes - 4).Fill(0xFF);
        ulong value = (ulong)address;
        for (int i = 0; i < 8; i++) bytes[2 + i * 2] = (byte)(value >> (i * 8));
        uint len = (uint)length;
        for (int i = 0; i < 4; i++) bytes[18 + i * 2] = (byte)(len >> (i * 8));
        bytes[PathMarkerBytes - 2] = 0;
        bytes[PathMarkerBytes - 1] = 0;
    }

    private static bool TryReadPathMarker(char* buffer, out byte* address, out int length)
    {
        address = null;
        length = 0;
        if (buffer == null || buffer[0] != PathMarkerPrefix) return false;
        var bytes = (byte*)buffer;
        ulong value = 0;
        for (int i = 0; i < 8; i++) value |= (ulong)bytes[2 + i * 2] << (i * 8);
        uint len = 0;
        for (int i = 0; i < 4; i++) len |= (uint)bytes[18 + i * 2] << (i * 8);
        if (value == 0 || len == 0 || len > MaxDiskPathBytes) return false;
        address = (byte*)value;
        length = (int)len;
        return true;
    }

    private nint CreateFileWDetour(char* fileName, uint access, uint shareMode, nint security, uint creation, uint flags,
        nint template)
    {
        if (TryReadPathMarker(fileName, out var address, out var length))
        {
            try
            {
                var buffer = (char*)createFileBuffers.Value;
                var span = new Span<char>(buffer + LongPathPrefixChars, CreateFileBufferChars - LongPathPrefixChars - 1);
                int written = Encoding.UTF8.GetChars(new ReadOnlySpan<byte>(address, length), span);
                for (int i = 0; i < written; i++)
                    if (span[i] == '/') span[i] = '\\';
                span[written] = '\0';
                var handle = createFileWHook!.Original(buffer, access, shareMode, security, creation, flags, template);
                // 调用方失败时要读 GetLastError，返回托管代码前保住它。
                Marshal.SetLastSystemError(Marshal.GetLastSystemError());
                return handle;
            }
            catch (Exception ex)
            {
                LogDetourError("CreateFileW", ex);
            }
        }
        return createFileWHook!.Original(fileName, access, shareMode, security, creation, flags, template);
    }

    private nint CheckFileStateDetour(nint unk, ulong crc64)
    {
        if (snapshot.LocalLoadCrc.TryGetValue(crc64, out var kind))
        {
            if (kind == LocalLoadMdl) return LocalModelFlag;
            // 贴图、音效的调用方已被内联，没法用标记；返回空让原函数失败，再由外层 OnLoad 钩子改调本地加载。
            pendingLocalLoad.Value = kind;
            return nint.Zero;
        }
        return checkFileStateHook!.Original(unk, crc64);
    }

    private byte LoadMdlFileExternDetour(ResourceHandle* handle, nint unk1, byte unk2, nint flag)
        => flag == LocalModelFlag
            ? loadMdlFileLocal(handle, unk1, unk2)
            : loadMdlFileExternHook!.Original(handle, unk1, unk2, flag);

    private byte TexHandleOnLoadDetour(ResourceHandle* handle, SeFileDescriptor* descriptor, byte unk)
    {
        // 标记只在本次调用内有效，先清掉别处残留的，避免误把 SqPack 文件改走本地加载。
        pendingLocalLoad.Value = 0;
        var ret = texHandleOnLoadHook!.Original(handle, descriptor, unk);
        if (pendingLocalLoad.Value != LocalLoadTex) return ret;

        pendingLocalLoad.Value = 0;
        ret = loadTexFileLocal(handle, 0, descriptor, unk);   // LOD 取 0（完整分辨率）
        texHandleUpdateCategory(handle);
        return ret;
    }

    private byte SoundOnLoadDetour(ResourceHandle* handle, SeFileDescriptor* descriptor, byte unk)
    {
        pendingLocalLoad.Value = 0;
        var ret = soundOnLoadHook!.Original(handle, descriptor, unk);
        if (pendingLocalLoad.Value != LocalLoadScd) return ret;

        pendingLocalLoad.Value = 0;
        return loadScdFileLocal(handle, descriptor, unk);
    }

    private static nint AllocCreateFileBuffer()
    {
        var buffer = (char*)Marshal.AllocHGlobal(CreateFileBufferChars * sizeof(char));
        buffer[0] = '\\';
        buffer[1] = '\\';
        buffer[2] = '?';
        buffer[3] = '\\';
        buffer[4] = '\0';
        return (nint)buffer;
    }

    private void LogDetourError(string where, Exception ex)
    {
        if (Interlocked.Increment(ref loggedErrors) <= MaxLoggedErrors)
            log.Error(ex, "[HMSync] [EX6] " + where + " 重定向出错，已回退原始读取。");
    }

    // 构造失败时调用一次，Dispose 时还会再调用一次。
    private void DisposeHooks()
    {
        if (hooksDisposed) return;
        hooksDisposed = true;
        getResourceSyncHook?.Dispose();
        getResourceAsyncHook?.Dispose();
        readSqPackHook?.Dispose();
        createFileWHook?.Dispose();
        checkFileStateHook?.Dispose();
        loadMdlFileExternHook?.Dispose();
        texHandleOnLoadHook?.Dispose();
        soundOnLoadHook?.Dispose();
        pendingLocalLoad.Dispose();
        foreach (var buffer in createFileBuffers.Values)
            Marshal.FreeHGlobal(buffer);
        createFileBuffers.Dispose();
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
