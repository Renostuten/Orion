using Microsoft.EntityFrameworkCore;
using Orion.Domain;

namespace Orion.Infrastructure;

public sealed class OrionDb(DbContextOptions<OrionDb> options) : DbContext(options)
{
    public DbSet<Automation> Automations => Set<Automation>();
    public DbSet<AutomationExecution> Executions => Set<AutomationExecution>();
    public DbSet<IncomingEvent> Events => Set<IncomingEvent>();
    public DbSet<ExecutionLog> Logs => Set<ExecutionLog>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Automation>().HasIndex(a => new { a.Enabled, a.NextRunAt });
        model.Entity<Automation>().HasIndex(a => new { a.Enabled, a.Trigger, a.EventSource, a.EventType });
        model.Entity<IncomingEvent>().Property(e => e.Payload).HasColumnType("jsonb");
        model.Entity<IncomingEvent>().HasIndex(e => new { e.Source, e.Type, e.ExternalId }).IsUnique();
        var runs = model.Entity<AutomationExecution>();
        runs.Property(e => e.Usage).HasColumnType("jsonb");
        runs.Property(e => e.DeveloperSpec).HasColumnType("jsonb");
        runs.Property(e => e.DeveloperResult).HasColumnType("jsonb");
        runs.Property(e => e.DeveloperSummary).HasColumnType("jsonb");
        runs.HasIndex(e => new { e.BenchmarkId, e.QueuedAt });
        runs.HasIndex(e => e.DeveloperBatchId);
        runs.ToTable(table => table.HasCheckConstraint("CK_Executions_Owner",
            """("Kind" = 2 AND "AutomationId" IS NULL AND "DeveloperSpec" IS NOT NULL) OR ("Kind" <> 2 AND "AutomationId" IS NOT NULL AND "DeveloperSpec" IS NULL)"""));
        runs.HasIndex(e => new { e.Status, e.AvailableAt });
        runs.HasIndex(e => new { e.AutomationId, e.ScheduledFor }).IsUnique();
        runs.HasIndex(e => new { e.IncomingEventId, e.AutomationId }).IsUnique();
        runs.HasIndex(e => e.QueuedAt);
        runs.HasOne<Automation>().WithMany().HasForeignKey(e => e.AutomationId).OnDelete(DeleteBehavior.Restrict);
        runs.HasOne<IncomingEvent>().WithMany().HasForeignKey(e => e.IncomingEventId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ExecutionLog>().HasOne<AutomationExecution>().WithMany().HasForeignKey(e => e.ExecutionId);
        model.Entity<ExecutionLog>().HasIndex(e => new { e.ExecutionId, e.Id });
    }
}
