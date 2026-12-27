using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Iceghost.Contracts;
using Iceghost.Runner.Adapters;

namespace Iceghost.Runner.Loop;

public sealed class RunnerLoop(
    ServerClient client,
    Func<DateTimeOffset, IReadOnlyList<SessionReport>> scan,
    Func<Runtime, IRuntimeAdapter> adapters,
    TimeProvider time,
    int maxParallel = 4,
    TimeSpan? idleTimeout = null,
    string? attachDir = null,
    IReadOnlyList<Runtime>? agents = null,
    Func<string, bool, bool>? answer = null,
    Action<bool>? polled = null)
{
    private static readonly TimeSpan ScanEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FullEvery = TimeSpan.FromMinutes(5);
    // ponytail: reports replace the whole list server-side, so a live transcript would resend every session each poll;
    // activity-only changes (tail, LastActivity, LastAction) are batched to this period. Per-session deltas need a server API change.
    private static readonly TimeSpan ActivityEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(15);

    private readonly string _attach = Path.GetFullPath(attachDir ?? Path.Combine(Path.GetTempPath(), "iceghost-attachments"));
    private readonly TimeSpan _idle = idleTimeout ?? TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _slots = new(Math.Max(1, maxParallel));
    private readonly SemaphoreSlim _reportGate = new(1);
    private readonly object _gate = new();
    private readonly Dictionary<(Runtime, string), Queue<RunnerCommand>> _queues = [];
    private readonly HashSet<(Runtime, string)> _running = [];
    private readonly Dictionary<(Runtime, string), (Runtime, string)> _renamed = []; // id Codex gave a session -> the id it was started under
    private readonly HashSet<long> _held = []; // taken from the server, not begun
    private readonly List<Task> _workers = [];
    private volatile UnauthorizedRunnerException? _fatal;

    private string? _lastHash;
    private string? _lastKey;
    private DateTimeOffset _lastFull;
    private bool _force;

    public async Task RunAsync(CancellationToken ct)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try { await LoopAsync(run.Token, ct); }
        finally
        {
            run.Cancel();
            Task[] pending;
            lock (_gate) pending = [.. _workers];
            await Task.WhenAll(pending); // workers swallow their own failures
        }
    }

    private async Task LoopAsync(CancellationToken run, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_fatal is not null) throw _fatal;
                var started = time.GetUtcNow();
                await ReportAsync(run);
                long[] held;
                lock (_gate) held = [.. _held];
                var cmds = await client.PollAsync(run, held);
                polled?.Invoke(client.Answers);
                foreach (var cmd in cmds)
                    if (cmd.Kind == CommandKind.Answer) Answer(cmd, run); // the turn it unblocks is the one running: never queue it behind that
                    else Enqueue(cmd, run);
                backoff = TimeSpan.FromSeconds(1);
                var wait = ScanEvery - (time.GetUtcNow() - started);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, time, run);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (_fatal is not null) { throw _fatal; }
            catch (UnauthorizedRunnerException) { throw; }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{time.GetUtcNow():u} retrying in {backoff.TotalSeconds:0} s: {e.Message}");
                try { await Task.Delay(backoff, time, run); }
                catch (OperationCanceledException) { if (_fatal is not null) throw _fatal; return; }
                backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
            }
        }
    }

    private void Answer(RunnerCommand cmd, CancellationToken ct)
    {
        var ok = false;
        try { ok = cmd.Text is "allow" or "deny" && answer?.Invoke(cmd.AskId ?? "", cmd.Text == "allow") == true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"answer not delivered: {e.Message}"); }
        lock (_gate)
            _workers.Add(Task.Run(async () =>
            {
                try { await PostResultAsync(cmd.Id, new CommandResult(ok, ok ? "" : "this request is no longer waiting"), ct); }
                catch (UnauthorizedRunnerException e) { _fatal = e; }
                catch (Exception) { }
            }));
    }

    // One FIFO per (runtime, session): a session never runs two commands at once, different sessions share maxParallel slots.
    private void Enqueue(RunnerCommand cmd, CancellationToken ct)
    {
        var key = (cmd.Runtime, cmd.SessionId);
        lock (_gate)
        {
            key = _renamed.GetValueOrDefault(key, key);
            _held.Add(cmd.Id);
            if (_queues.TryGetValue(key, out var q)) { q.Enqueue(cmd); return; }
            _queues[key] = new Queue<RunnerCommand>([cmd]);
            _workers.RemoveAll(t => t.IsCompleted);
            _workers.Add(Task.Run(() => DrainAsync(key, ct)));
        }
    }

    private async Task DrainAsync((Runtime, string) key, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                RunnerCommand cmd;
                lock (_gate)
                {
                    var q = _queues[key];
                    if (q.Count == 0)
                    {
                        _queues.Remove(key);
                        foreach (var r in _renamed.Where(r => r.Value == key).Select(r => r.Key).ToList()) _renamed.Remove(r);
                        return;
                    }
                    cmd = q.Dequeue();
                }
                await _slots.WaitAsync(ct);
                try { await ExecuteAsync(cmd, ct); }
                catch (UnauthorizedRunnerException e) { _fatal = e; return; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception) { } // result post failed: server expiry covers it, keep the queue moving
                finally { _slots.Release(); lock (_gate) _held.Remove(cmd.Id); }
            }
        }
        catch (OperationCanceledException) { } // shutdown while waiting for a slot
    }

    private async Task ExecuteAsync(RunnerCommand cmd, CancellationToken ct)
    {
        // never trust server-sent Runtime/Cwd: only run for sessions this machine actually scanned
        // a new session only starts in a folder that already has one, with a permission mode from the short list
        var start = cmd.Kind == CommandKind.Start;
        var sessions = scan(time.GetUtcNow());
        var known = sessions.FirstOrDefault(s => s.Runtime == cmd.Runtime && s.SessionId == cmd.SessionId);
        var problem = cmd.Kind is not (null or CommandKind.Start) ? "update the runner on this machine"
            : !start ? known is null ? "unknown session on this machine" : null
            : known is not null || !Guid.TryParse(cmd.SessionId, out _) ? "invalid id for a new session"
            : !sessions.Any(s => s.Cwd == cmd.Cwd) ? "no session on this machine uses that folder"
            : !StartModes.Ok(cmd.Runtime, cmd.Permission) ? "unsupported permission mode" : null;
        if (problem is not null)
        {
            await PostResultAsync(cmd.Id, new CommandResult(false, problem), ct);
            return;
        }
        // dismissed/expired while queued behind another command (or across a server restart): don't run it
        try
        {
            if (!await client.HeartbeatAsync(cmd.Id, ct))
            {
                Console.Error.WriteLine($"command {cmd.Id} no longer active on server (dismissed or expired), skipping");
                return;
            }
        }
        catch (Exception e) when (e is not UnauthorizedRunnerException && !ct.IsCancellationRequested) { } // server may be down: run anyway
        cmd = start ? cmd with { AttachDir = null } : cmd with { Runtime = known!.Runtime, Cwd = known.Cwd, Permission = known.Permission, AttachDir = null }; // AttachDir is runner-local, never trusted from the server
        if (cmd.Image is not null)
        {
            string? fail = null;
            try
            {
                var bytes = Convert.FromBase64String(cmd.Image);
                if (Attachment.Ext(cmd.ImageType, bytes) is not { } ext) fail = "bad attachment";
                else
                {
                    Directory.CreateDirectory(_attach);
                    var path = Path.Combine(_attach, cmd.Id + ext);
                    await File.WriteAllBytesAsync(path, bytes, ct);
                    cmd = cmd with
                    {
                        Text = (cmd.Text.Trim().Length > 0 ? cmd.Text : "See the attached screenshot.") + "\n\n[Screenshot attached: " + path + "]",
                        Image = null, AttachDir = _attach,
                    };
                }
            }
            catch (FormatException) { fail = "bad attachment"; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { fail = $"attachment not saved: {e.Message}"; }
            if (fail is not null) { await PostResultAsync(cmd.Id, new CommandResult(false, fail), ct); return; }
        }
        var key = (cmd.Runtime, cmd.SessionId);

        lock (_gate) _running.Add(key);
        try
        {
            try { await ReportAsync(ct); } // show the session as Working while it runs
            catch (Exception e) when (e is not UnauthorizedRunnerException && !ct.IsCancellationRequested) { }

            using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var idled = false;
            var gone = false;
            string? renamed = null;
            void Rename(string id)
            {
                if (renamed is not null || id == cmd.SessionId) return;
                lock (_gate) { _renamed[(cmd.Runtime, id)] = key; _running.Add((cmd.Runtime, id)); }
                renamed = id;
                _ = Tell(); // now, not at the next beat: the UI is waiting on the old id
            }
            async Task Tell() { try { await client.HeartbeatAsync(cmd.Id, ct, renamed); } catch (Exception) { } } // the next beat repeats it
            var monitor = MonitorAsync(cmd, () => renamed, turn, () => idled = true, () => gone = true, ct);
            CommandResult result;
            try { result = start ? await adapters(cmd.Runtime).StartAsync(cmd, Rename, turn.Token) : await adapters(cmd.Runtime).SendAsync(cmd, turn.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { result = new CommandResult(false, e.Message); }
            turn.Cancel();
            await monitor;
            if (gone) Console.Error.WriteLine($"command {cmd.Id} dismissed on server, stopped"); // nobody is waiting for a result
            else
            {
                if (idled) result = new CommandResult(false, $"stopped: no activity for {_idle.TotalMinutes:0.##} min");
                await PostResultAsync(cmd.Id, result, ct);
            }
        }
        finally { lock (_gate) { _running.Remove(key); _running.RemoveWhere(r => _renamed.TryGetValue(r, out var k) && k == key); } }
        _force = true;
        await ReportAsync(ct);
    }

    private static readonly TimeSpan[] ResultRetries = [.. new[] { 2.0, 5, 10, 20, 30, 60 }.Select(TimeSpan.FromSeconds)];

    // Rides out a server outage/reboot; 404 means the command is gone (dismissed/expired) so there is nothing to deliver.
    private async Task PostResultAsync(long id, CommandResult r, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            try { await client.ResultAsync(id, r, ct); return; }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { return; }
            catch (Exception e) when (e is not UnauthorizedRunnerException && !ct.IsCancellationRequested)
            {
                if (i == ResultRetries.Length) { Console.Error.WriteLine($"result for command {id} not delivered, giving up: {e.Message}"); return; }
                await Task.Delay(ResultRetries[i], time, ct);
            }
        }
    }

    // Heartbeat every 15 s while the adapter runs, cancel the turn when the transcript has gone quiet for _idle or the server dropped the command.
    private async Task MonitorAsync(RunnerCommand cmd, Func<string?> renamed, CancellationTokenSource turn, Action onIdle, Action onGone, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        try
        {
            while (true)
            {
                try { if (!await client.HeartbeatAsync(cmd.Id, turn.Token, renamed())) { onGone(); turn.Cancel(); return; } }
                catch (UnauthorizedRunnerException e) { _fatal = e; turn.Cancel(); return; }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"heartbeat for command {cmd.Id} failed: {e.Message}");
                }
                await Task.Delay(HeartbeatEvery, time, turn.Token);
                var now = time.GetUtcNow();
                SessionReport? session;
                try { session = scan(now).FirstOrDefault(s => s.Runtime == cmd.Runtime && s.SessionId == (renamed() ?? cmd.SessionId)); }
                catch (Exception e) { Console.Error.WriteLine($"scan failed: {e.Message}"); continue; } // must not take the turn, or its heartbeat, down
                if (session?.Ask is not null) started = now; // waiting for the user is not idling
                var last = session?.LastActivity ?? started;
                if (now - (last > started ? last : started) >= _idle) { onIdle(); turn.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReportAsync(CancellationToken ct)
    {
        await _reportGate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            var sessions = scan(now);
            HashSet<(Runtime, string)> running;
            lock (_gate) running = [.. _running];
            if (running.Count > 0)
                sessions = sessions.Select(s => s.Ask is null && running.Contains((s.Runtime, s.SessionId))
                    ? s with { State = SessionState.Working } : s).ToList();
            var sorted = sessions.OrderBy(s => s.Runtime).ThenBy(s => s.SessionId, StringComparer.Ordinal).ToList(); // scan order is by mtime: a write reorders
            var hash = Hash(sorted);
            var key = Hash(sorted.Select(s => s with { LastActivity = default, Tail = [], LastAction = null }).ToList()); // set, states, titles
            var full = running.Count > 0 || _force || key != _lastKey || now - _lastFull >= FullEvery
                || (hash != _lastHash && now - _lastFull >= ActivityEvery);
            await client.ReportAsync(new RunnerReport(Environment.MachineName, RuntimeInformation.OSDescription, full ? sessions : null) { RunnerVersion = RunnerInfo.Version, Agents = agents }, ct);
            if (running.Count > 0) { _lastHash = _lastKey = null; return; } // transient Working override: next report must be full
            if (full) { _lastHash = hash; _lastKey = key; _lastFull = now; }
            _force = false;
        }
        finally { _reportGate.Release(); }
    }

    private static string Hash(IReadOnlyList<SessionReport> s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(s, IceJson.Options))));
}
