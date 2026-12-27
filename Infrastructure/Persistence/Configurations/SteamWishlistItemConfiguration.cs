using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class SteamWishlistItemConfiguration : IEntityTypeConfiguration<SteamWishlistItem>
{
    public void Configure(EntityTypeBuilder<SteamWishlistItem> entity)
    {
        entity.ToTable("steam_wishlist_item", table =>
            table.HasCheckConstraint("CK_steam_wishlist_item_app_id", "steam_app_id > 0"));
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).HasColumnName("id");
        entity.Property(item => item.UserId).HasColumnName("user_id");
        entity.Property(item => item.SteamAppId).HasColumnName("steam_app_id");
        entity.Property(item => item.Name).HasColumnName("name").HasMaxLength(300).IsRequired();
        entity.Property(item => item.Position).HasColumnName("position");
        entity.Property(item => item.FirstImportedAt).HasColumnName("first_imported_at");
        entity.Property(item => item.LastSeenAt).HasColumnName("last_seen_at");
        entity.Property(item => item.RemovedAt).HasColumnName("removed_at");
        entity.Property(item => item.UpdatedAt).HasColumnName("updated_at");
        entity.Property(item => item.HeaderImageUrl).HasColumnName("header_image_url").HasMaxLength(500);
        entity.Property(item => item.OwnedAt).HasColumnName("owned_at");
        entity.Property(item => item.DecisionJson).HasColumnName("decision_json").HasMaxLength(1000);
        entity.HasIndex(item => new { item.UserId, item.SteamAppId }).IsUnique();
        entity.HasIndex(item => new { item.UserId, item.RemovedAt, item.Position });
        entity.HasOne(item => item.User).WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
