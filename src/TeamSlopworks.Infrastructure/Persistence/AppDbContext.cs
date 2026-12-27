using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TeamSlopworks.Infrastructure.Persistence.Entities;

namespace TeamSlopworks.Infrastructure.Persistence;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    protected AppDbContext(DbContextOptions options) : base(options)
    {
    }
    private static readonly ValueConverter<DateTimeOffset, string> UtcDateTimeOffsetConverter = new(
        value => value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture),
        value => DateTimeOffset.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));

    public DbSet<JobEntity> Jobs => Set<JobEntity>();
    public DbSet<IdempotencyRecordEntity> IdempotencyRecords => Set<IdempotencyRecordEntity>();
    public DbSet<JobStatusHistoryEntity> JobStatusHistory => Set<JobStatusHistoryEntity>();
    public DbSet<JobSuggestionEntity> JobSuggestions => Set<JobSuggestionEntity>();
    public DbSet<OperatorDecisionEntity> OperatorDecisions => Set<OperatorDecisionEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<JobEntity>(entity =>
        {
            entity.ToTable("Jobs");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Status).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Language).IsRequired().HasMaxLength(16);
            entity.Property(e => e.FilePath).IsRequired().HasMaxLength(512);
            entity.Property(e => e.IdempotencyKey).HasMaxLength(256);
            entity.Property(e => e.RequestHash).IsRequired().HasMaxLength(128);
            entity.Property(e => e.CreationCorrelationId).HasMaxLength(128);
            entity.Property(e => e.FailureCode).HasMaxLength(64);
            entity.Property(e => e.FailureDetail).HasMaxLength(1024);
            entity.Property(e => e.FailureToolCode).HasMaxLength(64);
            entity.Property(e => e.CreatedAtUtc).HasConversion(UtcDateTimeOffsetConverter);
            entity.Property(e => e.UpdatedAtUtc).HasConversion(UtcDateTimeOffsetConverter);

            entity.HasIndex(e => new { e.Status, e.CreatedAtUtc });
        });

        modelBuilder.Entity<IdempotencyRecordEntity>(entity =>
        {
            entity.ToTable("IdempotencyRecords");
            entity.HasKey(e => e.Key);

            entity.Property(e => e.Key).IsRequired().HasMaxLength(256);
            entity.Property(e => e.RequestHash).IsRequired().HasMaxLength(128);
            entity.Property(e => e.CreatedAtUtc).HasConversion(UtcDateTimeOffsetConverter);

            entity.HasIndex(e => e.JobId);

            entity.HasOne(e => e.Job)
                .WithMany()
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<JobStatusHistoryEntity>(entity =>
        {
            entity.ToTable("JobStatusHistory");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.FromStatus).HasMaxLength(32);
            entity.Property(e => e.ToStatus).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Note).HasMaxLength(512);
            entity.Property(e => e.ChangedAtUtc).HasConversion(UtcDateTimeOffsetConverter);

            entity.HasIndex(e => new { e.JobId, e.ChangedAtUtc });

            entity.HasOne(e => e.Job)
                .WithMany(j => j.StatusHistory)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<JobSuggestionEntity>(entity =>
        {
            entity.ToTable("JobSuggestions");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.AttemptNumber).IsRequired();
            entity.Property(e => e.Action).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(1024);
            entity.Property(e => e.EvidenceJson).IsRequired().HasMaxLength(4096);
            entity.Property(e => e.Confidence).IsRequired();
            entity.Property(e => e.CreatedAtUtc).HasConversion(UtcDateTimeOffsetConverter);
            entity.Property(e => e.AnalysisCorrelationId).HasMaxLength(128);

            entity.HasIndex(e => new { e.JobId, e.AttemptNumber }).IsUnique();

            entity.HasOne(e => e.Job)
                .WithMany()
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OperatorDecisionEntity>(entity =>
        {
            entity.ToTable("OperatorDecisions");
            entity.HasKey(e => e.SuggestionId);

            entity.Property(e => e.JobId).IsRequired();
            entity.Property(e => e.Choice).IsRequired().HasMaxLength(16);
            entity.Property(e => e.Comment).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.DecidedAtUtc).HasConversion(UtcDateTimeOffsetConverter);
            entity.Property(e => e.DecisionCorrelationId).HasMaxLength(128);

            entity.HasIndex(e => e.JobId);

            entity.HasOne(e => e.Suggestion)
                .WithOne(s => s.Decision)
                .HasForeignKey<OperatorDecisionEntity>(e => e.SuggestionId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
