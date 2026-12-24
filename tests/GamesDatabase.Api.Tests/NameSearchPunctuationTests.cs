using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>The same matrix as the front's nameSearch.test.ts.</summary>
public sealed class NameSearchPunctuationTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    [Theory]
    [InlineData("S.T.A.L.K.E.R. 2: Heart of Chornobyl", "STALKER 2")]
    [InlineData("STALKER 2", "s.t.a.l.k.e.r. 2")]
    [InlineData("Dragon's Dogma 2", "dragons dogma 2")]
    [InlineData("Dragon’s Dogma 2", "dragon's dogma")]
    [InlineData("lily’s world XD", "lilys world xd")]
    [InlineData("lily's world XD", "Lily’s World")]
    [InlineData("NieR:Automata", "nier automata")]
    [InlineData("Half-Life 2", "half life 2")]
    [InlineData("Control", "\"control\"")]
    [InlineData("Marvel's Spider-Man", "marvels spider man")]
    public void Punctuation_is_ignored_when_a_person_searches(string name, string typed) =>
        Assert.True(Find(name, typed));

    [Theory]
    [InlineData("S.T.A.L.K.E.R.: Shadow of Chornobyl", "STALKER 2")]
    [InlineData("Dragon's Dogma", "dragons dogma 2")]
    [InlineData("lily's world XD", "lily world")]
    [InlineData("Half-Life 2", "halflife 2")]
    [InlineData("C Saga", "c++")]
    [InlineData("Version 1.5", "version 15")]
    [InlineData("Portal · 2 friends liked it", "portal 2")]
    [InlineData("Any title", "!!!")]
    public void Different_titles_stay_different(string name, string typed) => Assert.False(Find(name, typed));

    [Fact]
    public void Saved_rules_stay_literal() =>
        Assert.False(NameSearchMatching.Matches("Dragon's Dogma", new() { IncludeTerms = ["dragons dogma"] }));

    [Fact]
    public async Task The_library_search_folds_punctuation_and_stays_inside_the_account()
    {
        var token = await factory.CreateWebTokenAsync("HouseholdUserA");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            foreach (var user in await db.Users.Where(user => user.Username.StartsWith("HouseholdUser")).ToListAsync())
            {
                var statusId = (await db.GameStatuses.FirstAsync(status => status.UserId == user.Id)).Id;
                foreach (var name in new[] { "Dragon's Dogma", "Dragon's Dogma 2", "S.T.A.L.K.E.R. 2" })
                    db.Games.Add(new Game { UserId = user.Id, StatusId = statusId, Name = $"{name} ({user.Username})" });
            }
            await db.SaveChangesAsync();
        }
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Assert.Equal(["Dragon's Dogma 2 (HouseholdUserA)"], await SearchAsync(client, "dragons dogma 2"));
        Assert.Equal(["S.T.A.L.K.E.R. 2 (HouseholdUserA)"], await SearchAsync(client, "STALKER 2"));
    }

    private static bool Find(string name, string typed) =>
        NameSearchMatching.Matches(name, new NameSearchDto { IncludeTerms = [typed] }, ignorePunctuation: true);

    private static async Task<List<string>> SearchAsync(HttpClient client, string typed)
    {
        var json = Uri.EscapeDataString(NameSearchMatching.Serialize(new NameSearchDto { IncludeTerms = [typed] }));
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/games?nameSearchJson={json}");
        return page.GetProperty("data").EnumerateArray().Select(game => game.GetProperty("name").GetString()!).ToList();
    }
}
