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
