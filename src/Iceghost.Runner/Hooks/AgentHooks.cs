using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Iceghost.Contracts;
using Iceghost.Runner.Scanning;

namespace Iceghost.Runner.Hooks;

/// <summary>Last hook event for a session. Kind: "live" (hooks fire for it), "permission" or "question" (blocked on you).</summary>
public sealed record HookStatus(string Kind, string? Detail, DateTimeOffset At)
{
    /// <summary>Set while the hook that wrote this is still waiting for a remote answer.</summary>
    public PermissionAsk? Ask { get; init; }
}

/// <summary>Claude Code and Codex hooks (same stdin JSON) write one small status file per session; the scanner reads it.</summary>
public static partial class AgentHooks
{
    public const string QuestionTools = "AskUserQuestion|request_user_input";
    static readonly string[] Events = ["SessionStart", "PermissionRequest", "PreToolUse"];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeId();

    static string Dir(string stateDir) => Path.Combine(stateDir, "hooks");
    static string File_(string stateDir, Runtime rt, string id) => Path.Combine(Dir(stateDir), $"{rt.ToString().ToLowerInvariant()}-{id}.json");

    /// <summary>Maps one hook payload to a status; null for events we ignore.</summary>
    public static (string SessionId, HookStatus Status)? Map(string json, DateTimeOffset now)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            if (Str(r, "session_id") is not { } id || !SafeId().IsMatch(id)) return null;
            var input = r.TryGetProperty("tool_input", out var ti) ? ti : default;
            var tool = Str(r, "tool_name");
            HookStatus? s = Str(r, "hook_event_name") switch
            {
                "SessionStart" => new("live", null, now),
                "PermissionRequest" when tool is not null && QuestionTools.Split('|').Contains(tool) => new("question", Question(input) ?? tool, now), // needs an answer, not a yes
                "PermissionRequest" => new("permission", TranscriptReader.ToolAction(tool, input), now),
                "PreToolUse" when tool is not null && QuestionTools.Split('|').Contains(tool) => new("question", Question(input) ?? tool, now),
                _ => null,
            };
            return s is null ? null : (id, s);
        }
        catch (JsonException) { return null; }
    }

    static string? Question(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array
            ? qs.EnumerateArray().Select(q => Str(q, "question")).FirstOrDefault(q => !string.IsNullOrWhiteSpace(q)) is { } t
                ? t.Length <= 300 ? t : t[..299] + "…" : null
            : null;

    /// <summary>The `hook` subcommand: never fails the agent. Writes stdout only to pass on a remote allow/deny (some hook events read it as a decision).</summary>
    public static int Run(Runtime rt, Stream stdin, string stateDir, DateTimeOffset now, TextWriter? stdout = null, Func<string, string?>? env = null)
    {
        try
        {
            using var sr = new StreamReader(stdin, System.Text.Encoding.UTF8);
            var json = sr.ReadToEnd();
            if (Map(json, now) is not { } m) return 0;
            var (id, s) = m;
            Directory.CreateDirectory(Dir(stateDir));
            // Codex shows its own prompt only after the hook returns, so waiting would freeze it at the PC: Claude only
            if (stdout is not null && rt == Runtime.Claude && s.Kind == "permission" && CanWait(env ?? Environment.GetEnvironmentVariable) && AnswersOn(stateDir))
                Wait(json, id, s, stateDir, stdout);
            else Write(stateDir, rt, id, s);
        }
        catch (Exception) { } // best effort: a missing status just means the transcript heuristics apply
        return 0;
    }

    static void Write(string stateDir, Runtime rt, string id, HookStatus s)
    {
        var path = File_(stateDir, rt, id);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, IceJson.Options));
        File.Move(tmp, path, overwrite: true);
    }

    // ---- remote answers. Claude shows its prompt at the PC while the hook runs and takes whichever answer comes first.
    // ask-ID: exists, and is touched, while a hook waits. ans-ID: the runner's allow|deny for it. answers.on: touched while a runner is polling.

    public const string TurnVar = "ICEGHOST_TURN"; // set on turns the runner starts
    public const int WaitSeconds = 6 * 60 * 60; // the longest turn, see maxTurnMinutes
    static readonly TimeSpan AskAlive = TimeSpan.FromMinutes(1), AnswersFresh = TimeSpan.FromMinutes(5);

    static string AskFile(string stateDir, string askId) => Path.Combine(Dir(stateDir), "ask-" + askId);
    static string AnswerFile(string stateDir, string askId) => Path.Combine(Dir(stateDir), "ans-" + askId);
    static string AnswersFile(string stateDir) => Path.Combine(Dir(stateDir), "answers.on");
    static bool Fresh(string path, TimeSpan max) => File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < max;

    /// <summary>Someone can see the prompt (a terminal) or IceGhost started the turn. A script's own `claude -p` must not hang on it.</summary>
    static bool CanWait(Func<string, string?> env) =>
        env(TurnVar) == "1" || (env("CLAUDE_CODE_SESSION_ATTENDED") is { Length: > 0 } a ? a == "1" : env("CLAUDE_CODE_ENTRYPOINT") == "cli");

    static bool AnswersOn(string stateDir) => Fresh(AnswersFile(stateDir), AnswersFresh);

    /// <summary>Called by the runner after each poll of a server that can send answers; false when it stops.</summary>
    public static void SetAnswers(string stateDir, bool on)
    {
        try
        {
            if (!on) { File.Delete(AnswersFile(stateDir)); return; }
            Directory.CreateDirectory(Dir(stateDir));
            File.WriteAllText(AnswersFile(stateDir), "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Hands an answer to the waiting hook. False when nothing waits for it any more.</summary>
    public static bool Answer(string stateDir, string askId, bool allow)
    {
        if (!SafeId().IsMatch(askId) || !Fresh(AskFile(stateDir, askId), AskAlive)) return false;
        var tmp = AnswerFile(stateDir, askId) + ".tmp";
        File.WriteAllText(tmp, allow ? "allow" : "deny");
        File.Move(tmp, AnswerFile(stateDir, askId), overwrite: true);
        return true;
    }

    const int DetailMax = 20_000;

    [GeneratedRegex(@"[\p{Cc}\p{Cf}-[\n\t]]")]
    private static partial Regex Invisible();

    /// <summary>Everything the tool would do, as "name: value" lines. Invisible characters are escaped: they could make a command read as another one.</summary>
    public static (string Text, bool Cut) AskDetail(JsonElement input)
    {
        var t = input.ValueKind == JsonValueKind.Object
            ? string.Join('\n', input.EnumerateObject().Select(p => $"{p.Name}: {(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())}"))
            : "";
        t = Invisible().Replace(t.Replace("\r\n", "\n"), m => $"\\u{(int)m.Value[0]:x4}");
        return t.Length <= DetailMax ? (t, false) : (t[..DetailMax], true);
    }

    static void Wait(string json, string id, HookStatus s, string stateDir, TextWriter stdout)
    {
        using var d = JsonDocument.Parse(json);
        var input = d.RootElement.TryGetProperty("tool_input", out var ti) ? ti : default;
        var tool = Str(d.RootElement, "tool_name") ?? "";
        var (detail, cut) = AskDetail(input);
        var ask = new PermissionAsk(Guid.NewGuid().ToString("N"), tool, detail, cut);
        s = s with { Ask = ask };
        var (askFile, answer) = (AskFile(stateDir, ask.Id), AnswerFile(stateDir, ask.Id));
        var transcript = new ToolWatch(TranscriptOf(d.RootElement), tool, input);
        File.WriteAllText(askFile, "");
        try
        {
            Write(stateDir, Runtime.Claude, id, s);
            var end = DateTime.UtcNow.AddSeconds(WaitSeconds - 60);
            for (var n = 1; DateTime.UtcNow < end; n++)
            {
                if (File.Exists(answer))
                {
                    var allow = File.ReadAllText(answer) == "allow";
                    var decision = allow ? new JsonObject { ["behavior"] = "allow" } : new JsonObject { ["behavior"] = "deny", ["message"] = "The user denied this from IceGhost." };
                    stdout.Write(new JsonObject { ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PermissionRequest", ["decision"] = decision } }.ToJsonString());
                    stdout.Flush();
                    return;
                }
                if (n % 4 == 0 && transcript.Finished()) return; // answered at the PC
                if (n % 20 == 0)
                {
                    if (!AnswersOn(stateDir)) return; // the runner stopped: nobody can answer, and we would keep its exe locked
                    try
                    {
                        File.SetLastWriteTimeUtc(askFile, DateTime.UtcNow);
                        // one status per session: with several prompts open, show the next once the shown one is answered
                        if (Read(stateDir, Runtime.Claude, id) is { Ask: null }) Write(stateDir, Runtime.Claude, id, s with { At = DateTimeOffset.UtcNow });
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                Thread.Sleep(500);
            }
        }
        finally
        {
            foreach (var f in new[] { askFile, answer }) try { File.Delete(f); } catch (Exception) { }
            if (Read(stateDir, Runtime.Claude, id) is not { Ask: { } shown } || shown.Id == ask.Id)
                Write(stateDir, Runtime.Claude, id, new("live", null, DateTimeOffset.UtcNow));
        }
    }

    /// <summary>The transcript the tool call is recorded in: a subagent has its own next to the session's.</summary>
    static string? TranscriptOf(JsonElement r)
    {
        if (Str(r, "transcript_path") is not { } path) return null;
        if (Str(r, "agent_id") is not { } agent || !SafeId().IsMatch(agent)) return path;
        var sub = Path.Combine(Path.ChangeExtension(path, null), "subagents", $"agent-{agent}.jsonl");
        return File.Exists(sub) ? sub : path;
    }

    /// <summary>Notices the result of one tool call. The hook gets no call id, so the call is matched on name and input.</summary>
    sealed class ToolWatch
    {
        readonly string? path; readonly string tool; readonly JsonElement input; readonly long start; long seen;
        public ToolWatch(string? path, string tool, JsonElement input)
        {
            (this.path, this.tool, this.input) = (path, tool, input);
            start = seen = path is not null && File.Exists(path) ? new FileInfo(path).Length : 0;
        }

        public bool Finished()
        {
            try
            {
                if (path is null || !File.Exists(path) || new FileInfo(path).Length is var len && len == seen) return false;
                seen = len;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var from = Math.Max(0, start - (1 << 20)); // the call itself may be written just before the hook runs
                fs.Seek(from, SeekOrigin.Begin);
                var calls = new HashSet<string>();
                var pos = from;
                using var sr = new StreamReader(fs);
                while (sr.ReadLine() is { } line)
                {
                    var fresh = pos >= start; // a result from before the hook belongs to an earlier, identical call
                    pos += System.Text.Encoding.UTF8.GetByteCount(line) + 1;
                    if (!line.Contains("\"tool_use\"") && !line.Contains("\"tool_result\"")) continue;
                    try
                    {
                        using var d = JsonDocument.Parse(line);
                        if (!d.RootElement.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.Array) continue;
                        foreach (var p in c.EnumerateArray())
                            if (Str(p, "type") == "tool_use" && Str(p, "name") == tool && p.TryGetProperty("input", out var i) && JsonElement.DeepEquals(i, input)) calls.Add(Str(p, "id") ?? "");
                            else if (fresh && Str(p, "type") == "tool_result" && calls.Contains(Str(p, "tool_use_id") ?? "-")) return true;
                    }
                    catch (JsonException) { } // partial line
                }
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public static HookStatus? Read(string stateDir, Runtime rt, string id)
    {
        if (!SafeId().IsMatch(id)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<HookStatus>(File.ReadAllText(File_(stateDir, rt, id)), IceJson.Options);
            return s?.Ask is { } ask && !(SafeId().IsMatch(ask.Id) && Fresh(AskFile(stateDir, ask.Id), AskAlive)) ? s with { Ask = null } : s; // its hook died
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Prune(string stateDir, DateTime before)
    {
        try { foreach (var f in Directory.EnumerateFiles(Dir(stateDir)).Where(f => File.GetLastWriteTimeUtc(f) < before)) File.Delete(f); }
        catch (Exception) { } // best effort
    }

    // ---- install / remove: Claude settings.json and Codex hooks.json share the { "hooks": { Event: [groups] } } shape

    public static string Command(string exe, string runtime, string? stateDir) =>
        $"\"{exe.Replace('\\', '/')}\" hook {runtime}" + (stateDir is null ? "" : $" --state-dir \"{stateDir.Replace('\\', '/')}\"");

    static bool Ours(JsonNode? h) =>
        h?["command"]?.GetValueKind() == JsonValueKind.String && h["command"]!.GetValue<string>() is var c
        && Regex.IsMatch(c, @"^""[^""]+"" hook (claude|codex)( --state-dir ""[^""]+"")?$"); // exactly what Command writes, whatever the exe is named

    /// <summary>Removes our hook entries from a settings document, then adds them back with <paramref name="command"/> unless null.</summary>
    public static JsonObject Apply(JsonObject root, string? command)
    {
        var hooks = root["hooks"] as JsonObject;
        if (hooks is not null)
            foreach (var (ev, groups) in hooks.ToList())
            {
                if (groups is not JsonArray arr) continue;
                foreach (var g in arr.OfType<JsonObject>().ToList())
                {
                    if (g["hooks"] is not JsonArray inner) continue;
                    foreach (var h in inner.Where(Ours).ToList()) inner.Remove(h);
                    if (inner.Count == 0) arr.Remove(g);
                }
                if (arr.Count == 0) hooks.Remove(ev);
            }
        if (command is null)
        {
            if (hooks is { Count: 0 }) root.Remove("hooks");
            return root;
        }
        if (hooks is null) root["hooks"] = hooks = new JsonObject();
        foreach (var ev in Events)
        {
            var group = new JsonObject { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command, ["timeout"] = ev == "PermissionRequest" && command.Contains("\" hook claude") ? WaitSeconds : 10 }) };
            if (ev == "PreToolUse") group["matcher"] = QuestionTools;
            if (hooks[ev] is not JsonArray arr) hooks[ev] = arr = new JsonArray();
            arr.Add(group);
        }
        return root;
    }

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Edits one settings file in place (keeps a one-time .iceghost.bak). Returns a line for the console.</summary>
    public static string Edit(string path, string? command)
    {
        JsonObject root;
        if (!Directory.Exists(Path.GetDirectoryName(path))) return $"{path}: skipped, agent not installed";
        if (File.Exists(path))
        {
            try { root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException("not a JSON object"); }
            catch (JsonException e) { return $"{path}: not changed, could not parse it ({e.Message})"; }
        }
        else if (command is null) return $"{path}: not found, nothing to remove";
        else root = new JsonObject();
        var before = root.ToJsonString();
        Apply(root, command);
        if (root.ToJsonString() == before) return $"{path}: {(command is null ? "none" : "installed")}, unchanged"; // runs at every start: don't touch the file
        if (File.Exists(path) && !File.Exists(path + ".iceghost.bak")) File.Copy(path, path + ".iceghost.bak");
        var tmp = path + ".iceghost.tmp";
        File.WriteAllText(tmp, root.ToJsonString(Pretty) + Environment.NewLine);
        File.Move(tmp, path, overwrite: true);
        return $"{path}: {(command is null ? "removed" : "installed")}";
    }

    public static (string Claude, string Codex) SettingsPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Env(string k) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : "";
        var claude = Env("CLAUDE_CONFIG_DIR") is { Length: > 0 } c ? c : Path.Combine(home, ".claude");
        var codex = Env("CODEX_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".codex");
        return (Path.Combine(claude, "settings.json"), Path.Combine(codex, "hooks.json"));
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
