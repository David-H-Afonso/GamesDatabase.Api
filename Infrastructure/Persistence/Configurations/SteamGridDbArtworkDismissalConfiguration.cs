using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class SteamGridDbArtworkDismissalConfiguration : IEntityTypeConfiguration<SteamGridDbArtworkDismissal>
{
    public void Configure(EntityTypeBuilder<SteamGridDbArtworkDismissal> entity)
    {
        entity.ToTable("steamgriddb_artwork_dismissal", table =>
            table.HasCheckConstraint("CK_sgdb_artwork_dismissal_role", "role IN ('logo', 'hero', 'cover')"));
        entity.HasKey(item => new { item.UserId, item.SteamGridDbId, item.Role, item.AssetId });
        entity.Property(item => item.UserId).HasColumnName("user_id");
        entity.Property(item => item.SteamGridDbId).HasColumnName("steamgriddb_id");
        entity.Property(item => item.Role).HasColumnName("role").HasMaxLength(8).IsRequired();
        entity.Property(item => item.AssetId).HasColumnName("asset_id");
        entity.Property(item => item.CreatedAt).HasColumnName("created_at");
        entity.HasOne<User>().WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
