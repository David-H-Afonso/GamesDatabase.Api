using System.Diagnostics;

namespace GamesDatabase.Api.Application.Services;

/// <summary>How much one operation may download in total. Every image keeps its own size and time limits.</summary>
public sealed class ExportMediaBudget(TimeSpan duration, long bytes, TimeSpan patience)
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private long consumed;
    private TimeSpan unanswered;

    /// <summary>A ZIP is built in memory while someone waits for it.</summary>
    public static ExportMediaBudget ForArchive() => new(TimeSpan.FromMinutes(2), 128L * 1024 * 1024, TimeSpan.FromMinutes(2));

    /// <summary>
    /// A copy to the storage saves each image as it arrives, so a whole library fits. It gives up early
    /// only when nothing has answered for two minutes, as happens without a connection.
    /// </summary>
    public static ExportMediaBudget ForStorage() => new(TimeSpan.FromHours(1), 4L * 1024 * 1024 * 1024, TimeSpan.FromMinutes(2));

    public bool IsSpent => Remaining <= TimeSpan.Zero || consumed >= bytes || unanswered >= patience;
    public TimeSpan Remaining => duration - elapsed.Elapsed;

    /// <summary>False when these bytes no longer fit.</summary>
    public bool TryConsume(int count) => (consumed += count) <= bytes;
    public void Answered() => unanswered = TimeSpan.Zero;
    public void Unanswered(TimeSpan waited) => unanswered += waited;
}
