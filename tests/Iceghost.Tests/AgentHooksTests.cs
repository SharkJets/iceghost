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
}
