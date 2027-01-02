using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class CompanionGrantConfiguration : IEntityTypeConfiguration<CompanionGrant>
{
    public void Configure(EntityTypeBuilder<CompanionGrant> entity)
    {
        entity.ToTable("companion_grant");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.DeviceName).HasMaxLength(100).IsRequired();
        entity.Property(x => x.Scopes).HasMaxLength(128).IsRequired();
        entity.Property(x => x.RedirectUri).HasMaxLength(128).IsRequired();
        entity.Property(x => x.CodeChallenge).HasMaxLength(43).IsRequired();
        entity.Property(x => x.CodeHash).HasMaxLength(64).IsRequired();
        entity.Property(x => x.AccessTokenHash).HasMaxLength(64);
        entity.Property(x => x.RefreshTokenHash).HasMaxLength(64);
        entity.Property(x => x.RenewalKey).HasMaxLength(32).IsRequired();
        entity.Property(x => x.PreviousRefreshTokenHash).HasMaxLength(64);
        entity.Property(x => x.PreviousRefreshExpiresAt);
        entity.HasIndex(x => x.CodeHash).IsUnique();
        entity.HasIndex(x => x.AccessTokenHash).IsUnique();
        entity.HasIndex(x => x.UserId);
        entity.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
