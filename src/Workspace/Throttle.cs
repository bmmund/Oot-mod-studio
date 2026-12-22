using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace OotModStudio.Workspace;

/// The one place that says how many threads background work may use, so the app stays usable on a 2-core PC with a
/// hard disk. Every <c>Parallel.*</c> and background loop asks here instead of using <see cref="Environment.ProcessorCount"/>.
///   - <see cref="Cpu"/>: work that computes (decoding, mesh maths): one core left for the window, at most 6
///     (2 on a PC with less than 8 GB of RAM, where each thread's buffers count).
///   - <see cref="Disk"/>: work that reads many files: 1 thread when they are on a hard disk (more threads only make
///     the head seek between them), else at most 4.
///   - <see cref="Background(Action, CancellationToken)"/>: runs work below the window's priority, so a long check
///     never makes clicks wait.
/// DOTNET_PROCESSOR_COUNT (the runtime's own setting) is honoured, which is how the 2-CPU simulation runs.
public static class Throttle
{
    /// Logical processors the process may use.
    public static int Processors => Environment.ProcessorCount;

    /// Less than 8 GB of RAM: fewer threads at once, and smaller caches (<see cref="MemoryBudget"/>).
    public static bool LowMemory => TotalMemory < (8L << 30) - (512L << 20);   // "8 GB" machines report a little under 8

    /// The RAM the process can count on (the GC's view: physical memory, or a container limit).
    public static long TotalMemory
    {
        get
        {
            long b = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return b > 0 ? b : 8L << 30;
        }
    }

    /// Threads for CPU-bound work: ProcessorCount − 1, between 1 and 6 (2 with little RAM).
    public static int Cpu => CpuFor(Processors, LowMemory);

    internal static int CpuFor(int processors, bool lowMemory) => Math.Clamp(processors - 1, 1, lowMemory ? 2 : 6);

    /// Threads for work that reads files from where <paramref name="path"/> is: 1 on a hard disk, else
    /// ProcessorCount − 1 between 1 and 4. A null or unknown path counts as a hard disk (the safe side).
    public static int Disk(string? path) => DiskFor(Processors, IsHardDisk(path));

    internal static int DiskFor(int processors, bool hardDisk) => hardDisk ? 1 : Math.Clamp(processors - 1, 1, 4);

    /// <see cref="ParallelOptions"/> for CPU-bound work.
    public static ParallelOptions CpuOptions(CancellationToken ct = default) => new() { MaxDegreeOfParallelism = Cpu, CancellationToken = ct };

    /// Threads for jobs that each hold about a gigabyte (re-fitting a whole animation set): at most 3, so a build stays within ordinary RAM.
    public static int Heavy => Math.Min(Cpu, 3);

    /// <see cref="ParallelOptions"/> for <see cref="Heavy"/> work.
    public static ParallelOptions HeavyOptions(CancellationToken ct = default) => new() { MaxDegreeOfParallelism = Heavy, CancellationToken = ct };

    /// <see cref="ParallelOptions"/> for reading the files under <paramref name="path"/>.
    public static ParallelOptions DiskOptions(string? path, CancellationToken ct = default) => new() { MaxDegreeOfParallelism = Disk(path), CancellationToken = ct };

    /// A memory budget for a cache: <paramref name="share"/> of the RAM (1/16 → RAM/16), between
    /// <paramref name="min"/> and <paramref name="max"/> bytes.
    public static long MemoryBudget(int share, long min, long max) => Math.Clamp(TotalMemory / Math.Max(1, share), min, max);

    // ------------------------------------------------------------------ hard disk or not

    static readonly ConcurrentDictionary<string, bool> Volumes = new(StringComparer.OrdinalIgnoreCase);

    /// Tests set it to say what kind of disk every path is on (null: ask Windows).
    internal static bool? HardDiskForTests;

    /// True when <paramref name="path"/> is on a rotating disk (Windows reports a seek penalty for its volume), on a
    /// network share, or can't be told. Asked once per drive.
    public static bool IsHardDisk(string? path)
    {
        if (HardDiskForTests is { } forced) return forced;
        if (string.IsNullOrWhiteSpace(path)) return true;
        string? root;
        try { root = Path.GetPathRoot(Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        if (string.IsNullOrEmpty(root)) return true;
        return Volumes.GetOrAdd(root, SeekPenalty);
    }

    static bool SeekPenalty(string root) => OperatingSystem.IsWindows() && SeekPenaltyWindows(root);

    [SupportedOSPlatform("windows")]
    static bool SeekPenaltyWindows(string root)
    {
        // a UNC share (\\server\share\) is as slow to seek as a hard disk from here
        if (root.StartsWith(@"\\", StringComparison.Ordinal) || root.Length < 2 || root[1] != ':') return true;
        try
        {
            // no access rights are needed to ask a volume what it is
            using var h = CreateFile($@"\\.\{root[0]}:", 0, 3 /* share read|write */, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);
            if (h.IsInvalid) return true;
            var query = new StoragePropertyQuery { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 };
            var answer = new DeviceSeekPenaltyDescriptor();
            if (!DeviceIoControl(h, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref query, Marshal.SizeOf<StoragePropertyQuery>(),
                                 ref answer, Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(), out _, IntPtr.Zero))
                return true;   // a RAM disk or a virtual drive that doesn't say: treated as slow
            return answer.IncursSeekPenalty != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException) { return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StoragePropertyQuery { public uint PropertyId; public uint QueryType; public byte AdditionalParameters; }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceSeekPenaltyDescriptor { public uint Version; public uint Size; [MarshalAs(UnmanagedType.U1)] public byte IncursSeekPenalty; }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref StoragePropertyQuery inBuf, int inSize,
                                       ref DeviceSeekPenaltyDescriptor outBuf, int outSize, out int returned, IntPtr overlapped);

    // ------------------------------------------------------------------ below the window's priority

    /// Runs <paramref name="work"/> on a pool thread at below-normal priority (put back afterwards).
    public static Task Background(Action work, CancellationToken ct = default) =>
        Task.Run(() => { using (Lowered()) work(); }, ct);

    /// Runs <paramref name="work"/> on a pool thread at below-normal priority (put back afterwards).
    public static Task<T> Background<T>(Func<T> work, CancellationToken ct = default) =>
        Task.Run(() => { using (Lowered()) return work(); }, ct);

    /// Lowers the calling thread's priority until disposed (for work already on a background thread).
    public static IDisposable Lowered() => new Priority(ThreadPriority.BelowNormal);

    sealed class Priority : IDisposable
    {
        readonly Thread _thread = Thread.CurrentThread;
        readonly ThreadPriority _was;
        public Priority(ThreadPriority p) { _was = _thread.Priority; try { _thread.Priority = p; } catch (ThreadStateException) { } }
        public void Dispose() { try { _thread.Priority = _was; } catch (ThreadStateException) { } }
    }
}
