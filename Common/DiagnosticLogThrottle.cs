using System.Diagnostics;

namespace GamesDatabase.Api.Common;

internal sealed class DiagnosticLogThrottle
{
    private readonly object gate = new();
    private long? lastLogged;
    private long suppressed;

    public bool TryLog(out long suppressedSinceLastLog)
    {
        lock (gate)
        {
            var now = Stopwatch.GetTimestamp();
            suppressedSinceLastLog = 0;
            if (lastLogged is { } last && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1))
            {
                suppressed++;
                return false;
            }

            lastLogged = now;
            suppressedSinceLastLog = suppressed;
            suppressed = 0;
            return true;
        }
    }
}
