using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class DailyGamePickConfiguration : IEntityTypeConfiguration<DailyGamePick>
{
    public void Configure(EntityTypeBuilder<DailyGamePick> entity)
    {
        entity.ToTable("daily_game_pick");
        entity.HasKey(pick => new { pick.UserId, pick.DayNumber, pick.FilterKey });
        entity.Property(pick => pick.UserId).HasColumnName("user_id");
        entity.Property(pick => pick.DayNumber).HasColumnName("day_number");
        entity.Property(pick => pick.FilterKey).HasColumnName("filter_key").HasMaxLength(64);
        entity.Property(pick => pick.GameIdsJson).HasColumnName("game_ids_json");
        entity.HasOne<User>().WithMany().HasForeignKey(pick => pick.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
