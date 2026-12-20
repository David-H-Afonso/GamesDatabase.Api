using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class SteamWishlistAnalysisGateConfiguration : IEntityTypeConfiguration<SteamWishlistAnalysisGate>
{
    public void Configure(EntityTypeBuilder<SteamWishlistAnalysisGate> entity)
    {
        entity.ToTable("steam_wishlist_analysis_gate");
        entity.HasKey(gate => gate.Id);
        entity.Property(gate => gate.Id).HasColumnName("id").ValueGeneratedNever();
        entity.Property(gate => gate.NextAllowedAt).HasColumnName("next_allowed_at");
        entity.HasData(new SteamWishlistAnalysisGate { Id = 1, NextAllowedAt = DateTime.UnixEpoch });
    }
}
