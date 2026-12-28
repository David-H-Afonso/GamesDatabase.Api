using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class OnboardingExampleTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private async Task<(HttpClient Client, int UserId)> Owner()
    {
        var client = factory.CreateClient(); await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = new User { Username = "Guide-examples-" + Guid.NewGuid().ToString("N"), Role = UserRole.Standard, TutorialEnabled = true }; db.Users.Add(user); await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
        return (client, user.Id);
    }
    private static async Task<OnboardingStateDto> State(HttpClient client) => (await client.GetFromJsonAsync<OnboardingStateDto>("/api/onboarding"))!;

    [Theory]
    [InlineData("en", "Example: favorites", "Example: not rated", "Example: short games")]
    [InlineData("es", "Ejemplo: favoritos", "Ejemplo: sin valorar", "Ejemplo: juegos cortos")]
    public async Task The_examples_bring_automatic_playlists_that_go_away_with_them(string locale, string favorites, string ungraded, string brief)
    {
        var owner = await Owner(); Assert.Empty((await State(owner.Client)).SampleLists);
        var response = await owner.Client.PostAsJsonAsync("/api/onboarding/samples", new { revision = 0, confirm = true, locale }); response.EnsureSuccessStatusCode(); var state = (await response.Content.ReadFromJsonAsync<OnboardingStateDto>())!;
        Assert.Equal(6, state.SampleGames.Count); Assert.Equal(4, state.SampleLists.Count);
        foreach (var (name, count) in new[] { (favorites, 1), (ungraded, 6), (brief, 4) })
        {
            var list = (await owner.Client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{state.SampleLists.Single(item => item.Name == name).Id}"))!;
            Assert.True(list.IsAutomatic); Assert.Equal(count, list.Items.Count);
        }
        var remove = new HttpRequestMessage(HttpMethod.Delete, "/api/onboarding/samples") { Content = JsonContent.Create(new ChangeTutorialSamplesRequest { Revision = state.Revision, Confirm = true, ExpectedGames = state.SampleGames.Select(game => new ExpectedSampleGameDto { Id = game.Id, UpdatedAt = game.UpdatedAt }).ToList(), ExpectedPlaylists = state.SampleLists.Select(list => new ExpectedSampleGameDto { Id = list.Id, UpdatedAt = list.UpdatedAt }).ToList() }) };
        var removed = await owner.Client.SendAsync(remove); Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync()); var remaining = (await removed.Content.ReadFromJsonAsync<TutorialSampleChangeDto>())!;
        Assert.Equal((6, 4), (remaining.RemovedGames, remaining.RemovedPlaylists)); Assert.False(remaining.State.HasSamples);
    }

    [Fact]
    public async Task A_guide_left_at_the_old_views_chapter_continues_at_the_next_one()
    {
        var owner = await Owner();
        await using (var scope = factory.Services.CreateAsyncScope()) { var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>(); db.OnboardingStates.Add(new OnboardingState { UserId = owner.UserId, Step = "views", Revision = 3 }); await db.SaveChangesAsync(); }
        Assert.Equal("organize", (await State(owner.Client)).Step);
    }
}
