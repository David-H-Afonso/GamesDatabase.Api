using System.Text.Json;
using System.Text.Json.Nodes;
using GamesDatabase.Api.Domain.Entities;

namespace GamesDatabase.Api.Application.Services.Backup;

/// <summary>
/// Saved rules, view filters and Home keep internal IDs inside JSON. A restore must translate them,
/// or they would silently point at whatever has that ID in the destination. An ID that no longer
/// names anything in the copy becomes negative: it still matches nothing.
/// </summary>
internal static class StoredReferences
{
    public static string Rules(string json, Dictionary<Type, Dictionary<int, int>> maps) => Rewrite(json, root => RewriteRules(root, maps));

    public static string Home(string json, Dictionary<Type, Dictionary<int, int>> maps) => Rewrite(json, root =>
    {
        foreach (var row in Get(root, "rows") as JsonArray ?? [])
        {
            if (Get(row, "source") is not JsonObject source) continue;
            Replace(source, "playlistId", maps[typeof(Playlist)]);
            Replace(source, "viewId", maps[typeof(GameView)]);
            RewriteRules(Get(source, "rules"), maps);
            if (Get(source, "recommendations") is not JsonObject recommendations) continue;
            Replace(recommendations, "includedStatusIds", maps[typeof(GameStatus)]);
            Replace(recommendations, "excludedStatusIds", maps[typeof(GameStatus)]);
        }
    });

    public static string Goty(string json, Dictionary<Type, Dictionary<int, int>> maps) => Rewrite(json, root =>
    {
        if (root is not JsonObject years) return;
        foreach (var year in years.ToList()) years[year.Key] = Translate(year.Value, maps[typeof(Game)]);
    });

    public static string ViewFilters(string json, Dictionary<Type, Dictionary<int, int>> maps) => Rewrite(json, root =>
    {
        // Either a full configuration or, in older views, a bare list of filters.
        IEnumerable<JsonNode?> filters = root as JsonArray ?? [];
        if (Get(root, "filterGroups") is JsonArray groups) filters = groups.SelectMany(group => Get(group, "filters") as JsonArray ?? []);
        foreach (var filter in filters)
        {
            if (filter is not JsonObject item || Field(Get(item, "field")) is not { } field) continue;
            Type? table = field switch
            {
                FilterField.StatusId => typeof(GameStatus),
                FilterField.PlatformId => typeof(GamePlatform),
                FilterField.PlayWithId => typeof(GamePlayWith),
                FilterField.PlayedStatusId => typeof(GamePlayedStatus),
                FilterField.ReplayTypeId => typeof(GameReplayType),
                _ => null,
            };
            if (table is null) continue;
            Replace(item, "value", maps[table]);
            Replace(item, "secondValue", maps[table]);
        }
    });

    private static void RewriteRules(JsonNode? rules, Dictionary<Type, Dictionary<int, int>> maps)
    {
        if (rules is not JsonObject item) return;
        Replace(item, "statusIds", maps[typeof(GameStatus)]);
        Replace(item, "statusPriorityIds", maps[typeof(GameStatus)]);
        Replace(item, "platformIds", maps[typeof(GamePlatform)]);
        Replace(item, "playedStatusIds", maps[typeof(GamePlayedStatus)]);
        Replace(item, "excludedStatusIds", maps[typeof(GameStatus)]);
        Replace(item, "playWithIds", maps[typeof(GamePlayWith)]);
        Replace(item, "orderedGameIds", maps[typeof(Game)]);
        Replace(item, "excludedGameIds", maps[typeof(Game)]);
        Replace(item, "includedGameIds", maps[typeof(Game)]);
        foreach (var alternative in Get(item, "anyOf") as JsonArray ?? []) RewriteRules(alternative, maps);
    }

    private static string Rewrite(string json, Action<JsonNode> change)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        // What could not be read before the copy is restored exactly as it was.
        catch (JsonException) { return json; }
        if (root is null) return json;
        var before = root.ToJsonString();
        change(root);
        return root.ToJsonString() == before ? json : root.ToJsonString();
    }

    private static string? Key(JsonNode? node, string name) =>
        (node as JsonObject)?.Select(pair => pair.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));

    private static JsonNode? Get(JsonNode? node, string name) => Key(node, name) is { } key ? node![key] : null;

    private static FilterField? Field(JsonNode? node) =>
        node is not null && Enum.TryParse<FilterField>(node.ToString(), ignoreCase: true, out var field) ? field : null;

    private static void Replace(JsonObject owner, string name, Dictionary<int, int> map)
    {
        if (Key(owner, name) is { } key) owner[key] = Translate(owner[key], map);
    }

    private static JsonNode? Translate(JsonNode? node, Dictionary<int, int> map)
    {
        int New(int old) => map.TryGetValue(old, out var id) ? id : -Math.Abs(old);
        return node switch
        {
            JsonArray array => new JsonArray([.. array.Select(child => Translate(child, map))]),
            JsonValue value when value.TryGetValue<int>(out var number) => JsonValue.Create(New(number)),
            JsonValue value when value.TryGetValue<string>(out var text) =>
                JsonValue.Create(string.Join(",", text.Split(',').Select(part => int.TryParse(part.Trim(), out var id) ? New(id).ToString() : part))),
            _ => node?.DeepClone(),
        };
    }
}
