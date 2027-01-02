using Microsoft.EntityFrameworkCore;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Common;
using Microsoft.Data.Sqlite;

namespace GamesDatabase.Api.Infrastructure.Persistence;

public class GamesDbContext : DbContext
{
    public GamesDbContext(DbContextOptions<GamesDbContext> options) : base(options)
    {
        // Desactivar lazy loading para evitar ciclos
        ChangeTracker.LazyLoadingEnabled = false;
        if (Database.IsSqlite() && Database.GetDbConnection() is SqliteConnection connection)
        {
            NameSearchMatching.Register(connection);
            ReleaseDateMatching.Register(connection);
        }
    }

    /// <summary>Set while a copy is restored: dates and flags come from the copy, not from "now".</summary>
    public bool PreserveStoredValues { get; set; }

    public override int SaveChanges()
    {
        UpdateTimestamps();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        UpdateTimestamps();
        return base.SaveChangesAsync(cancellationToken);
    }

    // What a Steam sync writes on every run. Copies still need it, but "last modified" must not move.
    private static readonly HashSet<string> SteamSyncProperties =
    [
        nameof(Game.SteamPlaytimeForever), nameof(Game.SteamPlaytime2Weeks), nameof(Game.SteamLastSynced),
        nameof(Game.SteamCompletionPreserved), nameof(Game.SteamAchievementsSource), nameof(Game.SteamAchievementsSyncedAt),
        nameof(Game.SteamAchievementsLastError), nameof(Game.SteamAchievementSchemaVersion), nameof(Game.SteamAchievementSchemaHash)
    ];

    private void UpdateTimestamps()
    {
        if (PreserveStoredValues) return;
        var entities = ChangeTracker.Entries()
            .Where(e => e.Entity is Game or GameView or Playlist or User or GameReplay);

        foreach (var entry in entities)
        {
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity is Game game)
                {
                    game.CreatedAt = DateTime.UtcNow;
                    game.UpdatedAt = game.CreatedAt;
                }
                else if (entry.Entity is GameView view)
                {
                    view.CreatedAt = DateTime.UtcNow;
                    view.UpdatedAt = DateTime.UtcNow;
                }
                else if (entry.Entity is Playlist playlist)
                {
                    playlist.CreatedAt = DateTime.UtcNow;
                    playlist.UpdatedAt = playlist.CreatedAt;
                }
                else if (entry.Entity is User user)
                {
                    user.CreatedAt = DateTime.UtcNow;
                    user.UpdatedAt = DateTime.UtcNow;
                }
                else if (entry.Entity is GameReplay replay && entry.State == EntityState.Added)
                {
                    replay.CreatedAt = DateTime.UtcNow;
                    replay.UpdatedAt = DateTime.UtcNow;
                }
            }
            else if (entry.State == EntityState.Modified)
            {
                if (entry.Entity is Game game)
                {
                    // Only mark as modified if it's not just the ModifiedSinceExport flag being updated
                    var modifiedProperties = entry.Properties
                        .Where(p => p.IsModified && p.Metadata.Name != "ModifiedSinceExport" && p.Metadata.Name != "UpdatedAt")
                        .ToList();

                    if (modifiedProperties.Any())
                    {
                        // Focus and the Steam tab sync by themselves: that is not the person editing the game.
                        if (modifiedProperties.Any(p => !SteamSyncProperties.Contains(p.Metadata.Name))) game.UpdatedAt = DateTime.UtcNow;
                        game.ModifiedSinceExport = true;
                    }

                    entry.Property("CreatedAt").IsModified = false;
                }
                else if (entry.Entity is GameView view)
                {
                    if (entry.Property(nameof(GameView.PinnedSlot)).IsModified) view.ModifiedSinceExport = true;
                    // Export bookkeeping and recent usage are not configuration edits.
                    var modifiedProperties = entry.Properties
                        .Where(p => p.IsModified && p.Metadata.Name != "ModifiedSinceExport" && p.Metadata.Name != "UpdatedAt" && p.Metadata.Name != "LastUsedAt" && p.Metadata.Name != "PinnedSlot" && p.Metadata.Name != "PlaylistCreatedAt")
                        .ToList();

                    if (modifiedProperties.Any())
                    {
                        view.UpdatedAt = DateTime.UtcNow;
                        view.ModifiedSinceExport = true;
                    }

                    entry.Property("CreatedAt").IsModified = false;
                }
                else if (entry.Entity is Playlist playlist)
                {
                    var modifiedProperties = entry.Properties
                        .Where(p => p.IsModified && p.Metadata.Name != "ModifiedSinceExport" && p.Metadata.Name != "UpdatedAt" && p.Metadata.Name != "Pinned" && p.Metadata.Name != "LastOpenedAt")
                        .ToList();

                    if (modifiedProperties.Any())
                    {
                        playlist.UpdatedAt = DateTime.UtcNow;
                        playlist.ModifiedSinceExport = true;
                    }

                    entry.Property("CreatedAt").IsModified = false;
                }
                else if (entry.Entity is User user)
                {
                    user.UpdatedAt = DateTime.UtcNow;
                    entry.Property("CreatedAt").IsModified = false;
                }
                else if (entry.Entity is GameReplay replayModified)
                {
                    replayModified.UpdatedAt = DateTime.UtcNow;
                    entry.Property("CreatedAt").IsModified = false;
                }
            }
        }
    }
    public DbSet<User> Users { get; set; }
    public DbSet<Game> Games { get; set; }
    public DbSet<GamePlatform> GamePlatforms { get; set; }
    public DbSet<GamePlayWith> GamePlayWiths { get; set; }
    public DbSet<GamePlayedStatus> GamePlayedStatuses { get; set; }
    public DbSet<GameStatus> GameStatuses { get; set; }
    public DbSet<GameView> GameViews { get; set; }
    public DbSet<Playlist> Playlists { get; set; }
    public DbSet<PlaylistItem> PlaylistItems { get; set; }
    public DbSet<GamePlayWithMapping> GamePlayWithMappings { get; set; }
    public DbSet<GameExportCache> GameExportCaches { get; set; }
    public DbSet<GameViewExportCache> GameViewExportCaches { get; set; }
    public DbSet<GameReplayType> GameReplayTypes { get; set; }
    public DbSet<GameReplay> GameReplays { get; set; }
    public DbSet<GameHistoryEntry> GameHistoryEntries { get; set; }
    public DbSet<BackupSchedule> BackupSchedules { get; set; }
    public DbSet<SteamAchievement> SteamAchievements { get; set; }
    public DbSet<SteamAchievementSet> SteamAchievementSets { get; set; }
    public DbSet<SteamAppCache> SteamAppCaches { get; set; }
    public DbSet<SteamWishlistItem> SteamWishlistItems { get; set; }
    public DbSet<SteamWishlistPriceSnapshot> SteamWishlistPriceSnapshots { get; set; }
    public DbSet<SteamWishlistAnalysisJob> SteamWishlistAnalysisJobs { get; set; }
    public DbSet<SteamWishlistAnalysisGate> SteamWishlistAnalysisGates { get; set; }
    public DbSet<SteamReplay> SteamReplays { get; set; }
    public DbSet<SteamMatchDismissal> SteamMatchDismissals { get; set; }
    public DbSet<DuplicateGameDismissal> DuplicateGameDismissals { get; set; }
    public DbSet<RefreshToken> RefreshTokens { get; set; }
    public DbSet<HouseholdConnection> HouseholdConnections { get; set; }
    public DbSet<HouseholdAuthorizationCode> HouseholdAuthorizationCodes { get; set; }
    public DbSet<HouseholdAccessToken> HouseholdAccessTokens { get; set; }
    public DbSet<HouseholdRefreshToken> HouseholdRefreshTokens { get; set; }
    public DbSet<CompanionAccount> CompanionAccounts { get; set; }
    public DbSet<CompanionGrant> CompanionGrants { get; set; }
    public DbSet<CompanionSession> CompanionSessions { get; set; }
    public DbSet<CollectionPreferences> CollectionPreferences { get; set; }
    public DbSet<DailyGamePick> DailyGamePicks { get; set; }
    public DbSet<OnboardingState> OnboardingStates { get; set; }
    public DbSet<MetadataAutofillJob> MetadataAutofillJobs { get; set; }
    public DbSet<SteamGridDbArtworkDismissal> SteamGridDbArtworkDismissals { get; set; }
    public DbSet<NetworkSyncJob> NetworkSyncJobs { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(GamesDbContext).Assembly);
        modelBuilder.HasDbFunction(typeof(NameSearchMatching).GetMethod(nameof(NameSearchMatching.SqlMatch))!).HasName("gdb_name_match");
        modelBuilder.HasDbFunction(typeof(NameSearchMatching).GetMethod(nameof(NameSearchMatching.SqlSearch))!).HasName("gdb_name_search");
        modelBuilder.HasDbFunction(typeof(ReleaseDateMatching).GetMethod(nameof(ReleaseDateMatching.OnOrAfter))!).HasName("gdb_release_on_or_after");
        modelBuilder.HasDbFunction(typeof(ReleaseDateMatching).GetMethod(nameof(ReleaseDateMatching.InYear))!).HasName("gdb_release_in_year");
    }
}
