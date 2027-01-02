using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class CompanionAccountConfiguration : IEntityTypeConfiguration<CompanionAccount>
{
    public void Configure(EntityTypeBuilder<CompanionAccount> entity)
    {
        entity.ToTable("companion_account");
        entity.HasKey(x => x.UserId);
        entity.Property(x => x.UserId).ValueGeneratedNever();
        entity.HasIndex(x => x.CatalogId).IsUnique();
        entity.HasOne(x => x.User).WithOne().HasForeignKey<CompanionAccount>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
