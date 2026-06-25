using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FmLivePoc;

internal static class Program
{
    private const int DefaultMaxMegabytes = 1024;
    private const int DefaultMaxHits = 20;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintHelp();
            return 0;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "inspect" => Inspect(args.Skip(1).ToArray()),
                "scan" => Scan(args.Skip(1).ToArray()),
                "watch" => await WatchAsync(args.Skip(1).ToArray()),
                "screen-export" => await ScreenExportAsync(args.Skip(1).ToArray()),
                _ => Fail($"Unknown command '{args[0]}'. Run with --help for usage.")
            };
        }
        catch (ArgumentException exception)
        {
            return Fail(exception.Message);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Unexpected error: {exception.Message}");
            return 1;
        }
    }

    private static int Inspect(string[] args)
    {
        if (args.Length != 1)
        {
            throw new ArgumentException("Usage: inspect <FM26 installation directory>");
        }

        string root = Path.GetFullPath(args[0].Trim('"'));
        if (!Directory.Exists(root))
        {
            throw new ArgumentException($"Directory does not exist: {root}");
        }

        string? unityPlayer = FindFirst(root, "UnityPlayer.dll", 3);
        string? gameAssembly = FindFirst(root, "GameAssembly.dll", 3);
        string? managedAssembly = FindFirst(root, "Assembly-CSharp.dll", 5);
        string? metadata = FindFirst(root, "global-metadata.dat", 6);

        Console.WriteLine($"Installation: {root}");
        PrintArtifact("Unity player", unityPlayer);
        PrintArtifact("IL2CPP native assembly", gameAssembly);
        PrintArtifact("IL2CPP metadata", metadata);
        PrintArtifact("Managed game assembly", managedAssembly);

        if (gameAssembly is not null && metadata is not null)
        {
            Console.WriteLine("Backend: IL2CPP (high confidence)");
            Console.WriteLine("Next step: derive typed runtime objects from this exact build's IL2CPP metadata.");
        }
        else if (managedAssembly is not null)
        {
            Console.WriteLine("Backend: Mono/managed Unity (high confidence)");
            Console.WriteLine("Next step: inspect managed types and build a version-specific read-only plugin.");
        }
        else if (unityPlayer is not null)
        {
            Console.WriteLine("Backend: Unity detected, scripting backend not identified.");
        }
        else
        {
            Console.WriteLine("Backend: no standard Unity artifacts found. Check that this is the game root.");
            return 2;
        }

        return 0;
    }

    private static int Scan(string[] args)
    {
        ScanOptions options = ParseScanOptions(args, allowInterval: false);
        using Process process = FindProcess(options.ProcessSelector);
        ScanResult result = ProcessMemoryScanner.Scan(process, options.Text, options.MaxMegabytes, options.MaxHits);
        PrintScanResult(process, options.Text, result);
        return result.Hits.Count > 0 ? 0 : 3;
    }

    private static async Task<int> WatchAsync(string[] args)
    {
        ScanOptions options = ParseScanOptions(args, allowInterval: true);
        Console.WriteLine("Press Ctrl+C to stop.");

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using Process process = FindProcess(options.ProcessSelector);
                ScanResult result = ProcessMemoryScanner.Scan(process, options.Text, options.MaxMegabytes, options.MaxHits);
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] PID {process.Id}: {result.Hits.Count} hit(s), " +
                                  $"{result.BytesRead / 1024 / 1024:N0} MiB read");
                foreach (MemoryHit hit in result.Hits)
                {
                    Console.WriteLine($"  {hit.Encoding,-7} 0x{hit.Address:X}");
                }
            }
            catch (ArgumentException exception)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {exception.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(options.IntervalSeconds), cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return 0;
    }

    private static async Task<int> ScreenExportAsync(string[] args)
    {
        string? processSelector = null;
        string outputPath = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "players.json"));
        string tableSelector = "auto";
        int timeoutSeconds = 30;

        for (int i = 0; i < args.Length; i++)
        {
            string value = RequireValue(args, ref i);
            switch (args[i - 1].ToLowerInvariant())
            {
                case "--process": processSelector = value; break;
                case "--output": outputPath = Path.GetFullPath(value); break;
                case "--table":
                    tableSelector = value.ToLowerInvariant();
                    if (tableSelector is not ("auto" or "shortlist"))
                    {
                        throw new ArgumentException("--table must be 'auto' or 'shortlist'.");
                    }
                    break;
                case "--timeout": timeoutSeconds = ParsePositive(value, "--timeout"); break;
                default: throw new ArgumentException($"Unknown option '{args[i - 1]}'.");
            }
        }

        using (Process process = FindProcess(processSelector))
        {
            Console.WriteLine($"FM process: {process.ProcessName} (PID {process.Id})");
        }

        string bridgeDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Sports Interactive",
            "Football Manager 2026",
            "FmLiveBridge");
        Directory.CreateDirectory(bridgeDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        string requestId = Guid.NewGuid().ToString("N");
        string requestPath = Path.Combine(bridgeDirectory, "export.request");
        string temporaryRequest = Path.Combine(bridgeDirectory, $"export.{requestId}.tmp");
        await File.WriteAllLinesAsync(
            temporaryRequest,
            [requestId, outputPath, tableSelector],
            new UTF8Encoding(false));
        File.Move(temporaryRequest, requestPath, overwrite: true);

        Console.WriteLine("Export requested from the active FM26 player table...");
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
            if (!File.Exists(outputPath))
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("requestId", out JsonElement id) || id.GetString() != requestId)
                {
                    continue;
                }

                if (root.TryGetProperty("error", out JsonElement error))
                {
                    Console.Error.WriteLine($"FM26 export failed: {error.GetString()}");
                    return 4;
                }

                int count = root.GetProperty("count").GetInt32();
                Console.WriteLine($"Exported {count} player name(s) to {outputPath}");
                return 0;
            }
            catch (JsonException)
            {
                // The plugin replaces the file atomically, but tolerate external file watchers.
            }
            catch (IOException)
            {
            }
        }

        try
        {
            if (File.Exists(requestPath) && File.ReadLines(requestPath).FirstOrDefault() == requestId)
            {
                File.Delete(requestPath);
            }
        }
        catch (IOException)
        {
        }

        Console.Error.WriteLine(
            $"Timed out after {timeoutSeconds} seconds. Restart FM26 after installing the plugin and check BepInEx\\LogOutput.log.");
        return 5;
    }

    private static ScanOptions ParseScanOptions(string[] args, bool allowInterval)
    {
        string? selector = null;
        string? text = null;
        int maxMegabytes = DefaultMaxMegabytes;
        int maxHits = DefaultMaxHits;
        int intervalSeconds = 3;

        for (int i = 0; i < args.Length; i++)
        {
            string value = RequireValue(args, ref i);
            switch (args[i - 1].ToLowerInvariant())
            {
                case "--process": selector = value; break;
                case "--text": text = value; break;
                case "--max-mb": maxMegabytes = ParsePositive(value, "--max-mb"); break;
                case "--hits": maxHits = ParsePositive(value, "--hits"); break;
                case "--interval" when allowInterval:
                    intervalSeconds = ParsePositive(value, "--interval");
                    break;
                default:
                    throw new ArgumentException($"Unknown or incomplete option '{args[i - 1]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("--text is required and must contain the exact text to find.");
        }

        return new ScanOptions(selector, text, maxMegabytes, maxHits, intervalSeconds);
    }

    private static string RequireValue(string[] args, ref int index)
    {
        string option = args[index];
        if (!option.StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length)
        {
            throw new ArgumentException($"Expected a value after '{option}'.");
        }

        index++;
        return args[index];
    }

    private static int ParsePositive(string value, string option) =>
        int.TryParse(value, out int parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"{option} must be a positive integer.");

    private static Process FindProcess(string? selector)
    {
        Process[] candidates = Process.GetProcesses();
        if (int.TryParse(selector, out int pid))
        {
            return candidates.FirstOrDefault(process => process.Id == pid)
                   ?? throw new ArgumentException($"No running process has PID {pid}.");
        }

        string[] names = string.IsNullOrWhiteSpace(selector)
            ? ["fm", "football manager 26", "footballmanager26"]
            : [Path.GetFileNameWithoutExtension(selector)];

        Process? match = candidates.FirstOrDefault(process =>
            names.Any(name => process.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            ?? candidates.FirstOrDefault(process =>
                names.Any(name => process.ProcessName.Contains(name, StringComparison.OrdinalIgnoreCase)));

        if (match is null)
        {
            string requested = selector ?? "FM26 (automatic detection)";
            throw new ArgumentException($"Could not find a running process matching '{requested}'.");
        }

        foreach (Process candidate in candidates)
        {
            if (candidate.Id != match.Id)
            {
                candidate.Dispose();
            }
        }

        return match;
    }

    private static string? FindFirst(string root, string fileName, int maxDepth)
    {
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((root, 0));

        while (pending.TryDequeue(out var item))
        {
            try
            {
                string candidate = Path.Combine(item.Path, fileName);
                if (File.Exists(candidate)) return candidate;
                if (item.Depth >= maxDepth) continue;
                foreach (string directory in Directory.EnumerateDirectories(item.Path))
                {
                    pending.Enqueue((directory, item.Depth + 1));
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Skip protected subdirectories inside a user-selected root.
            }
        }

        return null;
    }

    private static void PrintArtifact(string label, string? path) =>
        Console.WriteLine($"{label}: {(path is null ? "not found" : path)}");

    private static void PrintScanResult(Process process, string text, ScanResult result)
    {
        Console.WriteLine($"Process: {process.ProcessName} (PID {process.Id})");
        Console.WriteLine($"Needle: {text}");
        Console.WriteLine($"Readable data scanned: {result.BytesRead / 1024 / 1024:N1} MiB");
        Console.WriteLine($"Hits: {result.Hits.Count}");
        foreach (MemoryHit hit in result.Hits)
        {
            Console.WriteLine($"  {hit.Encoding,-7} 0x{hit.Address:X}");
        }

        if (result.Hits.Count == 0)
        {
            Console.WriteLine("No match. Use a longer, distinctive string visible in-game and increase --max-mb if needed.");
        }
    }

    private static bool IsHelp(string value) => value is "-h" or "--help" or "help";

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            FM Live PoC - read-only Unity/process probe for Football Manager 26

            Commands:
              inspect <game-directory>
              scan  [--process <name-or-pid>] --text <exact-text> [--max-mb 1024] [--hits 20]
              watch [--process <name-or-pid>] --text <exact-text> [--max-mb 1024] [--hits 20] [--interval 3]
              screen-export [--process <name-or-pid>] [--output players.json] [--table auto|shortlist] [--timeout 30]

            Examples:
              FmLivePoc inspect "C:\Program Files (x86)\Steam\steamapps\common\Football Manager 26"
              FmLivePoc scan --process fm --text "Viktor Gyokeres"
              FmLivePoc watch --process 12345 --text "FC Copenhagen" --interval 5
              FmLivePoc screen-export --process fm --output .\players.json
              FmLivePoc screen-export --table shortlist --output .\shortlist.json
            """);
    }

    private sealed record ScanOptions(
        string? ProcessSelector,
        string Text,
        int MaxMegabytes,
        int MaxHits,
        int IntervalSeconds);
}

internal static class ProcessMemoryScanner
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const int ChunkSize = 1024 * 1024;

    public static ScanResult Scan(Process process, string text, int maxMegabytes, int maxHits)
    {
        using SafeProcessHandle handle = NativeMethods.OpenProcess(
            ProcessQueryInformation | ProcessVmRead, false, process.Id);
        if (handle.IsInvalid)
        {
            throw new InvalidOperationException(
                $"Windows denied read access to PID {process.Id} (error {Marshal.GetLastWin32Error()}). " +
                "Confirm the process and PoC use the same Windows account; try an elevated terminal only if necessary.");
        }

        NativeMethods.GetNativeSystemInfo(out SystemInfo systemInfo);
        ulong address = (ulong)systemInfo.MinimumApplicationAddress.ToInt64();
        ulong maximumAddress = (ulong)systemInfo.MaximumApplicationAddress.ToInt64();
        long byteBudget = (long)maxMegabytes * 1024 * 1024;
        long bytesReadTotal = 0;
        var hits = new List<MemoryHit>();
        var patterns = new[]
        {
            new SearchPattern("UTF-8", Encoding.UTF8.GetBytes(text)),
            new SearchPattern("UTF-16", Encoding.Unicode.GetBytes(text))
        };

        while (address < maximumAddress && bytesReadTotal < byteBudget && hits.Count < maxHits)
        {
            nuint querySize = NativeMethods.VirtualQueryEx(
                handle, (nint)address, out MemoryBasicInformation region,
                (nuint)Marshal.SizeOf<MemoryBasicInformation>());
            if (querySize == 0) break;

            ulong baseAddress = (ulong)region.BaseAddress.ToInt64();
            ulong regionSize = region.RegionSize.ToUInt64();
            ulong nextAddress = baseAddress + regionSize;

            if (region.State == MemCommit && IsReadable(region.Protect) && regionSize > 0)
            {
                long allowed = Math.Min((long)Math.Min(regionSize, long.MaxValue), byteBudget - bytesReadTotal);
                ScanRegion(handle, baseAddress, allowed, patterns, maxHits, hits, ref bytesReadTotal);
            }

            if (nextAddress <= address) break;
            address = nextAddress;
        }

        return new ScanResult(hits, bytesReadTotal);
    }

    private static void ScanRegion(
        SafeProcessHandle handle,
        ulong baseAddress,
        long length,
        SearchPattern[] patterns,
        int maxHits,
        List<MemoryHit> hits,
        ref long bytesReadTotal)
    {
        int overlapSize = patterns.Max(pattern => pattern.Bytes.Length) - 1;
        byte[] overlap = [];
        long offset = 0;

        while (offset < length && hits.Count < maxHits)
        {
            int requested = (int)Math.Min(ChunkSize, length - offset);
            byte[] buffer = new byte[requested];
            if (!NativeMethods.ReadProcessMemory(handle, (nint)(baseAddress + (ulong)offset), buffer,
                    (nuint)requested, out nuint read) || read == 0)
            {
                offset += requested;
                overlap = [];
                continue;
            }

            int readCount = checked((int)read);
            bytesReadTotal += readCount;
            byte[] searchable = new byte[overlap.Length + readCount];
            overlap.CopyTo(searchable, 0);
            Buffer.BlockCopy(buffer, 0, searchable, overlap.Length, readCount);
            ulong searchableAddress = baseAddress + (ulong)offset - (ulong)overlap.Length;

            foreach (SearchPattern pattern in patterns)
            {
                int start = 0;
                while (start <= searchable.Length - pattern.Bytes.Length && hits.Count < maxHits)
                {
                    int relative = searchable.AsSpan(start).IndexOf(pattern.Bytes);
                    if (relative < 0) break;
                    int index = start + relative;
                    hits.Add(new MemoryHit(searchableAddress + (ulong)index, pattern.Name));
                    start = index + Math.Max(1, pattern.Bytes.Length);
                }
            }

            int keep = Math.Min(overlapSize, searchable.Length);
            overlap = searchable.AsSpan(searchable.Length - keep, keep).ToArray();
            offset += readCount;
        }
    }

    private static bool IsReadable(uint protection) =>
        (protection & PageGuard) == 0 && (protection & PageNoAccess) == 0 && protection != 0;

    private sealed record SearchPattern(string Name, byte[] Bytes);
}

internal sealed record MemoryHit(ulong Address, string Encoding);
internal sealed record ScanResult(IReadOnlyList<MemoryHit> Hits, long BytesRead);

[StructLayout(LayoutKind.Sequential)]
internal struct MemoryBasicInformation
{
    public nint BaseAddress;
    public nint AllocationBase;
    public uint AllocationProtect;
    public ushort PartitionId;
    public nuint RegionSize;
    public uint State;
    public uint Protect;
    public uint Type;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SystemInfo
{
    public ushort ProcessorArchitecture;
    public ushort Reserved;
    public uint PageSize;
    public nint MinimumApplicationAddress;
    public nint MaximumApplicationAddress;
    public nuint ActiveProcessorMask;
    public uint NumberOfProcessors;
    public uint ProcessorType;
    public uint AllocationGranularity;
    public ushort ProcessorLevel;
    public ushort ProcessorRevision;
}

internal sealed class SafeProcessHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
{
    private SafeProcessHandle() : base(true) { }
    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
}

internal static partial class NativeMethods
{
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ReadProcessMemory(
        SafeProcessHandle process,
        nint baseAddress,
        [Out] byte[] buffer,
        nuint size,
        out nuint bytesRead);

    [DllImport("kernel32.dll")]
    internal static extern nuint VirtualQueryEx(
        SafeProcessHandle process,
        nint address,
        out MemoryBasicInformation buffer,
        nuint length);

    [DllImport("kernel32.dll")]
    internal static extern void GetNativeSystemInfo(out SystemInfo systemInfo);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(nint handle);
}
