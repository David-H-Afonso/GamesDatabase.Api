using System.Diagnostics;
using System.Globalization;

namespace GamesDatabase.Api.Infrastructure.Diagnostics;

internal sealed class ProcessMemoryDiagnostics(ILogger<ProcessMemoryDiagnostics> logger) : BackgroundService
{
    private const long MiB = 1024 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var process = Process.GetCurrentProcess();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        long lastRssMiB = 0;
        long? lastLog = null;
        var wasUnderPressure = false;

        do
        {
            process.Refresh();
            var rssMiB = process.WorkingSet64 / MiB;
            var (hostAvailableMiB, hostSwapFreeMiB) = ReadLinuxMemory();
            var underPressure = hostAvailableMiB is < 512;
            var elapsed = lastLog is { } stamp ? Stopwatch.GetElapsedTime(stamp) : TimeSpan.MaxValue;
            var grew = rssMiB - lastRssMiB >= 256;
            if (elapsed < TimeSpan.FromMinutes(15) && !grew && underPressure == wasUnderPressure &&
                (!underPressure || elapsed < TimeSpan.FromMinutes(5))) continue;

            var gc = GC.GetGCMemoryInfo();
            logger.Log(underPressure ? LogLevel.Warning : LogLevel.Information,
                "Process memory: RSS {RssMiB} MiB ({RssChangeMiB} MiB since last log), managed estimate {ManagedMiB} MiB, GC committed at last collection {GcCommittedMiB} MiB, host available {HostAvailableMiB} MiB, host free swap {HostSwapFreeMiB} MiB, queued ThreadPool work {PendingThreadPoolItems}",
                rssMiB, lastLog.HasValue ? rssMiB - lastRssMiB : 0, GC.GetTotalMemory(forceFullCollection: false) / MiB,
                gc.TotalCommittedBytes / MiB, hostAvailableMiB, hostSwapFreeMiB, ThreadPool.PendingWorkItemCount);
            lastRssMiB = rssMiB;
            lastLog = Stopwatch.GetTimestamp();
            wasUnderPressure = underPressure;
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static (long? AvailableMiB, long? SwapFreeMiB) ReadLinuxMemory()
    {
        if (!OperatingSystem.IsLinux()) return (null, null);
        long? available = null, swapFree = null;
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) available = ParseMiB(line.AsSpan("MemAvailable:".Length));
                if (line.StartsWith("SwapFree:", StringComparison.Ordinal)) swapFree = ParseMiB(line.AsSpan("SwapFree:".Length));
                if (available.HasValue && swapFree.HasValue) break;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return (available, swapFree);
    }

    private static long? ParseMiB(ReadOnlySpan<char> value) =>
        value.EndsWith(" kB", StringComparison.Ordinal) && long.TryParse(value[..^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kib)
            ? kib / 1024 : null;
}
