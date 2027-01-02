using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class CompanionSessionConfiguration : IEntityTypeConfiguration<CompanionSession>
{
    public void Configure(EntityTypeBuilder<CompanionSession> entity)
    {
        entity.ToTable("companion_session");
        entity.HasKey(x => new { x.UserId, x.SessionId });
        entity.Property(x => x.Source).HasMaxLength(32).IsRequired();
        entity.Property(x => x.SourceGameId).HasMaxLength(64).IsRequired();
        entity.Property(x => x.Name).HasMaxLength(256);
        entity.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne(x => x.Game).WithMany().HasForeignKey(x => x.GameId).OnDelete(DeleteBehavior.SetNull);
    }
}
