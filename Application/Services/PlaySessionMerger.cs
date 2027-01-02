namespace GamesDatabase.Api.Application.Services;

public static class PlaySessionMerger
{
    public sealed record Record(int UserId, int GameId, string Source, long Start, long? End, long Seconds);
    public sealed record Session(int UserId, int GameId, long Start, long? End, long Seconds, IReadOnlyList<Record> Records);

    public static List<Session> Merge(IEnumerable<Record> records)
    {
        var result = new List<Session>();
        foreach (var game in records.GroupBy(record => (record.UserId, record.GameId)))
        {
            var groups = new List<List<Record>>();
            foreach (var record in game.Where(Reliable).OrderBy(record => record.Start).ThenBy(record => record.End))
            {
                if (groups.Count == 0 || record.Start >= groups[^1].Max(value => value.End!.Value))
                    groups.Add([]);
                groups[^1].Add(record);
            }

            var reliableGroups = groups.ToArray();
            foreach (var record in game.Where(record => !Reliable(record)).OrderBy(record => record.Start).ThenBy(record => record.End))
            {
                var match = reliableGroups
                    .Select(group => new { Group = group, Overlap = Overlap(record, group.Where(Reliable)) })
                    .Where(value => value.Overlap > 0)
                    .OrderByDescending(value => value.Overlap)
                    .FirstOrDefault();
                if (match is null) groups.Add([record]);
                else match.Group.Add(record);
            }

            foreach (var group in groups)
            {
                var reliable = group.Where(Reliable).OrderBy(record => record.Start).ThenBy(record => record.End).ToList();
                var basis = reliable.Count > 0 ? reliable : group.Where(record => record.End.HasValue).OrderBy(record => record.Start).ThenBy(record => record.End).ToList();
                if (basis.Count == 0)
                {
                    result.Add(new(game.Key.UserId, game.Key.GameId, group.Min(record => record.Start), null, 0, group));
                    continue;
                }

                var start = basis.Min(record => record.Start);
                var reach = basis[0].End!.Value;
                long seconds = basis.Count == 1 ? basis[0].Seconds : reach - basis[0].Start;
                foreach (var record in basis.Skip(1))
                {
                    seconds += Math.Max(0, record.End!.Value - Math.Max(reach, record.Start));
                    reach = Math.Max(reach, record.End.Value);
                }
                result.Add(new(game.Key.UserId, game.Key.GameId, start, reach, seconds, group));
            }
        }
        return result.OrderByDescending(session => session.Start).ToList();
    }

    private static bool Reliable(Record record) => record.End.HasValue && record.Seconds <= 16 * 60 * 60;

    private static long Overlap(Record record, IEnumerable<Record> group)
    {
        var ordered = group.OrderBy(value => value.Start).ToList();
        if (!record.End.HasValue)
            return record.Start >= ordered[0].Start - 120 && record.Start < ordered.Max(value => value.End!.Value) ? 1 : 0;
        long overlap = 0;
        long reach = long.MinValue;
        foreach (var value in ordered)
        {
            var start = Math.Max(record.Start, Math.Max(value.Start, reach));
            var end = Math.Min(record.End.Value, value.End!.Value);
            overlap += Math.Max(0, end - start);
            reach = Math.Max(reach, value.End.Value);
        }
        return overlap;
    }
}
