using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Iceghost.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Iceghost.Api.Data;

public sealed record SessionRow(long MachineId, string Machine, Runtime Runtime, string SessionId, string Cwd, string? Title, SessionState State, DateTimeOffset LastActivity, int PendingCommands, string? LastAction = null, string? Name = null, string? Blocked = null, int? ContextTokens = null, int? ContextWindow = null, int? CacheTtlMinutes = null, PermissionAsk? Ask = null, string? Answered = null, bool Starting = false);
public sealed record CommandRow(long Id, string Text, string Status, string? Output, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt = null, DateTimeOffset? HeartbeatAt = null, bool HasImage = false, bool KeepFailed = false);
public sealed record SessionDetail(SessionRow Session, IReadOnlyList<TranscriptEntry> Tail, IReadOnlyList<CommandRow> Commands);
public sealed record MachineRow(long Id, string Name, string? Hostname, string? Os, DateTimeOffset? LastSeen, string? RunnerVersion = null, bool NotifyNeedsInput = false, bool NotifyDone = false, IReadOnlyList<string>? Agents = null);
/// <summary>A session changed into a state the machine's Telegram flags ask about. Reply = first 300 chars of the last assistant text.</summary>
public sealed record SessionEvent(long MachineId, string Machine, Runtime Runtime, string SessionId, string Cwd, string? Name, SessionState State, string Reply, string? Blocked = null, string? LastAction = null);
public sealed class MachineOfflineException(string message) : Exception(message);
/// <summary>A request the current state does not allow; the message is for the user.</summary>
public sealed class RefusedException(string message) : Exception(message);

public sealed class IceStore
{
    static readonly TimeSpan DeliveredTimeout = TimeSpan.FromHours(6);
    static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(2);
    static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(3);
    readonly DbContextOptions<IceDb> _opts;

    public IceStore(string dbPath)
    {
        _opts = new DbContextOptionsBuilder<IceDb>().UseSqlite($"Data Source={dbPath}").Options;
        // ponytail: EnsureCreated + add-missing-columns, add migrations at the next real schema change
        using var db = Db();
        db.Database.EnsureCreated();
        var cols = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Commands')").ToList();
        foreach (var (col, type) in new[] { ("StartedAt", "TEXT"), ("HeartbeatAt", "TEXT"), ("Image", "BLOB"), ("ImageType", "TEXT"), ("Kind", "TEXT"), ("AskId", "TEXT"), ("Permission", "TEXT"), ("StartId", "TEXT") })
            if (!cols.Contains(col)) db.Database.ExecuteSqlRaw($"ALTER TABLE Commands ADD COLUMN {col} {type} NULL");
        if (!cols.Contains("KeepFailed")) db.Database.ExecuteSqlRaw("ALTER TABLE Commands ADD COLUMN KeepFailed INTEGER NOT NULL DEFAULT 0");
        if (!db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Sessions')").ToList().Contains("LastAction"))
            db.Database.ExecuteSqlRaw("ALTER TABLE Sessions ADD COLUMN LastAction TEXT NULL");
        var scols = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Sessions')").ToList();
        foreach (var (col, type) in new[] { ("Blocked", "TEXT"), ("AskJson", "TEXT"), ("ContextTokens", "INTEGER"), ("ContextWindow", "INTEGER"), ("CacheTtlMinutes", "INTEGER") })
            if (!scols.Contains(col)) db.Database.ExecuteSqlRaw($"ALTER TABLE Sessions ADD COLUMN {col} {type} NULL");
        if (!db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Machines')").ToList().Contains("RunnerVersion"))
            db.Database.ExecuteSqlRaw("ALTER TABLE Machines ADD COLUMN RunnerVersion TEXT NULL");
        var mcols = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Machines')").ToList();
        if (!mcols.Contains("Agents")) db.Database.ExecuteSqlRaw("ALTER TABLE Machines ADD COLUMN Agents TEXT NULL");
        foreach (var col in new[] { "NotifyNeedsInput", "NotifyDone" })
            if (!mcols.Contains(col)) db.Database.ExecuteSqlRaw($"ALTER TABLE Machines ADD COLUMN {col} INTEGER NOT NULL DEFAULT 0");
        db.Database.ExecuteSqlRaw("""CREATE TABLE IF NOT EXISTS "SessionNames" ("MachineId" INTEGER NOT NULL, "SessionId" TEXT NOT NULL, "Name" TEXT NOT NULL, CONSTRAINT "PK_SessionNames" PRIMARY KEY ("MachineId", "SessionId"))""");
    }

    IceDb Db() => new(_opts);

    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public (long Id, string Token) CreateMachine(string name)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        using var db = Db();
        var m = new MachineEntity { Name = name, TokenHash = Hash(token) };
        db.Machines.Add(m);
        db.SaveChanges();
        return (m.Id, token);
    }

    public long? Authenticate(string token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var h = Hash(token);
        using var db = Db();
        return db.Machines.Where(m => m.TokenHash == h).Select(m => (long?)m.Id).FirstOrDefault();
    }

    /// <summary>Sessions whose state changed (old row existed) into NeedsInput / Done that the flags ask about.</summary>
    public static IEnumerable<SessionReport> Transitions(IReadOnlyDictionary<string, SessionState> old, IEnumerable<SessionReport> now, bool needsInput, bool done) =>
        now.Where(s => old.TryGetValue(s.SessionId, out var was) && was != s.State
            && (s.State == SessionState.NeedsInput ? needsInput : s.State == SessionState.Done && done));

    /// <summary>Stores a runner report. Returns the Telegram-worthy state changes (full reports only).</summary>
    public IReadOnlyList<SessionEvent> ApplyReport(long machineId, RunnerReport r, DateTimeOffset now)
    {
        using var db = Db();
        var m = db.Machines.Find(machineId);
        if (m is null) return [];
        var events = new List<SessionEvent>();
        m.Hostname = r.Hostname;
        m.Os = r.Os;
        m.LastSeen = now;
        m.Agents = r.Agents is null ? null : string.Join(',', r.Agents.Distinct().Select(a => a.ToString().ToLowerInvariant())); // a downgraded runner can't start sessions
        if (r.RunnerVersion is not null) m.RunnerVersion = r.RunnerVersion; // old runners omit it: keep the last known
        if (r.Sessions is not null)
        {
            var old = db.Sessions.Where(s => s.MachineId == machineId).ToDictionary(s => s.SessionId, s => s.State);
            // only this machine's rows: the hostname is runner-supplied, so it never selects another machine's data.
            // A re-enrolled PC's stale twin is removed by the admin (Machines > delete cascades to its sessions).
            db.Sessions.RemoveRange(db.Sessions.Where(s => s.MachineId == machineId));
            var fresh = r.Sessions.GroupBy(s => s.SessionId).Select(g => g.OrderByDescending(x => x.LastActivity).First()).ToList(); // duplicate files per id: latest activity wins, ties the first
            if (m.NotifyNeedsInput || m.NotifyDone)
            {
                var names = db.SessionNames.Where(n => n.MachineId == machineId).ToDictionary(n => n.SessionId, n => n.Name);
                events.AddRange(Transitions(old, fresh, m.NotifyNeedsInput, m.NotifyDone).Select(s => new SessionEvent(
                    machineId, m.Name, s.Runtime, s.SessionId, s.Cwd, names.GetValueOrDefault(s.SessionId) ?? s.Title, s.State,
                    Cap(s.Tail?.LastOrDefault(t => t.Role == "assistant")?.Text, 300) ?? "", Kind(s), Cap(s.LastAction))));
            }
            foreach (var s in fresh)
                db.Sessions.Add(new SessionEntity
                {
                    MachineId = machineId, SessionId = s.SessionId, Runtime = s.Runtime, Cwd = s.Cwd, Title = s.Title,
                    State = s.State, LastActivity = s.LastActivity, LastAction = Cap(s.LastAction), Blocked = Kind(s),
                    AskJson = Kind(s) == "permission" && s.Ask is { } ask ? JsonSerializer.Serialize(ask, IceJson.Options) : null,
                    ContextTokens = Pos(s.ContextTokens), ContextWindow = Pos(s.ContextWindow), CacheTtlMinutes = Pos(s.CacheTtlMinutes),
                    TailJson = JsonSerializer.Serialize(s.Tail, IceJson.Options),
                });
        }
        db.SaveChanges();
        return events;
    }

    static string? Kind(SessionReport s) => s.State == SessionState.NeedsInput && s.Blocked is "permission" or "question" ? s.Blocked : null;

    static int? Pos(int? n) => n > 0 ? n : null;

    static string? Cap(string? a, int n = 140) => a is not null && a.Length > n ? a[..(n - 1)] + "…" : a;

    static SessionRow ToRow(SessionEntity s, string machine, int pending, string? name) =>
        new(s.MachineId, machine, s.Runtime, s.SessionId, s.Cwd, s.Title, s.State, s.LastActivity, pending, Cap(s.LastAction), name, s.Blocked, s.ContextTokens, s.ContextWindow, s.CacheTtlMinutes, Ask(s));

    static PermissionAsk? Ask(SessionEntity s) => s.AskJson is null ? null : JsonSerializer.Deserialize<PermissionAsk>(s.AskJson, IceJson.Options);

    static readonly TimeSpan StartGap = TimeSpan.FromMinutes(5); // from a finished first turn to the report that lists the session

    /// <summary>Starts whose session no report lists yet: shown so the first message (or why it failed) is never invisible.</summary>
    static List<CommandEntity> Starting(IceDb db, DateTimeOffset now, long? machineId = null) =>
        db.Commands.Where(c => c.Kind == CommandKind.Start && (machineId == null || c.MachineId == machineId) && c.Output != "dismissed"
                && !db.Sessions.Any(s => s.MachineId == c.MachineId && s.SessionId == c.SessionId)).AsNoTracking().ToList()
            .Where(c => c.Status is "queued" or "delivered" or "running" || c.KeepFailed && c.Status == "failed" || c.Status == "done" && now - (c.HeartbeatAt ?? c.CreatedAt) < StartGap).ToList();

    static SessionRow StartRow(CommandEntity c, string machine, string? name) =>
        new(c.MachineId, machine, c.Runtime, c.SessionId, c.Cwd, Cap(c.Text.Split('\n')[0].Trim(), 80), c.Status == "failed" ? SessionState.Stalled : SessionState.Working,
            c.CreatedAt, c.Status is "queued" or "delivered" or "running" ? 1 : 0, Name: name, Starting: true);

    public IReadOnlyList<SessionRow> ListSessions(DateTimeOffset now)
    {
        using var db = Db();
        Expire(db, now, null);
        var names = db.Machines.ToDictionary(m => m.Id, m => m.Name);
        var pend = db.Commands.Where(c => c.Kind != CommandKind.Answer && (c.Status == "queued" || c.Status == "delivered" || c.Status == "running"))
            .GroupBy(c => new { c.MachineId, c.SessionId }).Select(g => new { g.Key.MachineId, g.Key.SessionId, N = g.Count() })
            .ToList().ToDictionary(x => (x.MachineId, x.SessionId), x => x.N);
        var custom = db.SessionNames.ToDictionary(n => (n.MachineId, n.SessionId), n => n.Name);
        var starting = Starting(db, now).Select(c => StartRow(c, names.GetValueOrDefault(c.MachineId, ""), custom.GetValueOrDefault((c.MachineId, c.SessionId))));
        return db.Sessions.AsEnumerable()
            .Select(s => ToRow(s, names.GetValueOrDefault(s.MachineId, ""), pend.GetValueOrDefault((s.MachineId, s.SessionId)), custom.GetValueOrDefault((s.MachineId, s.SessionId))))
            .Concat(starting)
            .OrderByDescending(r => r.LastActivity).ToList();
    }

    public SessionDetail? GetSession(long machineId, string sessionId, DateTimeOffset now)
    {
        using var db = Db();
        // a Codex session gets its real id only once it runs: links to the id it was created under keep working
        sessionId = db.Commands.Where(c => c.MachineId == machineId && c.StartId == sessionId).Select(c => c.SessionId).FirstOrDefault() ?? sessionId;
        Expire(db, now, machineId);
        var s = db.Sessions.Find(machineId, sessionId);
        var start = s is null ? Starting(db, now, machineId).FirstOrDefault(c => c.SessionId == sessionId) : null;
        if (s is null && start is null) return null;
        var name = db.Machines.Where(m => m.Id == machineId).Select(m => m.Name).FirstOrDefault() ?? "";
        var all = db.Commands.Where(c => c.MachineId == machineId && c.SessionId == sessionId).OrderBy(c => c.Id).ToList();
        var cmds = all.Where(c => c.Kind != CommandKind.Answer).ToList();
        var pending = cmds.Count(c => c.Status is "queued" or "delivered" or "running");
        var tail = s is null ? [] : JsonSerializer.Deserialize<List<TranscriptEntry>>(s.TailJson, IceJson.Options) ?? [];
        var custom = db.SessionNames.Find(machineId, sessionId)?.Name;
        var row = s is null ? StartRow(start!, name, custom) : ToRow(s, name, pending, custom);
        if (row.Ask is { } ask) row = row with { Answered = all.LastOrDefault(c => c.Kind == CommandKind.Answer && c.AskId == ask.Id && c.Status != "failed")?.Text };
        return new(row, tail, cmds.Select(c => new CommandRow(c.Id, c.Text, c.Status, c.Output, c.CreatedAt, c.StartedAt, c.HeartbeatAt, c.ImageType != null, c.KeepFailed)).ToList());
    }

    /// <summary>Sets the user's name for a session (blank clears it). False if the session doesn't exist.</summary>
    public bool RenameSession(long machineId, string sessionId, string? name)
    {
        using var db = Db();
        if (db.Sessions.Find(machineId, sessionId) is null) return false;
        var n = db.SessionNames.Find(machineId, sessionId);
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) { if (n is not null) db.SessionNames.Remove(n); }
        else if (n is null) db.SessionNames.Add(new SessionNameEntity { MachineId = machineId, SessionId = sessionId, Name = name });
        else n.Name = name;
        db.SaveChanges();
        return true;
    }

    public long? Enqueue(long machineId, string sessionId, string text, DateTimeOffset now, byte[]? image = null, string? imageType = null)
    {
        using var db = Db();
        var s = db.Sessions.Find(machineId, sessionId);
        if (s is null) return null;
        Online(db.Machines.Find(machineId), now);
        var c = new CommandEntity { KeepFailed = true, MachineId = machineId, SessionId = sessionId, Runtime = s.Runtime, Cwd = s.Cwd, Text = text, CreatedAt = now, Image = image, ImageType = image is null ? null : imageType };
        db.Commands.Add(c);
        db.SaveChanges();
        return c.Id;
    }

    static void Online(MachineEntity? m, DateTimeOffset now)
    {
        if (m?.LastSeen is not { } seen || now - seen > OnlineWindow)
            throw new MachineOfflineException($"machine offline: {m?.Name} last seen {(m?.LastSeen is { } l ? l.ToString("o") : "never")}");
    }

    /// <summary>Queues the first message of a new session and returns its id. Only in a folder the machine already has a session in (the runner checks again).</summary>
    public string? StartSession(long machineId, Runtime rt, string cwd, string text, string? permission, DateTimeOffset now, byte[]? image = null, string? imageType = null)
    {
        using var db = Db();
        var m = db.Machines.Find(machineId);
        if (m is null) return null;
        Online(m, now);
        if (m.Agents is null) throw new RefusedException("update the runner on this machine to start sessions");
        if (!m.Agents.Split(',').Contains(rt.ToString().ToLowerInvariant())) throw new RefusedException($"{rt} is not installed on this machine");
        if (!StartModes.Ok(rt, permission)) throw new RefusedException("unsupported permission mode");
        if (!db.Sessions.Any(s => s.MachineId == machineId && s.Cwd == cwd)) throw new RefusedException("no session on this machine uses that folder");
        var id = Guid.NewGuid().ToString();
        db.Commands.Add(new CommandEntity
        {
            MachineId = machineId, SessionId = id, StartId = id, Kind = CommandKind.Start, Runtime = rt, Cwd = cwd, Text = text, Permission = permission, KeepFailed = true,
            CreatedAt = now, Image = image, ImageType = image is null ? null : imageType,
        });
        db.SaveChanges();
        return id;
    }

    /// <summary>Queues allow/deny for the prompt the session shows now. False if there is no such session.</summary>
    public bool Answer(long machineId, string sessionId, string askId, bool allow, DateTimeOffset now)
    {
        using var db = Db();
        var s = db.Sessions.Find(machineId, sessionId);
        if (s is null) return false;
        Online(db.Machines.Find(machineId), now);
        if (Ask(s) is not { } ask || ask.Id != askId) throw new RefusedException("this request is no longer waiting");
        if (allow && ask.Cut) throw new RefusedException("too long to show in full: allow it at the PC");
        if (db.Commands.Any(c => c.MachineId == machineId && c.AskId == askId && c.Status != "failed")) throw new RefusedException("already answered");
        db.Commands.Add(new CommandEntity { MachineId = machineId, SessionId = sessionId, Kind = CommandKind.Answer, AskId = askId, Runtime = s.Runtime, Cwd = s.Cwd, Text = allow ? "allow" : "deny", CreatedAt = now });
        db.SaveChanges();
        return true;
    }

    const string HeartbeatExpired = "runner stopped responding (killed or offline)";

    static void Expire(IceDb db, DateTimeOffset now, long? machineId)
    {
        var live = db.Commands.Where(c => (c.Status == "delivered" || c.Status == "running") && (machineId == null || c.MachineId == machineId)).AsNoTracking().ToList();
        foreach (var c in live.Where(c => c.Status == "delivered" && now - c.DeliveredAt >= DeliveredTimeout))
            db.Commands.Where(x => x.Id == c.Id && x.Status == "delivered")
                .ExecuteUpdate(u => u.SetProperty(x => x.Status, "failed").SetProperty(x => x.Output, "no result from runner").SetProperty(x => x.Image, (byte[]?)null));
        foreach (var c in live.Where(c => c.Status == "running" && now - (c.HeartbeatAt ?? c.StartedAt ?? c.DeliveredAt) >= HeartbeatTimeout))
            db.Commands.Where(x => x.Id == c.Id && x.Status == "running")
                .ExecuteUpdate(u => u.SetProperty(x => x.Status, "failed").SetProperty(x => x.Output, HeartbeatExpired).SetProperty(x => x.Image, (byte[]?)null));
    }

    /// <summary>sessionId: the id the agent gave a session this command started, when it differs from ours.</summary>
    public bool Heartbeat(long machineId, long commandId, DateTimeOffset now, string? sessionId = null)
    {
        using var db = Db();
        if (!string.IsNullOrEmpty(sessionId) && sessionId.Length <= 128
            && db.Commands.AsNoTracking().FirstOrDefault(c => c.Id == commandId && c.MachineId == machineId && c.Kind == CommandKind.Start) is { } st && st.SessionId != sessionId)
        {
            db.Commands.Where(c => c.Id == commandId).ExecuteUpdate(u => u.SetProperty(c => c.SessionId, sessionId));
            db.SessionNames.Where(n => n.MachineId == machineId && n.SessionId == st.SessionId).ExecuteUpdate(u => u.SetProperty(n => n.SessionId, sessionId));
        }
        // atomic: only this machine's delivered|running command; first beat flips delivered -> running; a heartbeat-expired one is revived
        return db.Commands.Where(c => c.Id == commandId && c.MachineId == machineId && (c.Status == "delivered" || c.Status == "running" || (c.Status == "failed" && c.Output == HeartbeatExpired)))
            .ExecuteUpdate(u => u.SetProperty(c => c.Status, "running").SetProperty(c => c.Output, (string?)null).SetProperty(c => c.StartedAt, c => c.StartedAt ?? now).SetProperty(c => c.HeartbeatAt, now)) == 1;
    }

    public IReadOnlyList<RunnerCommand> TakeCommands(long machineId, DateTimeOffset now, bool fresh = false, IReadOnlyCollection<long>? held = null)
    {
        using var db = Db();
        // a freshly started runner holds nothing. Messages it had taken but not begun go back in the queue; a turn that had
        // begun may have done half its work, so it is not repeated.
        if (fresh)
        {
            db.Commands.Where(c => c.MachineId == machineId && c.Status == "delivered")
                .ExecuteUpdate(u => u.SetProperty(x => x.Status, "queued").SetProperty(x => x.DeliveredAt, (DateTimeOffset?)null));
            db.Commands.Where(c => c.MachineId == machineId && c.Status == "running")
                .ExecuteUpdate(u => u.SetProperty(x => x.Status, "failed").SetProperty(x => x.Output, "runner restarted before finishing").SetProperty(x => x.Image, (byte[]?)null));
        }
        // still waiting its turn on the runner: the timeout is for commands that got lost, not for a long queue
        if (held is { Count: > 0 })
            db.Commands.Where(c => c.MachineId == machineId && c.Status == "delivered" && held.Contains(c.Id)).ExecuteUpdate(u => u.SetProperty(x => x.DeliveredAt, now));
        Expire(db, now, machineId);
        var taken = new List<CommandEntity>();
        foreach (var c in db.Commands.Where(c => c.MachineId == machineId && c.Status == "queued").OrderBy(c => c.Id).ToList())
            // atomic claim: only one concurrent poll flips queued -> delivered
            if (db.Commands.Where(x => x.Id == c.Id && x.Status == "queued").ExecuteUpdate(u => u.SetProperty(x => x.Status, "delivered").SetProperty(x => x.DeliveredAt, now)) == 1)
                taken.Add(c);
        return taken.Select(c => new RunnerCommand(c.Id, c.Runtime, c.SessionId, c.Cwd, c.Text) { Image = c.Image is null ? null : Convert.ToBase64String(c.Image), ImageType = c.Image is null ? null : c.ImageType, Kind = c.Kind, AskId = c.AskId, Permission = c.Permission }).ToList();
    }

    public bool Complete(long machineId, long commandId, CommandResult r, DateTimeOffset now)
    {
        using var db = Db();
        var c = db.Commands.FirstOrDefault(c => c.Id == commandId && c.MachineId == machineId && (c.Status == "delivered" || c.Status == "running" || (c.Status == "failed" && c.Output == HeartbeatExpired))); // a late result beats the timeout guess
        if (c is null) return false;
        c.Status = r.Ok ? "done" : "failed";
        c.Output = r.Output;
        c.Image = null;
        db.SaveChanges();
        return true;
    }

    /// <summary>Fails a pending command, or takes a failed one off the list. The runner sees heartbeat 404 and stops the turn; a late result is dropped (Complete then returns false).</summary>
    public bool Dismiss(long machineId, string sessionId, long commandId)
    {
        using var db = Db();
        return db.Commands.Where(c => c.Id == commandId && c.MachineId == machineId && c.SessionId == sessionId && c.Kind != CommandKind.Answer
                && (c.Status == "queued" || c.Status == "delivered" || c.Status == "running" || (c.Status == "failed" && c.Output != "dismissed")))
            .ExecuteUpdate(u => u.SetProperty(c => c.Status, "failed").SetProperty(c => c.Output, "dismissed").SetProperty(c => c.Image, (byte[]?)null)) == 1;
    }

    public IReadOnlyList<MachineRow> ListMachines()
    {
        using var db = Db();
        return db.Machines.OrderBy(m => m.Id).AsEnumerable().Select(m => new MachineRow(m.Id, m.Name, m.Hostname, m.Os, m.LastSeen, m.RunnerVersion, m.NotifyNeedsInput, m.NotifyDone, m.Agents?.Split(',', StringSplitOptions.RemoveEmptyEntries))).ToList();
    }

    public bool SetNotify(long id, bool needsInput, bool done)
    {
        using var db = Db();
        return db.Machines.Where(m => m.Id == id).ExecuteUpdate(u => u.SetProperty(m => m.NotifyNeedsInput, needsInput).SetProperty(m => m.NotifyDone, done)) == 1;
    }

    public bool DeleteMachine(long id)
    {
        using var db = Db();
        // explicit deletes too, so cascade never depends on the FK pragma
        db.Sessions.Where(s => s.MachineId == id).ExecuteDelete();
        db.Commands.Where(c => c.MachineId == id).ExecuteDelete();
        db.SessionNames.Where(n => n.MachineId == id).ExecuteDelete();
        return db.Machines.Where(m => m.Id == id).ExecuteDelete() > 0;
    }
}
