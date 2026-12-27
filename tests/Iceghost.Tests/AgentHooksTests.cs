using System.Text;
using System.Text.Json.Nodes;
using Iceghost.Contracts;
using Iceghost.Runner.Hooks;
using Iceghost.Runner.Scanning;
using Xunit;

namespace Iceghost.Tests;

public class AgentHooksTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    readonly string dir = Directory.CreateTempSubdirectory("ig").FullName;
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    static SessionSnapshot Snap(bool ended, TimeSpan age, bool tool, string text = "x") =>
        new(Runtime.Claude, "s1", @"C:\p", null, Now - age, ended, tool, [new TranscriptEntry("assistant", text, Now - age)]);

    [Fact]
    public void Maps_events()
    {
        Assert.Equal(("s1", new HookStatus("live", null, Now)), AgentHooks.Map("""{"hook_event_name":"SessionStart","session_id":"s1"}""", Now));
        Assert.Equal(new HookStatus("permission", "Bash: rm -rf build", Now),
            AgentHooks.Map("""{"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Bash","tool_input":{"command":"rm -rf build"}}""", Now)?.Status);
        Assert.Equal(new HookStatus("question", "Which DB?", Now),
            AgentHooks.Map("""{"hook_event_name":"PreToolUse","session_id":"s1","tool_name":"AskUserQuestion","tool_input":{"questions":[{"question":"Which DB?"}]}}""", Now)?.Status);
        Assert.Null(AgentHooks.Map("""{"hook_event_name":"PreToolUse","session_id":"s1","tool_name":"Bash"}""", Now));
        Assert.Null(AgentHooks.Map("""{"hook_event_name":"SessionStart","session_id":"../evil"}""", Now)); // no path traversal
        Assert.Null(AgentHooks.Map("not json", Now));
    }

    [Fact]
    public void Run_writes_status_the_scanner_reads()
    {
        var json = """{"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Bash","tool_input":{"command":"ls"}}""";
        Assert.Equal(0, AgentHooks.Run(Runtime.Codex, new MemoryStream(Encoding.UTF8.GetBytes(json)), dir, Now));
        Assert.Equal(new HookStatus("permission", "Bash: ls", Now), AgentHooks.Read(dir, Runtime.Codex, "s1"));
        Assert.Null(AgentHooks.Read(dir, Runtime.Claude, "s1"));
        Assert.Equal(0, AgentHooks.Run(Runtime.Codex, new MemoryStream("garbage"u8.ToArray()), dir, Now)); // never fails the agent
    }

    [Fact]
    public void Classify_with_hooks()
    {
        var perm = new HookStatus("permission", "Bash: ls", Now);
        // permission event shows at once, before the 2-minute guess
        Assert.Equal((SessionState.NeedsInput, "permission"), StateClassifier.Classify(Snap(false, TimeSpan.FromSeconds(5), true), Now, perm));
        // transcript moved past the event (approved / denied): back to the transcript
        Assert.Equal((SessionState.Working, null), StateClassifier.Classify(Snap(false, TimeSpan.Zero, false), Now, perm with { At = Now - TimeSpan.FromMinutes(5) }));
        // hooks live and no permission event: a long pending tool is running, not waiting on you
        var live = new HookStatus("live", null, Now - TimeSpan.FromHours(2));
        Assert.Equal((SessionState.Working, null), StateClassifier.Classify(Snap(false, TimeSpan.FromMinutes(20), true), Now, live));
        Assert.Equal((SessionState.Stalled, null), StateClassifier.Classify(Snap(false, TimeSpan.FromHours(2), true), Now, live));
        // no hooks: the old guess stays
        Assert.Equal((SessionState.NeedsInput, null), StateClassifier.Classify(Snap(false, TimeSpan.FromMinutes(20), true), Now, null));
        Assert.Equal((SessionState.NeedsInput, "question"), StateClassifier.Classify(Snap(true, TimeSpan.FromMinutes(1), false, "Ship it?"), Now, null));
    }

    [Fact]
    public void Install_is_idempotent_and_keeps_other_hooks()
    {
        var other = """{"type":"command","command":"orca-agent-hook.exe claude"}""";
        var root = JsonNode.Parse($$$"""{"model":"opus","hooks":{"Stop":[{"hooks":[{{{other}}}]}],"SessionStart":[{"hooks":[{{{other}}}]}]}}""")!.AsObject();
        var cmd = AgentHooks.Command(@"C:\Users\a b\iceghost-runner.exe", "claude", null);
        Assert.Equal("\"C:/Users/a b/iceghost-runner.exe\" hook claude", cmd);
        AgentHooks.Apply(root, cmd);
        AgentHooks.Apply(root, AgentHooks.Command(@"D:\moved\Iceghost.Runner.exe", "claude", @"D:\state")); // reinstall from elsewhere replaces
        Assert.Equal(2, root["hooks"]!["SessionStart"]!.AsArray().Count); // orca's + ours, once
        Assert.Single(root["hooks"]!["PermissionRequest"]!.AsArray());
        Assert.Equal(AgentHooks.QuestionTools, (string?)root["hooks"]!["PreToolUse"]![0]!["matcher"]);
        AgentHooks.Apply(root, null);
        Assert.Equal(JsonNode.Parse($$$"""{"model":"opus","hooks":{"Stop":[{"hooks":[{{{other}}}]}],"SessionStart":[{"hooks":[{{{other}}}]}]}}""")!.ToJsonString(), root.ToJsonString());
    }

    [Fact]
    public void Edit_at_every_start_writes_only_on_change()
    {
        var p = Path.Combine(dir, "settings.json");
        File.WriteAllText(p, """{ "model": "opus" }""");
        Assert.EndsWith("installed", AgentHooks.Edit(p, "\"C:/r.exe\" hook claude"));
        Assert.Equal("""{ "model": "opus" }""", File.ReadAllText(p + ".iceghost.bak"));
        var once = File.ReadAllText(p);
        Assert.EndsWith("unchanged", AgentHooks.Edit(p, "\"C:/r.exe\" hook claude"));
        Assert.Equal(once, File.ReadAllText(p));
        Assert.EndsWith("removed", AgentHooks.Edit(p, null)); // "hooks": false
        Assert.EndsWith("unchanged", AgentHooks.Edit(p, null));
        Assert.Equal("opus", (string?)JsonNode.Parse(File.ReadAllText(p))!["model"]);
        Assert.True(Iceghost.Runner.Cli.RunnerConfig.Load(WriteConfig("""{"server":"s","token":"t","extraArgs":{}}"""))!.Hooks); // on unless turned off
    }

    string WriteConfig(string json) { var d = Path.Combine(dir, "cfg"); Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "config.json"), json); return d; }

    [Fact]
    public void Edit_skips_missing_agent_and_bad_json()
    {
        Assert.Contains("skipped", AgentHooks.Edit(Path.Combine(dir, "nope", "settings.json"), "x hook claude"));
        var p = Path.Combine(dir, "settings.json");
        File.WriteAllText(p, "{ // comment\n}");
        Assert.Contains("not changed", AgentHooks.Edit(p, "x hook claude"));
        Assert.Equal("{ // comment\n}", File.ReadAllText(p));
    }

    const string Perm = """{"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Bash","tool_input":{"command":"ls"},"transcript_path":"TP"}""";
    static string? Attended(string k) => k == "CLAUDE_CODE_SESSION_ATTENDED" ? "1" : null;
    Task<string> Hook(string json, Func<string, string?>? env = null, Runtime rt = Runtime.Claude) => Task.Run(() =>
    {
        var o = new StringWriter();
        Assert.Equal(0, AgentHooks.Run(rt, new MemoryStream(Encoding.UTF8.GetBytes(json)), dir, DateTimeOffset.UtcNow, o, env ?? Attended));
        return o.ToString();
    });
    async Task<PermissionAsk> Shown(string? not = null)
    {
        for (var i = 0; i < 300; i++) { if (AgentHooks.Read(dir, Runtime.Claude, "s1")?.Ask is { } a && a.Id != not) return a; await Task.Delay(50); }
        throw new Xunit.Sdk.XunitException("no ask");
    }

    [Theory]
    [InlineData(true, "allow")]
    [InlineData(false, "deny")]
    public async Task Waiting_hook_passes_on_the_answer(bool allow, string behavior)
    {
        AgentHooks.SetAnswers(dir, true);
        var run = Hook(Perm);
        var ask = await Shown();
        Assert.Equal(("Bash", "command: ls", false), (ask.Tool, ask.Detail, ask.Cut));
        Assert.False(AgentHooks.Answer(dir, "nope", true));
        Assert.True(AgentHooks.Answer(dir, ask.Id, allow));
        var o = JsonNode.Parse(await run.WaitAsync(TimeSpan.FromSeconds(10)))!["hookSpecificOutput"]!;
        Assert.Equal(("PermissionRequest", behavior), ((string?)o["hookEventName"], (string?)o["decision"]!["behavior"]));
        Assert.Equal("live", AgentHooks.Read(dir, Runtime.Claude, "s1")!.Kind);
        Assert.False(AgentHooks.Answer(dir, ask.Id, true)); // over
    }

    [Fact]
    public async Task Hook_does_not_wait_when_nobody_can_answer()
    {
        var t = TimeSpan.FromSeconds(5);
        Assert.Equal("", await Hook(Perm).WaitAsync(t)); // no runner polling
        AgentHooks.SetAnswers(dir, true);
        Assert.Equal("", await Hook(Perm, k => k == "CLAUDE_CODE_ENTRYPOINT" ? "cli" : k == "CLAUDE_CODE_SESSION_ATTENDED" ? "0" : null).WaitAsync(t)); // a script's claude -p
        Assert.Equal("", await Hook(Perm, rt: Runtime.Codex).WaitAsync(t)); // would freeze its prompt
        Assert.Equal("permission", AgentHooks.Read(dir, Runtime.Codex, "s1")!.Kind);
        AgentHooks.SetAnswers(dir, false);
        Assert.Equal("", await Hook(Perm, k => k == AgentHooks.TurnVar ? "1" : null).WaitAsync(t));
    }

    [Fact]
    public async Task Hook_stops_when_answered_at_the_pc()
    {
        AgentHooks.SetAnswers(dir, true);
        var tp = Path.Combine(dir, "t.jsonl");
        string Use(string id) => $$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{id}}}","name":"Bash","input":{"command":"ls"}}]}}""" + "\n";
        string Result(string id) => $$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":"x"}]}}""" + "\n";
        File.WriteAllText(tp, Use("old") + Result("old"));
        var run = Hook(Perm.Replace("TP", tp.Replace('\\', '/')));
        await Shown();
        File.AppendAllText(tp, Use("new") + Result("other"));
        await Task.Delay(2500);
        Assert.False(run.IsCompleted); // an identical earlier call and someone else's result don't count
        File.AppendAllText(tp, Result("new"));
        Assert.Equal("", await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(AgentHooks.Read(dir, Runtime.Claude, "s1")!.Ask);
    }

    [Fact]
    public async Task Second_prompt_shows_after_the_first()
    {
        AgentHooks.SetAnswers(dir, true);
        var a = Hook(Perm); var first = await Shown();
        var b = Hook(Perm); var second = await Shown(first.Id);
        AgentHooks.Answer(dir, second.Id, true);
        await b.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(first.Id, (await Shown(second.Id)).Id);
        AgentHooks.Answer(dir, first.Id, false);
        Assert.Contains("deny", await a.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Ask_detail_shows_everything_or_says_so()
    {
        static (string Text, bool Cut) D(string j) => AgentHooks.AskDetail(System.Text.Json.JsonDocument.Parse(j).RootElement);
        Assert.Equal(("command: a\nb\nn: 5", false), D("""{"command":"a\nb","n":5}"""));
        Assert.Equal("command: rm \\u202ex", D("""{"command":"rm \u202ex"}""").Text); // right-to-left override
        Assert.True(D($$"""{"c":"{{new string('x', 20_000)}}"}""").Cut);
    }

    [Fact]
    public void Only_claudes_permission_hook_gets_the_long_timeout()
    {
        int T(string agent, string ev) => (int)AgentHooks.Apply(new(), AgentHooks.Command("r", agent, null))["hooks"]![ev]![0]!["hooks"]![0]!["timeout"]!;
        Assert.Equal((AgentHooks.WaitSeconds, 10, 10), (T("claude", "PermissionRequest"), T("claude", "SessionStart"), T("codex", "PermissionRequest")));
    }
}
