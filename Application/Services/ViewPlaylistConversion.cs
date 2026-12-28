using System.Globalization;
using System.Text.Json;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

/// <summary>
/// Playlists replaced saved views. A view can still arrive inside an old copy: it becomes one automatic
/// playlist, the Home rows that showed it show the playlist, and the view goes away. One whose filters a
/// playlist cannot express exactly stays stored, so that nothing is lost, and is reported by name.
/// </summary>
public static class ViewPlaylistConversion
{
    private static readonly JsonSerializerOptions HomeJson = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(GamesDbContext db, ILogger? logger = null, CancellationToken ct = default)
    {
        var converted = 0;
        var owners = await db.GameViews.Select(view => view.UserId)
            .Union(db.CollectionPreferences.Where(value => value.HomeConfigJson.Contains("\"view\"")).Select(value => value.UserId)).ToListAsync(ct);
        foreach (var owner in owners)
        {
            try
            {
                var outcome = await ConvertAccountAsync(db, owner, ct);
                converted += outcome.Converted;
                if (outcome.Kept.Count > 0) logger?.LogWarning("{Count} views of user {UserId} use filters that a playlist cannot express; they stay stored.", outcome.Kept.Count, owner);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One account's views must not keep the application, or the other accounts, from starting.
                logger?.LogError(exception, "Views of user {UserId} could not become playlists.", owner);
            }
            finally { db.ChangeTracker.Clear(); }
        }
        return converted;
    }

    /// <summary>Joins the transaction in progress, if there is one, so that a rejected import leaves nothing behind.</summary>
    public static async Task<(int Converted, List<string> Kept)> ConvertAccountAsync(GamesDbContext db, int userId, CancellationToken ct = default)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var views = await db.GameViews.Where(view => view.UserId == userId && view.PlaylistCreatedAt == null).OrderBy(view => view.SortOrder).ThenBy(view => view.Id).ToListAsync(ct);
        var playlists = await db.Playlists.Where(list => list.UserId == userId).ToListAsync(ct);
        var statusIds = await db.GameStatuses.Where(status => status.UserId == userId).OrderBy(status => status.SortOrder).ThenBy(status => status.Id).Select(status => status.Id).ToListAsync(ct);
        var replacements = new Dictionary<int, Playlist>();
        var kept = new List<string>();
        foreach (var view in views)
        {
            if (ToRules(view, statusIds) is not { } rules)
            {
                kept.Add(view.Name);
                continue;
            }
            var playlist = playlists.FirstOrDefault(list => SameGames(list, rules));
            if (playlist is null)
            {
                playlist = new Playlist
                {
                    UserId = userId,
                    Name = FreeName(view.Name.Trim(), playlists),
                    Description = view.Description,
                    IsAutomatic = true,
                    RulesJson = JsonSerializer.Serialize(rules),
                    GroupId = FolderOfSimilar(playlists, rules),
                    SortOrder = playlists.Select(list => list.SortOrder).DefaultIfEmpty().Max() + 1
                };
                db.Playlists.Add(playlist);
                playlists.Add(playlist);
            }
            playlist.Pinned |= view.PinnedSlot.HasValue;
            if (view.LastUsedAt > (playlist.LastOpenedAt ?? DateTime.MinValue)) playlist.LastOpenedAt = view.LastUsedAt;
            view.PlaylistCreatedAt = DateTime.UtcNow;
            replacements[view.Id] = playlist;
        }
        await db.SaveChangesAsync(ct);
        await ReplaceHomeRowsAsync(db, userId, replacements, ct);
        await db.GameViews.Where(view => view.UserId == userId && view.PlaylistCreatedAt != null).ExecuteDeleteAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return (replacements.Count, kept);
    }

    private static async Task ReplaceHomeRowsAsync(GamesDbContext db, int userId, Dictionary<int, Playlist> replacements, CancellationToken ct)
    {
        var stored = await db.CollectionPreferences.SingleOrDefaultAsync(value => value.UserId == userId, ct);
        if (stored is null || stored.HomeConfigJson == "{}" || JsonSerializer.Deserialize<HomeConfigDto>(stored.HomeConfigJson, HomeJson) is not { } home) return;
        if (!home.Rows.Any(row => row.Source.Kind == "view")) return;
        foreach (var row in home.Rows.Where(row => row.Source.Kind == "view"))
            if (replacements.TryGetValue(row.Source.ViewId ?? 0, out var playlist)) row.Source = new() { Kind = "playlist", PlaylistId = playlist.Id };
        home.Rows.RemoveAll(row => row.Source.Kind == "view");
        stored.HomeConfigJson = JsonSerializer.Serialize(new HomeConfigDto { Version = home.Version, Rows = home.Rows }, HomeJson);
        stored.Revision++;
        stored.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static string FreeName(string name, List<Playlist> playlists)
    {
        var free = name;
        for (var copy = 2; playlists.Any(list => string.Equals(list.Name, free, StringComparison.OrdinalIgnoreCase)); copy++) free = $"{name} ({copy})";
        return free;
    }

    private static PlaylistRulesDto? RulesOf(Playlist list) =>
        list.IsAutomatic && !string.IsNullOrWhiteSpace(list.RulesJson) ? JsonSerializer.Deserialize<PlaylistRulesDto>(list.RulesJson) : null;

    private static bool SameGames(Playlist list, PlaylistRulesDto rules) =>
        list.MaxLength is null && RulesOf(list) is { Limit: null, ExcludedGameIds.Count: 0, IncludedGameIds.Count: 0 } existing && Key(existing) == Key(rules);

    private static string Key(PlaylistRulesDto rules) =>
        string.Join("|", rules.AnyOf.Prepend<PlaylistConditionsDto>(rules).Select(PlaylistService.ConditionsKey).Order(StringComparer.Ordinal));

    // "2024" goes next to "Games 2025" when that one already has a folder.
    private static int? FolderOfSimilar(List<Playlist> playlists, PlaylistRulesDto rules) =>
        !rules.GotyYear.HasValue && !rules.PlayedYear.HasValue ? null
            : playlists.FirstOrDefault(list => list.GroupId.HasValue && RulesOf(list) is { } other
                && (rules.GotyYear.HasValue ? other.GotyYear.HasValue : other.PlayedYear.HasValue))?.GroupId;

    // ---- From filters to conditions. Null means that a playlist could not give the same games.

    internal static PlaylistRulesDto? ToRules(GameView view, IReadOnlyList<int> statusIds)
    {
        ViewConfiguration configuration;
        try
        {
            configuration = view.FiltersJson.TrimStart().StartsWith('[')
                ? new() { FilterGroups = [new() { Filters = JsonSerializer.Deserialize<List<ViewFilter>>(view.FiltersJson) ?? [] }] }
                : JsonSerializer.Deserialize<ViewConfiguration>(view.FiltersJson) ?? new();
            if (configuration.Sorting.Count == 0 && !string.IsNullOrWhiteSpace(view.SortingJson))
                configuration.Sorting = JsonSerializer.Deserialize<List<ViewSort>>(view.SortingJson) ?? [];
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return null; }

        if (Alternatives(configuration) is not { } sets || sets.Count > PlaylistService.MaxAlternatives + 1) return null;
        // Several sets of conditions where one has none let everything in; keep that as a view.
        if (sets.Count > 1 && sets.Any(set => PlaylistService.ConditionsKey(set) == "{}")) return null;
        var rules = JsonSerializer.Deserialize<PlaylistRulesDto>(JsonSerializer.Serialize(sets.FirstOrDefault() ?? new()))!;
        rules.AnyOf = sets.Skip(1).ToList();
        ApplyOrder(rules, configuration.Sorting.OrderBy(sort => sort.Order).ToList(), statusIds);
        return PlaylistService.ValidateRules(rules) is null ? rules : null;
    }

    private static List<PlaylistConditionsDto>? Alternatives(ViewConfiguration configuration)
    {
        var groups = configuration.FilterGroups.Where(group => group.Filters.Count > 0).ToList();
        if (groups.Count == 0) return [new()];
        if (YearRule(configuration.GroupCombineWith, groups) is { } year) return [year];
        List<PlaylistConditionsDto>? all = null;
        foreach (var group in groups)
        {
            if (FromGroup(group) is not { } sets) return null;
            if (all is null) all = sets;
            else if (configuration.GroupCombineWith == FilterLogic.Or) all = [.. all, .. sets];
            else
            {
                var combined = all.SelectMany(left => sets.Select(right => Combine(left, right))).ToList();
                if (combined.Any(set => set is null)) return null;
                all = combined!;
            }
        }
        return all;
    }

    private static List<PlaylistConditionsDto>? FromGroup(FilterGroup group)
    {
        if (YearRule(FilterLogic.And, [group]) is { } year) return [year];
        var single = group.Filters.Select(FromFilter).ToList();
        if (single.Any(set => set is null)) return null;
        if (group.CombineWith == FilterLogic.And)
        {
            PlaylistConditionsDto? combined = new();
            foreach (var set in single) if ((combined = Combine(combined!, set!)) is null) return null;
            return [combined];
        }
        // "Status is A or status is B" is one condition with two values.
        var sets = new List<PlaylistConditionsDto>();
        foreach (var set in single)
            if (!sets.Any(existing => Widen(existing, set!))) sets.Add(set!);
        return sets;
    }

    private static bool Widen(PlaylistConditionsDto target, PlaylistConditionsDto extra)
    {
        if (target.StatusIds.Count > 0 && extra.StatusIds.Count > 0) target.StatusIds = target.StatusIds.Union(extra.StatusIds).ToList();
        else if (target.PlatformIds.Count > 0 && extra.PlatformIds.Count > 0) target.PlatformIds = target.PlatformIds.Union(extra.PlatformIds).ToList();
        else if (target.PlayedStatusIds.Count > 0 && extra.PlayedStatusIds.Count > 0) target.PlayedStatusIds = target.PlayedStatusIds.Union(extra.PlayedStatusIds).ToList();
        else if (target.NameSearch is { } names && extra.NameSearch is { } more) names.IncludeTerms = names.IncludeTerms.Union(more.IncludeTerms).ToList();
        else return false;
        return true;
    }

    // Both at once. The same condition twice has no playlist equivalent, except when it says the same.
    private static PlaylistConditionsDto? Combine(PlaylistConditionsDto left, PlaylistConditionsDto right)
    {
        var result = JsonSerializer.Deserialize<PlaylistConditionsDto>(JsonSerializer.Serialize(left))!;
        var empty = new PlaylistConditionsDto();
        foreach (var property in typeof(PlaylistConditionsDto).GetProperties())
        {
            if (property.Name == nameof(PlaylistConditionsDto.AdditionalProperties)) continue;
            string Text(PlaylistConditionsDto source) => JsonSerializer.Serialize(property.GetValue(source));
            var (current, added, none) = (Text(result), Text(right), Text(empty));
            if (added == none || added == current) continue;
            if (current != none) return null;
            property.SetValue(result, property.GetValue(right));
        }
        return result;
    }

    private static PlaylistConditionsDto? YearRule(FilterLogic combine, List<FilterGroup> groups)
    {
        var played = groups[^1];
        if (combine != FilterLogic.And || groups.Count > 2 || played.CombineWith != FilterLogic.Or || played.Filters.Count != 4) return null;
        if (YearOf(played, FilterField.Finished) is not { } year || YearOf(played, FilterField.ReplayStarted) != year || YearOf(played, FilterField.ReplayFinished) != year) return null;
        if (groups.Count == 1) return YearOf(played, FilterField.Started) == year ? new() { PlayedYear = year } : null;
        var started = played.Filters.SingleOrDefault(filter => filter.Field == FilterField.Started);
        if (started is not { Operator: FilterOperator.LessThanOrEqual or FilterOperator.Before } || Text(started.Value) != $"{year:D4}-12-31") return null;
        var released = groups[0];
        if (YearOf(released, FilterField.Released) != year || released.Filters.Count > 2) return null;
        // The first GOTY template did not look at replays; the rule that replaced it does.
        return released.Filters.Count == 1 || released.CombineWith == FilterLogic.Or && YearOf(released, FilterField.ReplayReleased) == year ? new() { GotyYear = year } : null;
    }

    private static int? YearOf(FilterGroup group, FilterField field) => group.Filters.SingleOrDefault(filter => filter.Field == field) is { } filter ? YearOf(filter) : null;

    private static int? YearOf(ViewFilter filter) =>
        filter.Operator == FilterOperator.Between && Text(filter.Value) is { Length: 10 } from && from.EndsWith("-01-01", StringComparison.Ordinal)
        && int.TryParse(from.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) && Text(filter.SecondValue) == $"{year:D4}-12-31" ? year : null;

    private static PlaylistConditionsDto? FromFilter(ViewFilter filter)
    {
        var ids = filter.Operator is FilterOperator.Equals or FilterOperator.NotEquals or FilterOperator.In or FilterOperator.NotIn ? Ids(filter.Value) : null;
        var includes = filter.Operator is FilterOperator.Equals or FilterOperator.In;
        switch (filter.Field)
        {
            case FilterField.StatusId when ids is not null: return includes ? new() { StatusIds = ids } : new() { ExcludedStatusIds = ids };
            case FilterField.PlatformId when ids is not null && includes: return new() { PlatformIds = ids };
            case FilterField.PlayedStatusId when ids is not null && includes: return new() { PlayedStatusIds = ids };
            case FilterField.Favorite when filter.Operator == FilterOperator.Equals && bool.TryParse(Text(filter.Value), out var favorite): return new() { Favorite = favorite };
            case FilterField.Name when filter.Operator == FilterOperator.Contains && Text(filter.Value) is { Length: > 0 } term: return new() { NameSearch = new() { IncludeTerms = [term] } };
            case FilterField.SteamAppId when filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull: return new() { HasSteam = filter.Operator == FilterOperator.IsNotNull };
            case FilterField.Grade when filter.Operator is FilterOperator.IsNull or FilterOperator.IsNotNull: return new() { HasGrade = filter.Operator == FilterOperator.IsNotNull };
            case FilterField.Released or FilterField.ReleaseDate when YearOf(filter) is { } year: return new() { ReleaseYear = year };
        }
        if (filter.Field is not (FilterField.Grade or FilterField.Critic or FilterField.Story or FilterField.Completion or FilterField.Score)) return null;
        if (!decimal.TryParse(Text(filter.Value), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) return null;
        var step = filter.Field == FilterField.Score ? 0.01m : 1m;
        (decimal? minimum, decimal? maximum) = filter.Operator switch
        {
            FilterOperator.Equals => (value, value),
            FilterOperator.GreaterThan => (value + step, null),
            FilterOperator.GreaterThanOrEqual => (value, null),
            FilterOperator.LessThan => (null, value - step),
            FilterOperator.LessThanOrEqual => (null, value),
            FilterOperator.Between when decimal.TryParse(Text(filter.SecondValue), NumberStyles.Number, CultureInfo.InvariantCulture, out var end) => (value, end),
            _ => ((decimal?)null, (decimal?)null)
        };
        if (minimum is null && maximum is null) return null;
        if (filter.Field == FilterField.Score) return new() { MinScore = minimum, MaxScore = maximum };
        if (minimum % 1 is not (null or 0) || maximum % 1 is not (null or 0)) return null;
        var (from, to) = ((int?)minimum, (int?)maximum);
        return filter.Field switch
        {
            FilterField.Grade => new() { MinGrade = from, MaxGrade = to },
            FilterField.Critic => new() { MinCritic = from, MaxCritic = to },
            FilterField.Story => new() { MinStory = from, MaxStory = to },
            _ => new() { MinCompletion = from, MaxCompletion = to }
        };
    }

    private static void ApplyOrder(PlaylistRulesDto rules, List<ViewSort> sorting, IReadOnlyList<int> statusIds)
    {
        if (sorting.FirstOrDefault()?.Field is SortField.Status or SortField.StatusId)
        {
            rules.GroupByStatus = true;
            rules.StatusPriorityIds = (sorting[0].Direction == SortDirection.Ascending ? statusIds : statusIds.Reverse()).ToList();
            sorting = sorting.Skip(1).ToList();
        }
        // Favorites first says nothing in a list where all of them are.
        if (rules.Favorite.HasValue) sorting = sorting.SkipWhile(sort => sort.Field == SortField.Favorite).ToList();
        var first = sorting.FirstOrDefault();
        rules.SortDescending = first?.Direction == SortDirection.Descending;
        rules.SortBy = first?.Field switch
        {
            SortField.Grade => "Grade",
            SortField.EffectiveGrade => "EffectiveGrade",
            SortField.EffectiveFinished or SortField.EffectiveStarted or SortField.Finished or SortField.Started => "EffectivePlayedDate",
            SortField.Critic => "Critic",
            SortField.Story => "Story",
            SortField.Completion => "Completion",
            SortField.Score => "Score",
            SortField.Released or SortField.EffectiveReleased => "Released",
            SortField.CreatedAt => "Added",
            SortField.UpdatedAt => "Updated",
            SortField.SteamPlaytimeForever => "Playtime",
            null when !rules.GroupByStatus => "Position",
            _ => "Name"
        };
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Null } => null,
        JsonElement element => element.ToString(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    private static List<int>? Ids(object? value)
    {
        var parts = value is JsonElement { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().Select(item => item.ToString()) : Text(value)?.Split(',');
        var ids = parts?.Select(part => int.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).ToList();
        return ids is { Count: > 0 } && ids.All(id => id > 0) ? ids : null;
    }
}
