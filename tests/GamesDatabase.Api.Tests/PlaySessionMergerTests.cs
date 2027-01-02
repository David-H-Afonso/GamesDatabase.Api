using GamesDatabase.Api.Application.Services;
using Xunit;
using R = GamesDatabase.Api.Application.Services.PlaySessionMerger.Record;

namespace GamesDatabase.Api.Tests;

public sealed class PlaySessionMergerTests
{
    private static R Rec(long start, long? end, long seconds, string source = "steam", int game = 1, int user = 1) =>
        new(user, game, source, start, end, seconds);

    [Fact]
    public void Same_evening_and_partial_overlap_are_counted_once()
    {
        var merged = Assert.Single(PlaySessionMerger.Merge([Rec(0, 3600, 3600), Rec(1800, 5400, 3600, "playnite")]));
        Assert.Equal(5400, merged.Seconds);
        Assert.Equal(2, merged.Records.Count);
    }

    [Fact]
    public void Long_reliable_record_bridges_two_short_records()
    {
        var merged = Assert.Single(PlaySessionMerger.Merge([Rec(0, 10000, 10000), Rec(100, 1000, 900), Rec(8000, 9000, 1000)]));
        Assert.Equal(10000, merged.Seconds);
    }

    [Fact]
    public void Touching_records_do_not_join_and_single_duration_is_preserved()
    {
        var merged = PlaySessionMerger.Merge([Rec(0, 100, 80), Rec(100, 200, 90)]);
        Assert.Equal(2, merged.Count);
        Assert.Equal(170, merged.Sum(x => x.Seconds));
    }

    [Fact]
    public void Open_records_join_with_tolerance_or_stay_alone()
    {
        var merged = PlaySessionMerger.Merge([Rec(1000, 2000, 1000), Rec(880, null, 123), Rec(879, null, 123)]);
        Assert.Equal(2, merged.Count);
        Assert.Equal(2, Assert.Single(merged, x => x.End.HasValue).Records.Count);
        Assert.Equal(0, Assert.Single(merged, x => !x.End.HasValue).Seconds);
    }

    [Fact]
    public void Unreliable_long_record_joins_only_the_best_overlap()
    {
        var merged = PlaySessionMerger.Merge([Rec(0, 1000, 1000), Rec(2000, 5000, 3000), Rec(0, 72000, 72000)]);
        Assert.Equal(2, merged.Count);
        Assert.Equal(4000, merged.Sum(x => x.Seconds));
        Assert.Equal(2, Assert.Single(merged, x => x.Start == 2000).Records.Count);
    }

    [Fact]
    public void Different_games_and_users_never_join()
    {
        var merged = PlaySessionMerger.Merge([Rec(0, 100, 100), Rec(0, 100, 100, game: 2), Rec(0, 100, 100, user: 2)]);
        Assert.Equal(3, merged.Count);
    }
}
