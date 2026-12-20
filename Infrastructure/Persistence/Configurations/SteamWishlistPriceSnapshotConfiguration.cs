using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class SteamWishlistPriceSnapshotConfiguration : IEntityTypeConfiguration<SteamWishlistPriceSnapshot>
{
    public void Configure(EntityTypeBuilder<SteamWishlistPriceSnapshot> entity)
    {
        entity.ToTable("steam_wishlist_price_snapshot", table =>
        {
            table.HasCheckConstraint("CK_steam_wishlist_price_status", "status IN ('ok', 'unavailable', 'error', 'unknown')");
            table.HasCheckConstraint("CK_steam_wishlist_price_amount", "final_minor IS NULL OR final_minor >= 0");
            table.HasCheckConstraint("CK_steam_wishlist_price_discount", "discount_percent IS NULL OR discount_percent BETWEEN 0 AND 100");
        });
        entity.HasKey(snapshot => snapshot.Id);
        entity.Property(snapshot => snapshot.Id).HasColumnName("id");
        entity.Property(snapshot => snapshot.UserId).HasColumnName("user_id");
        entity.Property(snapshot => snapshot.SteamAppId).HasColumnName("steam_app_id");
        entity.Property(snapshot => snapshot.Provider).HasColumnName("provider").HasMaxLength(24).IsRequired();
        entity.Property(snapshot => snapshot.Country).HasColumnName("country").HasMaxLength(2).IsRequired();
        entity.Property(snapshot => snapshot.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        entity.Property(snapshot => snapshot.FinalMinor).HasColumnName("final_minor");
        entity.Property(snapshot => snapshot.InitialMinor).HasColumnName("initial_minor");
        entity.Property(snapshot => snapshot.Currency).HasColumnName("currency").HasMaxLength(3);
        entity.Property(snapshot => snapshot.DiscountPercent).HasColumnName("discount_percent");
        entity.Property(snapshot => snapshot.IsFree).HasColumnName("is_free");
        entity.Property(snapshot => snapshot.SourceUrl).HasColumnName("source_url").HasMaxLength(500);
        entity.Property(snapshot => snapshot.CheckedAt).HasColumnName("checked_at");
        entity.HasIndex(snapshot => new { snapshot.UserId, snapshot.SteamAppId, snapshot.Country, snapshot.CheckedAt });
        entity.HasOne<User>().WithMany().HasForeignKey(snapshot => snapshot.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
