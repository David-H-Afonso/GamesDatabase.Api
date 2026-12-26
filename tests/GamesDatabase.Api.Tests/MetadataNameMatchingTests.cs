using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class MetadataNameMatchingTests
{
    [Theory]
    [InlineData("Control™", "CONTROL")]
    [InlineData("Assassin’s Creed®", "Assassin's Creed")]
    [InlineData("Pokémon:  Legends — Test", "Pokemon Legends Test")]
    [InlineData("Game - Deluxe Edition", "Game: Deluxe Edition")]
    [InlineData("STALKER 2: Heart of Chornobyl", "S.T.A.L.K.E.R. 2: Heart of Chornobyl")]
    public void Unique_cosmetic_match_is_reliable_without_global_search_changes(string input, string candidate)
    {
        Assert.Equal(candidate, MetadataNameMatching.Best(new[] { candidate }, input, value => value));
    }
    [Theory]
    [InlineData("Game", "Game 2")]
    [InlineData("Game", "Game Remastered")]
    [InlineData("Game", "Game Definitive Edition")]
    [InlineData("Game 2", "Game 3")]
    [InlineData("Game", "Game Soundtrack")]
    [InlineData("Game", "Game DLC")]
    [InlineData("Game Part I", "Game Part II")]
    [InlineData("Game 2020", "Game 2024")]
    [InlineData("Game AB", "Game A B")]
    public void A_nearest_title_is_not_permission_to_choose_another_game_or_edition(string input, string candidate)
    {
        Assert.Null(MetadataNameMatching.Best(new[] { candidate }, input, value => value));
    }
    [Fact]
    public void Tied_cosmetic_matches_remain_ambiguous_but_an_exact_match_wins()
    {
        Assert.Null(MetadataNameMatching.Best(new[] { "Game™", "Game®" }, "Game", value => value));
        Assert.Equal("Game", MetadataNameMatching.Best(new[] { "Game", "Game™" }, "Game", value => value));
    }

    [Fact]
    public void A_verified_shared_Steam_ID_is_stronger_than_a_ports_different_release_year_but_different_IDs_conflict()
    {
        var console = new GameMetadataIdentityDto { SteamAppId = 100, ReleaseYear = 2022, Platforms = ["PS5", "PC"] };
        Assert.False(MetadataEditionMatching.Conflicts(console, new() { SteamAppId = 100, ReleaseYear = 2023, Platforms = ["PC"] }));
        Assert.True(MetadataEditionMatching.Conflicts(console, new() { SteamAppId = 200, ReleaseYear = 2022, Platforms = ["PC"] }));
        Assert.True(MetadataEditionMatching.Conflicts(new() { ReleaseYear = 1998 }, new() { ReleaseYear = 2026 }));
    }

    [Theory]
    [InlineData("Epic Games")]
    [InlineData("GOG")]
    [InlineData("Itch.io")]
    [InlineData("EA")]
    [InlineData("Ubisoft")]
    [InlineData("Battle.net")]
    public void A_PC_store_is_the_same_platform_as_Steam_and_never_a_console(string store)
    {
        Assert.False(MetadataEditionMatching.Conflicts(new() { Platforms = [store] }, new() { Platforms = ["PC"] }));
        Assert.True(MetadataEditionMatching.Conflicts(new() { Platforms = [store] }, new() { Platforms = ["Nintendo Switch"] }));
    }

    private static GameMetadataIdentityDto Deku(string name, string slug, int? year = null, params string[] platforms) =>
        new() { Source = "dekudeals", Name = name, DekuDealsSlug = slug, Url = "https://www.dekudeals.com/items/" + slug, ReleaseYear = year, Platforms = [.. platforms] };
    private static GameMetadataIdentityDto Steam(string name, int id, int? year = null) =>
        new() { Source = "steam", Name = name, SteamAppId = id, Url = $"https://store.steampowered.com/app/{id}/", ReleaseYear = year, Platforms = ["PC"], ImageUrl = "https://shared.akamai.steamstatic.com/" + id };

    [Fact]
    public void Equal_titles_are_settled_only_by_a_verified_year()
    {
        GameMetadataIdentityDto[] evil = [Deku("Evil 4", "evil-4-2023", 2023), Deku("evil 4", "evil-4")];
        Assert.Equal("evil-4-2023", MetadataEditionMatching.ByYear(evil, "Evil 4", new() { ReleaseYear = 2023 })?.DekuDealsSlug);
        Assert.Equal("evil-4", MetadataEditionMatching.ByYear(evil, "Evil 4", new() { ReleaseYear = 2005 })?.DekuDealsSlug);
        Assert.Null(MetadataEditionMatching.ByYear(evil, "Evil 4", new()));
        Assert.Null(MetadataEditionMatching.ByYear([Deku("Evil 4", "a"), Deku("Evil 4", "b")], "Evil 4", new() { ReleaseYear = 2023 }));
    }

    [Fact]
    public void A_later_PC_release_is_the_same_game_only_when_the_catalog_lists_PC_and_has_no_rival_title()
    {
        var steam = Steam("War", 1, 2022); var console = Deku("War", "war", 2018, "PlayStation 4", "Steam");
        Assert.True(MetadataEditionMatching.SameGameReleasedLaterOnSteam(console, steam, [console, Deku("War 2", "war-2")]));
        Assert.False(MetadataEditionMatching.SameGameReleasedLaterOnSteam(console, steam, [console, Deku("War", "war-2022")]));
        Assert.False(MetadataEditionMatching.SameGameReleasedLaterOnSteam(Deku("War", "war", 2018, "PlayStation 4"), steam, []));
        Assert.False(MetadataEditionMatching.SameGameReleasedLaterOnSteam(Deku("War", "war", 2026, "Steam"), steam, []));
    }

    [Fact]
    public void Candidates_are_games_not_provider_rows()
    {
        var steam = Steam("Evil 4", 10); var used = Steam("Evil 4", 10, 2023); used.ImageUrl = null; var deku = Deku("Evil 4", "evil-4-2023", 2023, "PlayStation 5", "Steam");
        var games = MetadataCandidateGrouping.Group([steam, Steam("Evil 4 Original Soundtrack", 11), Steam("Evil 4 (2005)", 12), deku, Deku("evil 4", "evil-4", 2005), Deku("Tales of a White Witch", "witch")], "Evil 4", [used, deku]);
        Assert.Equal(["Evil 4", "evil 4", "Evil 4 (2005)"], games.Select(game => game.Name));
        Assert.True(games[0].Selected); Assert.False(games[1].Selected);
        Assert.Equal(["steam", "dekudeals"], games[0].Sources.Select(source => source.Source));
        Assert.Equal(2023, games[0].ReleaseYear); Assert.Equal(steam.ImageUrl, games[0].ImageUrl);
        Assert.Equal(["PC", "PlayStation 5"], games[0].Platforms);
    }

    [Fact]
    public void Searching_an_add_on_by_name_still_finds_it_and_the_list_is_bounded()
    {
        Assert.Single(MetadataCandidateGrouping.Group([Steam("Evil 4 Soundtrack", 11)], "Evil 4 Soundtrack", []));
        Assert.Equal(8, MetadataCandidateGrouping.Group(Enumerable.Range(1, 20).Select(id => Steam($"Evil {id}", id)), "Evil", []).Count);
        Assert.Empty(MetadataCandidateGrouping.Group([], "Evil", []));
    }
}
