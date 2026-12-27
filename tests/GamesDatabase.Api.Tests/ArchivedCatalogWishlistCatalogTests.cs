using System.Text.Json;
using GamesDatabase.Api.Application.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class ArchivedCatalogWishlistCatalogTests
{
    [Fact]
    public async Task Resolves_royal_edition_and_keeps_trilogies_and_DLC_distinct()
    {
        using var files = new ArchivedCatalogCatalogFixture();
        files.Publish(
            ("Kingdom Come: Deliverance II – Royal Edition, v1.5 + 7 DLCs/Bonuses", "kingdom-come-deliverance-2", "No"),
            ("Kingdom Come: Deliverance – v1.9.7 + 13 DLCs/Bonuses", "kingdom-come-deliverance", "No"),
            ("Apollo Justice: Ace Attorney Trilogy – Build 13820637", "apollo-justice-ace-attorney-trilogy", "No"),
            ("Phoenix Wright: Ace Attorney Trilogy + Bonus Content", "phoenix-wright-ace-attorney-trilogy", "Sí"),
            ("Standalone Game + DLC Named Chapter", "standalone-game", "No"),
            ("Another Game – Enhanced Edition", "another-game", "No"),
            ("Dark Souls 3- v1.15 + 2 DLCs", "dark-souls-3", "No"),
             ("Prototype 2: RADNET Edition + 2 DLCs", "prototype-2", "No"),
             ("The Surge: Complete Edition – ver.42854 (SVN) + 5 DLCs", "the-surge", "No"),
             ("Dying Light v1.6.0 + All DLCs", "dying-light-v1-6-0-all-dlcs", "No"),
             ("Dying Light: Platinum Edition – v1.42.0 + 52 DLCs", "dying-light-platinum-edition", "No"),
            ("Aerial_Knight’s We Never Yield", "aerial_knights-we-never-yield", "No"));
        var catalog = files.Catalog;

        var royal = (await catalog.FindAsync("Kingdom Come: Deliverance II", default)).Observation!;
        Assert.Equal("Royal Edition", royal.Edition);
        Assert.Equal("archivedcatalogDaily", royal.CatalogSource);
        Assert.Equal("without", royal.Variant);
        Assert.EndsWith("/kingdom-come-deliverance-2/", royal.SourceUrl);
        Assert.Equal(files.Clock.Now.UtcDateTime,
            (await catalog.FindAsync("Kingdom Come: Deliverance II Royal Edition", default)).Observation?.CheckedAt);
        Assert.Null((await catalog.FindAsync("Kingdom Come: Deliverance II – Mysteria Ecclesiae", default)).Observation);
        Assert.Null((await catalog.FindAsync("Ace Attorney Trilogy", default)).Observation);
        Assert.Null((await catalog.FindAsync("Standalone Game", default)).Observation);
        Assert.Null((await catalog.FindAsync("Another Game", default)).Observation);
        Assert.Equal("with", (await catalog.FindAsync("Phoenix Wright: Ace Attorney Trilogy", default)).Observation?.Variant);
        Assert.Equal("without", (await catalog.FindAsync("Apollo Justice: Ace Attorney Trilogy", default)).Observation?.Variant);
        Assert.EndsWith("/dark-souls-3/", (await catalog.FindAsync("DARK SOULS™ III", default)).Observation?.SourceUrl);
        var prototype = (await catalog.FindAsync("Prototype® 2", default)).Observation!;
        Assert.EndsWith("/prototype-2/", prototype.SourceUrl);
        Assert.Equal("https://images.example/cover.jpg", prototype.ArchiveDetails?.CoverUrl);
        Assert.Equal(new[] { "Action", "Open world" }, prototype.ArchiveDetails?.Tags);
        Assert.Equal(2, prototype.ArchiveDetails?.ArchiveLinks?.Length);
        Assert.EndsWith("/the-surge/", (await catalog.FindAsync("The Surge", default)).Observation?.SourceUrl);
        Assert.EndsWith("/dying-light-v1-6-0-all-dlcs/", (await catalog.FindAsync("Dying Light", default)).Observation?.SourceUrl);
        Assert.Empty((await catalog.FindAsync("Phoenix Wright: Ace Attorney Trilogy", default)).Observation!.ArchiveDetails!.ArchiveLinks!);
        Assert.Null((await catalog.FindAsync("DARK SOULS™ II", default)).Observation);
    }

    [Fact]
    public async Task Finds_archives_that_Steam_names_differently_and_asks_when_it_is_not_sure()
    {
        using var files = new ArchivedCatalogCatalogFixture();
        files.Publish(
            ("Resident Evil 4 (2023): Gold Edition", "resident-evil-4-2023", "No"),
            ("Resident Evil 4: Ultimate HD Edition – v1.1.0 + Unlocker", "resident-evil-4-ultimate-hd-edition", "No"),
            ("RESIDENT EVIL 2: Deluxe Edition", "resident-evil-2-deluxe-edition", "No"),
            ("Just Cause 4", "just-cause-4", "No"),
            ("Disco Elysium", "disco-elysium", "No"),
            ("Dying Light 2: Stay Human – Ultimate Edition", "dying-light-2-stay-human", "No"),
            ("Mass Effect", "mass-effect", "No"),
            ("Mass Effect: Andromeda – Super Deluxe Edition", "mass-effect-andromeda-super-deluxe-edition", "No"),
            ("Mass Effect 1: Legendary Edition", "mass-effect-1-legendary-edition", "No"),
            ("Mass Effect 2: Legendary Edition", "mass-effect-2-legendary-edition", "No"),
            ("MARVEL Tokon: Fighting Souls", "marvel-tokon-fighting-souls", "No"),
            ("[Chilla’s Art] Shinkansen 0", "chillas-art-shinkansen-0", "No"),
            ("Persona 5 Royal – v1.0.0 + Switch Emulators + 60FPS Mod", "persona-5-royal", "No"),
            ("Persona 5 Royal – v1.3B + Bonus OST", "persona-5-royal-pc", "No"),
            ("shapez 2: Factory – Supporter Edition, 1.0.2-rc1", "shapez-2-factory", "No"),
            ("Voidling Bound", "voidling-bound", "No"),
            ("Scrap Mechanic: Drilling Thunder", "scrap-mechanic-drilling-thunder", "No"),
            ("Beholder 2", "beholder-2", "No"),
            ("Beholder 3", "beholder-3", "No"),
            ("Another Game – Enhanced Edition", "another-game", "No"));
        var catalog = files.Catalog;

        foreach (var (title, year, slug) in new (string, int?, string)[]
        {
            ("Resident Evil 4", 2023, "resident-evil-4-2023"),
            ("Resident Evil 2", 2019, "resident-evil-2-deluxe-edition"),
            ("Just Cause 4 Reloaded", 2018, "just-cause-4"),
            ("Disco Elysium - The Final Cut", 2019, "disco-elysium"),
            ("Dying Light 2 Stay Human: Reloaded Edition", 2022, "dying-light-2-stay-human"),
            ("Mass Effect™: Andromeda Deluxe Edition", 2020, "mass-effect-andromeda-super-deluxe-edition"),
            ("MARVEL Tōkon: Fighting Souls", 2026, "marvel-tokon-fighting-souls"),
            ("[Chilla's Art] Shinkansen 0 | 新幹線 0号", 2024, "chillas-art-shinkansen-0"),
            ("Persona 5 Royal", 2022, "persona-5-royal-pc"),
            ("shapez 2 - Factory", 2026, "shapez-2-factory"),
        })
            Assert.EndsWith($"/{slug}/", (await catalog.FindAsync(title, default, releaseYear: year)).Observation?.SourceUrl);

        foreach (var title in new[] { "Mass Effect™ Legendary Edition", "Voidling Bound: Creature Evolution Shooter", "Scrap Mechanic", "Another Game" })
            Assert.Equal((null, "catalogNeedsReview"), await catalog.FindAsync(title, default));
        foreach (var title in new[] { "Beholder", "Just Cause", "Mass Effect 4", "Persona 5", "Disco" })
            Assert.Equal((null, "catalogNoCandidate"), await catalog.FindAsync(title, default));
        // A name sent by an extension must be the literal one.
        Assert.Null((await catalog.FindAsync("Just Cause 4 Reloaded", default, exactTitle: true)).Observation);
    }

    [Fact]
    public async Task Refreshes_for_new_titles_and_fails_open_for_ambiguous_stale_or_corrupt_publications()
    {
        using var files = new ArchivedCatalogCatalogFixture();
        files.Publish(("New Game", "new-game", "No"), ("New-Game", "new-game-release", "Sí"));
        var catalog = files.Catalog;
        Assert.Equal((null, "catalogNeedsReview"), await catalog.FindAsync("New Game", default));
        Assert.Equal((null, "catalogNoCandidate"), await catalog.FindAsync("Future Game", default));

        files.Clock.Now = files.Clock.Now.AddDays(90);
        Assert.Equal((null, null), await catalog.FindAsync("New Game", default));
        files.Clock.Now = files.Clock.Now.AddMinutes(2);
        files.Publish(("Future Game – v9.1", "future-game", "No"));
        Assert.Equal("without", (await catalog.FindAsync("Future Game", default)).Observation?.Variant);

        files.Clock.Now = files.Clock.Now.AddMinutes(6);
        File.AppendAllText(Path.Combine(files.DirectoryPath, "games.csv"), "\"truncated");
        Assert.Equal((null, null), await catalog.FindAsync("Future Game", default));
    }

    [Fact]
    public async Task Prefers_the_small_export_and_uses_the_full_catalog_when_it_is_missing_or_damaged()
    {
        using var files = new ArchivedCatalogCatalogFixture();
        files.Publish(("Small Export", "small-export", "No"));
        foreach (var (from, to) in new[] { ("status.json", "gdb-status.json"), ("games.csv", "gdb.csv") })
            File.Move(Path.Combine(files.DirectoryPath, from), Path.Combine(files.DirectoryPath, to));
        files.Publish(("Full Catalog", "full-catalog", "No"));
        var catalog = files.Catalog;
        Assert.Equal("without", (await catalog.FindAsync("Small Export", default)).Observation?.Variant);
        Assert.Equal((null, "catalogNoCandidate"), await catalog.FindAsync("Full Catalog", default));

        files.Clock.Now = files.Clock.Now.AddMinutes(6);
        File.AppendAllText(Path.Combine(files.DirectoryPath, "gdb.csv"), "\"truncated");
        Assert.Equal("without", (await catalog.FindAsync("Full Catalog", default)).Observation?.Variant);
    }
}

internal sealed class ArchivedCatalogCatalogFixture : IDisposable
{
    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("gdb-archivedcatalog-").FullName;
    public TestClock Clock { get; } = new();
    private int run;

    public IConfigurationRoot Configuration => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Wishlist:ArchivedCatalog:Directory"] = DirectoryPath }).Build();
    public ArchivedCatalogWishlistCatalog Catalog => new(Configuration, Clock, NullLogger<ArchivedCatalogWishlistCatalog>.Instance);

    public void Publish(params (string Title, string Slug, string Variant)[] rows)
    {
        var now = Clock.Now;
        var with = rows.Count(row => row.Variant == "Sí");
        File.WriteAllText(Path.Combine(DirectoryPath, "status.json"), JsonSerializer.Serialize(new
        {
            run_id = ++run,
            generado = now,
            estado = "ok",
            inicio = now.AddHours(-1),
            fin = now,
            ultimo_exito_completo = now,
            variant_lista_disponible = true,
            variant_lista_count = with,
            errores = Array.Empty<string>(),
            variant_si = with,
            variant_no = rows.Length - with,
            variant_desconocido = 0,
            juegos_activos = rows.Length
        }));
        var details = JsonSerializer.Serialize(new
        {
            cover_url = "https://images.example/cover.jpg",
            wp_tags = new[] { "Action", "Open world", "Action" },
            archivelinks = new[] { new { archivelink = "archivelink:?xt=urn:archiveid:" + new string('A', 40) },
                new { archivelink = "archivelink:?xt=urn:archiveid:" + new string('B', 40) },
                new { archivelink = "archivelink:?xt=urn:archiveid:" + new string('A', 40) + "&dn=Preferred" } }
        }).Replace("\"", "\"\"");
        File.WriteAllLines(Path.Combine(DirectoryPath, "games.csv"),
            new[] { "Juego,Variant,Slug,URL,Primera vez,Última vez,Detalles ArchivedCatalog (JSON)" }.Concat(rows.Select(row =>
                $"\"{row.Title.Replace("\"", "\"\"")}\",{row.Variant},{row.Slug},https://archived-source.invalid/{row.Slug}/,{now:O},{now:O},\"{details}\"")));
    }

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);

    public sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 19, 16, 15, 33, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
