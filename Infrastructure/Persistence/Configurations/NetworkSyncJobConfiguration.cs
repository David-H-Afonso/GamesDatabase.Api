using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GamesDatabase.Api.Infrastructure.Persistence.Configurations;

public sealed class NetworkSyncJobConfiguration : IEntityTypeConfiguration<NetworkSyncJob>
{
    public void Configure(EntityTypeBuilder<NetworkSyncJob> entity)
    {
        entity.ToTable("network_sync_job", table => table.HasCheckConstraint("CK_network_sync_job_active_owner", "active_user_id IS NULL OR active_user_id = user_id"));
        entity.HasKey(job => job.Id);
        entity.Property(job => job.Id).HasColumnName("id");
        entity.Property(job => job.UserId).HasColumnName("user_id");
        entity.Property(job => job.ActiveUserId).HasColumnName("active_user_id");
        entity.Property(job => job.FullSync).HasColumnName("full_sync");
        entity.Property(job => job.State).HasColumnName("state").HasMaxLength(24).IsRequired();
        entity.Property(job => job.CreatedAt).HasColumnName("created_at");
        entity.Property(job => job.StartedAt).HasColumnName("started_at");
        entity.Property(job => job.FinishedAt).HasColumnName("finished_at");
        entity.Property(job => job.TotalGames).HasColumnName("total_games");
        entity.Property(job => job.ProcessedGames).HasColumnName("processed_games");
        entity.Property(job => job.ResultJson).HasColumnName("result_json");
        entity.Property(job => job.Error).HasColumnName("error").HasMaxLength(64);
        entity.HasIndex(job => job.ActiveUserId).IsUnique();
        entity.HasIndex(job => new { job.UserId, job.CreatedAt });
        entity.HasOne(job => job.User).WithMany().HasForeignKey(job => job.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}