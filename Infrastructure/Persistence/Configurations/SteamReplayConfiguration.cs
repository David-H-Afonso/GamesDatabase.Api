using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class SteamReplayConfiguration : IEntityTypeConfiguration<SteamReplay>
{
    public void Configure(EntityTypeBuilder<SteamReplay> entity)
    {
        entity.ToTable("steam_replay");
        entity.HasKey(replay => replay.Id);
        entity.Property(replay => replay.Id).HasColumnName("id");
        entity.Property(replay => replay.UserId).HasColumnName("user_id");
        entity.Property(replay => replay.Year).HasColumnName("year");
        entity.Property(replay => replay.DataJson).HasColumnName("data_json").IsRequired();
        entity.Property(replay => replay.FetchedAt).HasColumnName("fetched_at");
        entity.HasIndex(replay => new { replay.UserId, replay.Year }).IsUnique();
        entity.HasOne(replay => replay.User).WithMany().HasForeignKey(replay => replay.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
