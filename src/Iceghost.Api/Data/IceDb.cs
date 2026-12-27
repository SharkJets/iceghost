using Microsoft.EntityFrameworkCore;
using Iceghost.Contracts;

namespace Iceghost.Api.Data;

public sealed class MachineEntity
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string? Hostname { get; set; }
    public string? Os { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string? RunnerVersion { get; set; }
    public bool NotifyNeedsInput { get; set; }
    public bool NotifyDone { get; set; }
    public string? Agents { get; set; } // "claude,codex"; null = old runner
}

public sealed class SessionEntity
{
    public long MachineId { get; set; }
    public string SessionId { get; set; } = "";
    public Runtime Runtime { get; set; }
    public string Cwd { get; set; } = "";
    public string? Title { get; set; }
    public SessionState State { get; set; }
    public DateTimeOffset LastActivity { get; set; }
    public string TailJson { get; set; } = "[]";
    public string? LastAction { get; set; }
    public string? Blocked { get; set; } // permission|question while NeedsInput
    public string? AskJson { get; set; } // PermissionAsk while a hook waits for an answer
    public int? ContextTokens { get; set; }
    public int? ContextWindow { get; set; }
    public int? CacheTtlMinutes { get; set; }
}

public sealed class SessionNameEntity
{
    public long MachineId { get; set; }
    public string SessionId { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class CommandEntity
{
    public long Id { get; set; }
    public long MachineId { get; set; }
    public string SessionId { get; set; } = "";
    public Runtime Runtime { get; set; }
    public string Cwd { get; set; } = "";
    public string Text { get; set; } = "";
    public string Status { get; set; } = "queued"; // queued|delivered|running|done|failed
    public string? Output { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public byte[]? Image { get; set; } // only while pending; cleared when the command finishes
    public string? ImageType { get; set; }
    public string? Kind { get; set; } // CommandKind; null = message
    public string? AskId { get; set; }
    public string? Permission { get; set; } // start only
    public string? StartId { get; set; } // start only: the id the session was created under (Codex replaces it with its own)
    public bool KeepFailed { get; set; } // a failure stays listed until dismissed; false on rows from before this existed
}

public sealed class IceDb(DbContextOptions<IceDb> options) : DbContext(options)
{
    public DbSet<MachineEntity> Machines => Set<MachineEntity>();
    public DbSet<SessionEntity> Sessions => Set<SessionEntity>();
    public DbSet<CommandEntity> Commands => Set<CommandEntity>();
    public DbSet<SessionNameEntity> SessionNames => Set<SessionNameEntity>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<MachineEntity>().HasIndex(m => m.TokenHash).IsUnique();
        b.Entity<SessionEntity>().HasKey(s => new { s.MachineId, s.SessionId });
        b.Entity<SessionEntity>().HasOne<MachineEntity>().WithMany().HasForeignKey(s => s.MachineId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<SessionNameEntity>().HasKey(n => new { n.MachineId, n.SessionId }); // own table: ApplyReport rewrites Sessions
        b.Entity<CommandEntity>().HasOne<MachineEntity>().WithMany().HasForeignKey(c => c.MachineId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<CommandEntity>().HasIndex(c => new { c.MachineId, c.Status });
    }
}
