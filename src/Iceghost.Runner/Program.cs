using Iceghost.Contracts;
using Iceghost.Runner.Cli;
using Iceghost.Runner.Loop;
using Iceghost.Runner.Adapters;
using Iceghost.Runner.Hooks;
using Iceghost.Runner.Scanning;

namespace Iceghost.Runner;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // called by the agent CLIs on every hooked event: stay fast and silent
        if (args is ["hook", "claude" or "codex", ..])
            return AgentHooks.Run(args[1] == "claude" ? Runtime.Claude : Runtime.Codex, Console.OpenStandardInput(),
                ParseFlags(args.Skip(2)).GetValueOrDefault("--state-dir") ?? RunnerConfig.StateDir(), DateTimeOffset.UtcNow, Console.Out);
        if (args.Length == 0 || args[0] != "run")
        {
            Console.Error.WriteLine("usage: iceghost-runner run [--server URL --token TOKEN [--allow-http]] [--state-dir PATH] [--headless [--foreground]]");
            return 2;
        }

        var flags = ParseFlags(args.Skip(1));
        Console.WriteLine($"iceghost-runner {RunnerInfo.Version}");
        var dir = flags.GetValueOrDefault("--state-dir") ?? RunnerConfig.StateDir();
        var detach = flags.ContainsKey("--headless") && Headless.ShouldDetach(OperatingSystem.IsWindows(),
            !Console.IsInputRedirected && !Console.IsOutputRedirected, Environment.GetEnvironmentVariables(), flags.ContainsKey("--foreground"));
        if (flags.ContainsKey("--headless") && !detach) Headless.Enable(dir); // a detaching parent keeps the terminal until the config is checked
        var server = flags.GetValueOrDefault("--server");
        var token = PickToken(flags, Environment.GetEnvironmentVariable("ICEGHOST_TOKEN"));
        Environment.SetEnvironmentVariable("ICEGHOST_TOKEN", null); // keep it out of spawned agent CLIs and the detached child

        RunnerConfig? cfg;
        try
        {
            cfg = RunnerConfig.Load(dir);
        }
        catch (System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"config.json is invalid: {Path.Combine(dir, "config.json")}");
            return 2;
        }
        var allowHttp = flags.ContainsKey("--allow-http") || cfg?.AllowHttp == true;
        if (RunnerConfig.ServerProblem(server ?? cfg?.Server, allowHttp) is { } bad)
        {
            Console.Error.WriteLine(bad);
            return 2;
        }
        if (server is not null && token is not null)
        {
            cfg = (cfg ?? new RunnerConfig(server, token, new())) with { Server = server, Token = token, AllowHttp = allowHttp };
            RunnerConfig.Save(dir, cfg);
        }
        else if (cfg is null)
        {
            Console.Error.WriteLine("run with --server and --token first");
            return 2;
        }

        if (detach)
        {
            var pid = Headless.Detach(Headless.StripEnrollment(args)); // config.json is saved; keep the token off the daemon's argv
            Console.WriteLine($"iceghost-runner running in the background (pid {pid}), log: {Path.Combine(dir, "runner.log")}");
            return 0;
        }

        var maxTurn =TimeSpan.FromMinutes(cfg.MaxTurnMinutes); // hard cap handed to the adapter; TimeoutMinutes is the idle limit
        using var http = new HttpClient { BaseAddress = new Uri(cfg.Server) };
        var client = new ServerClient(http, cfg.Token);
        var roots = ScanRoots.Default(cfg.Roots);
        foreach (var rt in new[] { Runtime.Claude, Runtime.Codex, Runtime.Pi })
            foreach (var r in roots.For(rt))
                Console.WriteLine($"{rt}: {r}{(Directory.Exists(r) ? "" : " (missing)")}");
        var agents = new List<Runtime>();
        foreach (var rt in new[] { Runtime.Claude, Runtime.Codex, Runtime.Pi })
        {
            var key = rt.ToString().ToLowerInvariant();
            var o = cfg.Exe?.GetValueOrDefault(rt);
            var shown = o ?? ProcessAdapter.ResolveExecutable(key);
            if (o is null ? shown is not null : Path.IsPathRooted(o) && File.Exists(o)) agents.Add(rt);
            Console.WriteLine($"{key}: {shown ?? "not found"}{(o is not null && !(Path.IsPathRooted(o) && File.Exists(o)) ? " (missing)" : "")}");
        }
        var attach = Path.Combine(dir, "attachments");
        try { foreach (var f in Directory.EnumerateFiles(attach).Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7))) File.Delete(f); } catch { } // best effort
        // hooks follow this binary and state dir; "hooks": false in config.json takes them out again
        var (claudeSettings, codexHooks) = AgentHooks.SettingsPaths();
        var hookDir = flags.GetValueOrDefault("--state-dir");
        foreach (var (rt, path) in new[] { ("claude", claudeSettings), ("codex", codexHooks) })
            try { Console.WriteLine("hooks: " + AgentHooks.Edit(path, cfg.Hooks ? AgentHooks.Command(Environment.ProcessPath ?? "iceghost-runner", rt, hookDir) : null)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine($"hooks: {path}: not changed ({e.Message})"); }
        AgentHooks.Prune(dir, DateTime.UtcNow.AddDays(-14));
        var scanner = new SessionScanner(roots, TranscriptReader.Read, (rt, id) => AgentHooks.Read(dir, rt, id));
        var loop = new RunnerLoop(client, scanner.Scan,
            runtime => RuntimeAdapters.For(runtime, cfg.ExtraArgs.GetValueOrDefault(runtime) ?? Array.Empty<string>(), maxTurn, cfg.Exe?.GetValueOrDefault(runtime)),
            TimeProvider.System, Math.Max(1, cfg.MaxParallel), TimeSpan.FromMinutes(cfg.TimeoutMinutes), attach, agents,
            (id, allow) => AgentHooks.Answer(dir, id, allow), on => AgentHooks.SetAnswers(dir, on));

        using var cts = new CancellationTokenSource();
        try
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
        }
        catch (Exception) when (flags.ContainsKey("--headless")) { } // no console to hook once detached

        try
        {
            await loop.RunAsync(cts.Token);
            return 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return 0;
        }
        catch (UnauthorizedRunnerException)
        {
            Console.Error.WriteLine("token rejected: re-enroll this machine");
            return 3;
        }
        finally { AgentHooks.SetAnswers(dir, false); } // waiting hooks stop: nobody can answer now
    }

    // --token wins over the ICEGHOST_TOKEN env value (empty env counts as unset).
    public static string? PickToken(IReadOnlyDictionary<string, string> flags, string? env) =>
        flags.GetValueOrDefault("--token") ?? (string.IsNullOrEmpty(env) ? null : env);

    // ponytail: flag pairs plus --headless/--foreground/--allow-http, no CLI library; add one when subcommands grow
    public static Dictionary<string, string> ParseFlags(IEnumerable<string> args)
    {
        var list = args.ToList();
        var flags = new Dictionary<string, string>();
        for (var i = 0; i < list.Count; i++)
            if (list[i] is "--headless" or "--foreground" or "--allow-http") flags[list[i]] = "true";
            else if (i + 1 < list.Count) flags[list[i]] = list[++i];
        return flags;
    }
}
