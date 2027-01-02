using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class CompanionSessionsTests : IDisposable
{
    private static readonly Guid AnyCatalog = Guid.Parse("00000000-0000-4000-8000-00000000000a");
    private const string Root = "/api/integrations/companion/v1/";
    private const string Callback = "http://127.0.0.1:49152/oauth/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private static readonly string Challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));
    private static readonly string Body = $"{{\"catalogId\":\"{AnyCatalog}\",\"sessions\":[";
    private readonly CompanionEnabledFactory _factory = new();
    private readonly Dictionary<HttpClient, Guid> _catalogs = [];
    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Companion_games_create_retry_catalog_and_session_link()
    {
        using var client = await Device("HouseholdUserA", "games.create sessions.write catalog.match.read");
        var request = GameRequest(client, "  Synthetic new  ", null);
        using var first = await client.PostAsJsonAsync(Root + "games", request);
        first.EnsureSuccessStatusCode();
        var game = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(game.GetProperty("created").GetBoolean());
        Assert.Equal("Synthetic new", game.GetProperty("name").GetString());
        var id = game.GetProperty("id").GetInt32();
        using var retry = await client.PostAsJsonAsync(Root + "games", request);
        var repeated = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, repeated.GetProperty("id").GetInt32());
        Assert.False(repeated.GetProperty("created").GetBoolean());
        var catalog = await client.GetFromJsonAsync<JsonElement>(Root + "catalog");
        Assert.Contains(catalog.GetProperty("games").EnumerateArray(), x => x.GetProperty("id").GetInt32() == id);
        await AssertCounts(await Send(client, Linked(Guid.NewGuid(), id)), 1, 0, 0);
    }

    [Fact]
    public async Task Companion_games_use_steam_metadata_and_fallback_without_internet()
    {
        using var client = await Device("HouseholdUserA", "games.create");
        using var first = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Synthetic", 570));
        first.EnsureSuccessStatusCode();
        var game = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Autofill Steam fixture", game.GetProperty("name").GetString());
        Assert.True(game.GetProperty("created").GetBoolean());
        using var existing = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Different", 570));
        Assert.Equal(game.GetProperty("id").GetInt32(), (await existing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32());
        _factory.Steam.StoreDown = true;
        using var fallback = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Offline name", 571));
        fallback.EnsureSuccessStatusCode();
        Assert.Equal("Offline name", (await fallback.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Companion_created_games_queue_once_and_are_filled()
    {
        using var client = await Device("HouseholdUserA", "games.create");
        var ids = new List<int>();
        for (var index = 0; index < 3; index++)
        {
            var request = GameRequest(client, $"Fixture {index}", 570 + index);
            using var response = await client.PostAsJsonAsync(Root + "games", request);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.GetProperty("created").GetBoolean());
            ids.Add(body.GetProperty("id").GetInt32());
            using var retry = await client.PostAsJsonAsync(Root + "games", request);
            Assert.False((await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetBoolean());
        }
        using var existing = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Another name", 570));
        Assert.False((await existing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetBoolean());
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            Assert.Equal(3, await db.MetadataAutofillJobs.CountAsync(job => job.RequestHash == "quiet"));
            var worker = scope.ServiceProvider.GetRequiredService<IMetadataAutofillJobService>();
            for (var i = 0; i < 3; i++) Assert.True(await worker.ProcessNextAsync("fixture"));
            Assert.False(await worker.ProcessNextAsync("fixture"));
        }
        await using var verify = _factory.Services.CreateAsyncScope();
        var games = await verify.ServiceProvider.GetRequiredService<GamesDbContext>().Games.Where(game => ids.Contains(game.Id)).ToListAsync();
        Assert.Equal(3, games.Count);
        Assert.All(games, game => { Assert.Equal("Autofill Steam fixture", game.Name); Assert.Equal("Fixture studio", game.Developer); });
    }

    [Fact]
    public async Task Companion_creation_succeeds_when_queue_insert_fails()
    {
        using var client = await Device("HouseholdUserA", "games.create");
        await using (var scope = _factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<GamesDbContext>().Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER fixture_fail_quiet BEFORE INSERT ON metadata_autofill_job BEGIN SELECT RAISE(ABORT, 'fixture failure'); END;");
        var request = GameRequest(client, "Queue failure fixture", null);
        using var response = await client.PostAsJsonAsync(Root + "games", request);
        response.EnsureSuccessStatusCode();
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetBoolean());
        using var retry = await client.PostAsJsonAsync(Root + "games", request);
        retry.EnsureSuccessStatusCode();
        Assert.False((await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetBoolean());
    }

    [Fact]
    public async Task Companion_game_without_steam_id_is_queued_and_filled()
    {
        using var client = await Device("HouseholdUserA", "games.create");
        using var response = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Autofill Steam fixture", null));
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("created").GetBoolean());
        var id = body.GetProperty("id").GetInt32();
        await using var scope = _factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IMetadataAutofillJobService>();
        Assert.True(await service.ProcessNextAsync("fixture"));
        var game = await scope.ServiceProvider.GetRequiredService<GamesDbContext>().Games.AsNoTracking().SingleAsync(value => value.Id == id);
        Assert.Equal("Autofill Steam fixture", game.Name);
        Assert.Equal("Fixture studio", game.Developer);
        Assert.Null(game.SteamAppId);
    }

    [Fact]
    public async Task Companion_games_matching_is_account_scoped_and_requires_a_unique_compatible_name()
    {
        using var client = await Device("HouseholdUserA", "games.create");
        var other = await AddGame("HouseholdUserB", "Other title");
        var mine = await AddGame("HouseholdUserA", "  Matched Name ");
        using var match = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "matched name", null));
        Assert.Equal(mine, (await match.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32());
        using var owned = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Other title", null));
        Assert.NotEqual(other, (await owned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32());
        await AddGame("HouseholdUserA", "duplicate name");
        await AddGame("HouseholdUserA", "Duplicate Name");
        using var duplicate = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "duplicate name", null));
        Assert.True((await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetBoolean());
        await AddGame("HouseholdUserA", "Different app", 801);
        using var different = await client.PostAsJsonAsync(Root + "games", GameRequest(client, "Different app", 802));
        Assert.True((await different.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetBoolean());
    }

    [Fact]
    public async Task Companion_games_reject_bad_inputs_and_permissions_without_creating()
    {
        using var client = await Device("HouseholdUserA", "games.create");
        using var noScope = await Device("HouseholdUserA", "sessions.write");
        var request = GameRequest(client, "Valid title", null);
        Assert.Equal(HttpStatusCode.Forbidden, (await noScope.PostAsJsonAsync(Root + "games", request)).StatusCode);
        var wrong = (JsonObject)request.DeepClone();
        wrong["catalogId"] = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "games", wrong)).StatusCode);
        var invalid = new List<string>();
        foreach (var key in new[] { "catalogId", "requestId", "name", "steamAppId" })
        {
            var missing = (JsonObject)request.DeepClone();
            missing.Remove(key);
            invalid.Add(missing.ToJsonString());
        }
        foreach (var (key, value) in new (string, JsonNode?)[]
        {
            ("requestId", JsonValue.Create(Guid.Empty.ToString())), ("catalogId", JsonValue.Create("bad")),
            ("name", JsonValue.Create("  ")), ("name", JsonValue.Create(new string('a', 201))),
            ("name", JsonValue.Create("bad\nname")), ("steamAppId", JsonValue.Create(0)),
            ("steamAppId", JsonValue.Create(-1)), ("steamAppId", JsonValue.Create(2147483648L)),
            ("steamAppId", JsonValue.Create("570")), ("extra", JsonValue.Create(1))
        })
        {
            var bad = (JsonObject)request.DeepClone();
            bad[key] = value;
            invalid.Add(bad.ToJsonString());
        }
        invalid.Add(request.ToJsonString().Replace("\"name\":", "\"name\":\"duplicate\",\"name\":", StringComparison.Ordinal));
        foreach (var json in invalid)
        {
            using var response = await client.PostAsync(Root + "games", new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_game", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        Assert.False(await db.Games.AnyAsync(x => x.Name == "Valid title"));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Root + "me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Root + "games", request)).StatusCode);
    }

    private JsonObject GameRequest(HttpClient client, string name, int? steamAppId) => new()
    {
        ["catalogId"] = _catalogs[client].ToString(), ["requestId"] = Guid.NewGuid().ToString(),
        ["name"] = name, ["steamAppId"] = steamAppId
    };

    [Fact]
    public async Task A_session_follows_its_game_and_outlives_it()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        using var web = _factory.CreateClient();
        web.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.CreateWebTokenAsync("HouseholdUserA"));
        var (first, second) = (await AddGame("HouseholdUserA", "Synthetic one"), await AddGame("HouseholdUserA", "Synthetic two"));
        var id = Guid.NewGuid();
        await AssertCounts(await Send(client, Linked(id, first)), 1, 0, 0);
        await AssertCounts(await Send(client, Linked(id, first)), 0, 0, 1);
        await AssertCounts(await Send(client, Linked(id, second)), 0, 0, 0, 1);
        Assert.Equal(second, (await Stored(id)).GameId);
        await AssertCounts(await Send(client, Linked(id, null)), 0, 0, 0, 1);
        Assert.Null((await Stored(id)).GameId);
        await AssertCounts(await Send(client, Linked(id, second)), 0, 0, 0, 1);
        (await web.DeleteAsync($"/api/games/{second}")).EnsureSuccessStatusCode();
        var kept = await Stored(id);
        Assert.Null(kept.GameId);
        Assert.Equal(1800, kept.DurationSeconds);
    }

    [Fact]
    public async Task Another_account_or_unknown_games_reject_the_batch_without_saying_more()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        using var other = await Device("HouseholdUserB", "sessions.write");
        var (mine, theirs) = (await AddGame("HouseholdUserA", "Synthetic mine"), await AddGame("HouseholdUserB", "Synthetic theirs"));
        var id = Guid.NewGuid();
        using var unknown = await Send(client, Linked(id, mine), Linked(Guid.NewGuid(), theirs), Linked(Guid.NewGuid(), int.MaxValue));
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
        var body = await unknown.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("unknown_games", body.GetProperty("error").GetString());
        Assert.Equal([theirs, int.MaxValue], body.GetProperty("gameIds").EnumerateArray().Select(x => x.GetInt32()));
        _catalogs[client] = _catalogs[other];
        using var changed = await Send(client, Linked(id, mine));
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("catalog_changed", (await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionSessions.AnyAsync());
    }

    [Fact]
    public async Task Every_conflict_is_listed_at_once()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        Guid one = Guid.NewGuid(), two = Guid.NewGuid(), fine = Guid.NewGuid();
        await AssertCounts(await Send(client, Row(one), Row(two), Row(fine)), 3, 0, 0);
        var moved = Row(one);
        moved["sourceGameId"] = "999";
        using var reply = await Send(client, moved, Row(fine), Row(two, duration: 1200));
        Assert.Equal(HttpStatusCode.Conflict, reply.StatusCode);
        Assert.Equal([one, two], (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionIds").EnumerateArray().Select(x => x.GetGuid()));
    }

    [Fact]
    public async Task Same_uuid_is_account_scoped_and_two_grants_can_replay_and_complete()
    {
        var id = Guid.NewGuid();
        using var a1 = await Device("HouseholdUserA", "sessions.write");
        using var a2 = await Device("HouseholdUserA", "sessions.write");
        using var b = await Device("HouseholdUserB", "sessions.write");
        var open = Row(id, end: null, duration: 0);
        await AssertCounts(await Send(a1, open), 1, 0, 0);
        await AssertCounts(await Send(a2, open), 0, 0, 1);
        var otherOpen = Row(id, end: null, duration: 0);
        otherOpen["sourceGameId"] = "456";
        await AssertCounts(await Send(b, otherOpen), 1, 0, 0);
        var closed = Row(id);
        await AssertCounts(await Send(a2, closed), 0, 1, 0);
        await AssertCounts(await Send(a1, closed), 0, 0, 1);
        await AssertCounts(await Send(a1, open), 0, 0, 1);
        Assert.Equal(HttpStatusCode.NoContent, (await a1.DeleteAsync(Root + "me")).StatusCode);
        await AssertCounts(await Send(a2, closed), 0, 0, 1);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var rows = await db.CompanionSessions.AsNoTracking().Where(x => x.SessionId == id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, x => x.EndUnixSeconds == null);
        Assert.Single(rows, x => x.DurationSeconds == 1800 && x.EndUnixSeconds != null);
        Assert.NotEqual(rows[0].UserId, rows[1].UserId);
    }

    [Fact]
    public async Task Conflicts_do_not_commit_other_new_or_completed_rows_in_the_batch()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        var existingId = Guid.NewGuid();
        var openId = Guid.NewGuid();
        await AssertCounts(await Send(client, Row(existingId), Row(openId, end: null, duration: 0)), 2, 0, 0);
        var newId = Guid.NewGuid();
        var changed = Row(existingId);
        changed["durationSeconds"] = 1200;
        using var conflict = await Send(client, Row(newId), Row(openId), changed);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("session_conflict", (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        Assert.False(await db.CompanionSessions.AnyAsync(x => x.SessionId == newId));
        Assert.Null((await db.CompanionSessions.SingleAsync(x => x.SessionId == openId)).EndUnixSeconds);
        Assert.Equal(1800, (await db.CompanionSessions.SingleAsync(x => x.SessionId == existingId)).DurationSeconds);
    }

    [Fact]
    public async Task Identity_is_immutable_even_when_replaying_an_open_snapshot()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        var id = Guid.NewGuid();
        await AssertCounts(await Send(client, Row(id)), 1, 0, 0);
        foreach (var (key, value) in new (string, string)[]
        {
            ("sourceGameId", "124"),
            ("source", "steam-shortcut"), ("startUtc", "2025-01-01T10:01:00Z")
        })
        {
            var changed = Row(id, end: null, duration: 0);
            changed[key] = value;
            Assert.Equal(HttpStatusCode.Conflict, (await Send(client, changed)).StatusCode);
        }
    }

    [Fact]
    public async Task Name_enrichment_and_monotonic_end_do_not_block_normal_replays()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        var id = Guid.NewGuid();
        var open = Row(id, end: null, duration: 0);
        open.Remove("name");
        await AssertCounts(await Send(client, open), 1, 0, 0);
        var namedOpen = Row(id, end: null, duration: 0);
        await AssertCounts(await Send(client, namedOpen), 0, 0, 0, 1);
        await AssertCounts(await Send(client, Row(id)), 0, 1, 0);
        var longer = Row(id, end: "2025-01-01T10:40:00Z", duration: 2400);
        longer["name"] = "Different display name";
        await AssertCounts(await Send(client, longer), 0, 1, 0);
        await AssertCounts(await Send(client, Row(id)), 0, 0, 1);
        await AssertCounts(await Send(client, open), 0, 0, 1);
        var contradiction = Row(id, end: "2025-01-01T10:40:00Z", duration: 2300);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(client, contradiction)).StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionSessions.SingleAsync(x => x.SessionId == id);
        Assert.Equal("Synthetic game", row.Name);
        Assert.Equal(2400, row.DurationSeconds);
    }

    [Fact]
    public async Task Concurrent_replays_and_conflicting_completions_are_atomic()
    {
        using var a = await Device("HouseholdUserA", "sessions.write");
        using var b = await Device("HouseholdUserA", "sessions.write");
        var id = Guid.NewGuid();
        var initial = await Task.WhenAll(Send(a, Row(id, end: null, duration: 0)), Send(b, Row(id, end: null, duration: 0)));
        Assert.All(initial, x => Assert.Contains(x.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable }));
        Assert.Contains(initial, x => x.StatusCode == HttpStatusCode.OK);
        await AssertCounts(await Send(a, Row(id, end: null, duration: 0)), 0, 0, 1);
        var first = Row(id);
        var second = Row(id, end: "2025-01-01T10:40:00Z", duration: 2400);
        var replies = await Task.WhenAll(Send(a, first), Send(b, second));
        Assert.Contains(replies, x => x.StatusCode == HttpStatusCode.OK);
        Assert.All(replies, x => Assert.Contains(x.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable }));
        using var retry = await Send(a, second);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Equal(2400, (await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionSessions.SingleAsync(x => x.SessionId == id)).DurationSeconds);
    }

    [Fact]
    public async Task Endpoint_requires_companion_write_scope_and_revocation_is_effective()
    {
        using var anonymous = _factory.CreateClient();
        using var web = _factory.CreateClient();
        web.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.CreateWebTokenAsync("HouseholdUserA"));
        using var read = await Device("HouseholdUserA", "sessions.read");
        using var write = await Device("HouseholdUserA", "sessions.write");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(anonymous, Row(Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(web, Row(Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(read, Row(Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await write.DeleteAsync(Root + "me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(write, Row(Guid.NewGuid()))).StatusCode);
    }

    [Fact]
    public async Task Rejects_unknown_duplicate_missing_invalid_and_oversized_input_without_writing()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        var id = Guid.NewGuid();
        var valid = Row(id);
        var invalid = new List<string>
        {
            Body + "],\"userId\":1}",
            Body + "],\"sessions\":[]}",
            Body + "null]}",
            Body + "" + valid.ToJsonString().Replace("\"source\":", "\"source\":\"steam\",\"source\":", StringComparison.Ordinal) + "]}",
            Body + "" + valid.ToJsonString().Replace("\"sessionId\"", "\"SessionId\"", StringComparison.Ordinal) + "]}",
            Body + "" + valid.ToJsonString().Replace("\"durationSeconds\":1800", "\"durationSeconds\":\"1800\"", StringComparison.Ordinal) + "]}",
        };
        foreach (var (key, value) in new (string, JsonNode?)[]
        {
            ("source", JsonValue.Create("manual")), ("sourceGameId", JsonValue.Create("/path/to/file")),
            ("sourceGameId", JsonValue.Create("0")), ("sourceGameId", JsonValue.Create("00123")),
            ("sessionId", JsonValue.Create(Guid.Empty.ToString())),
            ("gameId", JsonValue.Create(0)), ("gameId", JsonValue.Create("1")),
            ("name", JsonValue.Create(@"C:\private\game")), ("name", JsonValue.Create(new string('x', 257))),
            ("startUtc", JsonValue.Create("2025-01-01T10:00:00+01:00")),
            ("startUtc", JsonValue.Create("2025-01-01T10:00:00.500Z")),
            ("startUtc", JsonValue.Create("2999-01-01T10:00:00Z")),
            ("endUtc", JsonValue.Create("2024-01-01T10:00:00Z")),
            ("durationSeconds", JsonValue.Create(2000L)), ("durationSeconds", JsonValue.Create(-1)),
            ("sourceKey", JsonValue.Create("private")), ("userId", JsonValue.Create(1)),
            ("grantId", JsonValue.Create(Guid.NewGuid().ToString()))
        })
        {
            var row = Row(id);
            row[key] = value;
            invalid.Add(new JsonObject { ["catalogId"] = AnyCatalog.ToString(), ["sessions"] = new JsonArray(row) }.ToJsonString());
        }
        var duplicate = new JsonObject { ["catalogId"] = AnyCatalog.ToString(), ["sessions"] = new JsonArray(Row(id), Row(id)) };
        invalid.Add(duplicate.ToJsonString());
        var missing = Row(id);
        missing.Remove("endUtc");
        var missingGame = Row(id);
        missingGame.Remove("gameId");
        invalid.Add(new JsonObject { ["catalogId"] = AnyCatalog.ToString(), ["sessions"] = new JsonArray(missingGame) }.ToJsonString());
        invalid.Add(new JsonObject { ["sessions"] = new JsonArray(Row(id)) }.ToJsonString());
        invalid.Add(new JsonObject { ["catalogId"] = AnyCatalog.ToString(), ["sessions"] = new JsonArray(missing) }.ToJsonString());
        invalid.Add(new JsonObject { ["catalogId"] = AnyCatalog.ToString(), ["sessions"] = new JsonArray(Row(id, end: null, duration: 1)) }.ToJsonString());
        foreach (var json in invalid)
        {
            using var request = new StringContent(json, Encoding.UTF8, "application/json");
            using var result = await client.PostAsync(Root + "sessions/batch", request);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        }
        var tooMany = new JsonObject { ["catalogId"] = AnyCatalog.ToString(), ["sessions"] = new JsonArray(Enumerable.Range(0, 201).Select(_ => Row(Guid.NewGuid())).ToArray()) };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Root + "sessions/batch", tooMany)).StatusCode);
        using var tooLarge = new StringContent(Body + "],\"padding\":\"" + new string('x', 132_000) + "\"}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync(Root + "sessions/batch", tooLarge)).StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionSessions.AnyAsync(x => x.SessionId == id));
    }

    [Fact]
    public async Task Supported_sources_accept_optional_name_and_strict_utc_seconds()
    {
        using var client = await Device("HouseholdUserA", "sessions.write");
        var first = Row(Guid.NewGuid());
        first.Remove("name");
        first["source"] = "playnite";
        first["sourceGameId"] = "00000000-0000-4000-8000-000000000001";
        var second = Row(Guid.NewGuid());
        second["source"] = "steam-shortcut";
        second["sourceGameId"] = "3100910539";
        await AssertCounts(await Send(client, first, second), 2, 0, 0);
    }

    [Fact]
    public async Task Csv_copy_includes_sessions_and_restores_them_to_each_account()
    {
        using var device = await Device("HouseholdUserA", "sessions.write");
        var id = Guid.NewGuid();
        await AssertCounts(await Send(device, Row(id)), 1, 0, 0);
        using var web = _factory.CreateClient();
        web.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.CreateWebTokenAsync("HouseholdUserA"));
        var copy = await web.GetByteArrayAsync("/api/DataExport/full");
        Assert.Contains("CompanionSession", Encoding.UTF8.GetString(copy), StringComparison.Ordinal);
        Assert.Contains(id.ToString(), Encoding.UTF8.GetString(copy), StringComparison.OrdinalIgnoreCase);
        using var form = new MultipartFormDataContent { { new ByteArrayContent(copy), "csvFile", "fixture.csv" } };
        using var imported = await web.PostImportAsync("/api/DataExport/full", form);
        imported.EnsureSuccessStatusCode();
        using var other = _factory.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.CreateWebTokenAsync("HouseholdUserB"));
        using var otherForm = new MultipartFormDataContent { { new ByteArrayContent(copy), "csvFile", "fixture.csv" } };
        using var otherImport = await other.PostImportAsync("/api/DataExport/full", otherForm);
        otherImport.EnsureSuccessStatusCode();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var ownerB = await db.Users.Where(x => x.Username == "HouseholdUserB").Select(x => x.Id).SingleAsync();
        Assert.True(await db.CompanionSessions.AnyAsync(x => x.SessionId == id));
        Assert.True(await db.CompanionSessions.AnyAsync(x => x.SessionId == id && x.UserId == ownerB));
        Assert.Equal(2, await db.CompanionSessions.CountAsync(x => x.SessionId == id));
    }

    [Fact]
    public async Task Migration_is_additive_and_keeps_existing_household_data()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db);
        Assert.False(db.Database.HasPendingModelChanges());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261228001816_AddUserAvatar");
        var user = new User { Username = "Synthetic migration", Role = UserRole.Standard };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var householdId = Guid.NewGuid();
        db.HouseholdConnections.Add(new HouseholdConnection { Id = householdId, UserId = user.Id, ClientId = "household",
            AccountId = "fixture-account", GrantedScopes = "games.read", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("games.read", (await db.HouseholdConnections.SingleAsync(x => x.Id == householdId)).GrantedScopes);
        Assert.Empty(await db.CompanionSessions.ToListAsync());
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA foreign_key_check";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.False(await reader.ReadAsync());
    }

    private async Task<HttpClient> Device(string username, string scope)
    {
        using var web = _factory.CreateClient();
        web.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.CreateWebTokenAsync(username));
        var auth = new CompanionAuthorizeRequest { ClientId = "gdb-companion", RedirectUri = Callback, State = "fixture",
            CodeChallenge = Challenge, CodeChallengeMethod = "S256", Scope = scope, DeviceName = "Fixture", Approved = true };
        using var approved = await web.PostAsJsonAsync(Root + "authorize", auth);
        approved.EnsureSuccessStatusCode();
        var url = (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirectUrl").GetString()!;
        var code = QueryHelpers.ParseQuery(new Uri(url).Query)["code"].ToString();
        using var anonymous = _factory.CreateClient();
        using var exchange = await anonymous.PostAsJsonAsync(Root + "token", new CompanionTokenRequest { GrantType = "authorization_code",
            ClientId = "gdb-companion", RedirectUri = Callback, Code = code, CodeVerifier = Verifier });
        exchange.EnsureSuccessStatusCode();
        var issued = await exchange.Content.ReadFromJsonAsync<JsonElement>();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issued.GetProperty("accessToken").GetString());
        _catalogs[client] = issued.GetProperty("catalogId").GetGuid();
        return client;
    }

    private async Task<int> AddGame(string username, string name, int? steamAppId = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = await db.Users.SingleAsync(x => x.Username == username);
        var status = await db.GameStatuses.FirstAsync(x => x.UserId == user.Id);
        var game = new Game { UserId = user.Id, StatusId = status.Id, Name = name, SteamAppId = steamAppId };
        db.Games.Add(game);
        await db.SaveChangesAsync();
        return game.Id;
    }

    private async Task<CompanionSession> Stored(Guid id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionSessions.AsNoTracking().SingleAsync(x => x.SessionId == id);
    }

    private static JsonObject Linked(Guid id, int? game)
    {
        var row = Row(id);
        row["gameId"] = game;
        return row;
    }

    private static JsonObject Row(Guid id, string? end = "2025-01-01T10:30:00Z", long duration = 1800) => new()
    {
        ["sessionId"] = id.ToString(), ["source"] = "steam", ["sourceGameId"] = "123", ["name"] = "Synthetic game",
        ["startUtc"] = "2025-01-01T10:00:00Z", ["endUtc"] = end, ["durationSeconds"] = duration, ["gameId"] = null
    };
    private Task<HttpResponseMessage> Send(HttpClient client, params JsonObject[] rows) =>
        client.PostAsJsonAsync(Root + "sessions/batch", new JsonObject { ["catalogId"] = _catalogs.GetValueOrDefault(client, AnyCatalog).ToString(), ["sessions"] = new JsonArray(rows.Select(x => x.DeepClone()).ToArray()) });
    private static async Task AssertCounts(HttpResponseMessage response, int added, int completed, int unchanged, int updated = 0)
    {
        using var result = response;
        result.EnsureSuccessStatusCode();
        var body = await result.Content.ReadFromJsonAsync<CompanionSessionBatchResponse>();
        Assert.Equal(new CompanionSessionBatchResponse(added, completed, unchanged, updated), body);
    }
}
