using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Iceghost.Contracts;
using Iceghost.Runner.Scanning;

namespace Iceghost.Runner.Hooks;

/// <summary>Last hook event for a session. Kind: "live" (hooks fire for it), "permission" or "question" (blocked on you).</summary>
public sealed record HookStatus(string Kind, string? Detail, DateTimeOffset At);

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

    /// <summary>The `hook` subcommand: never fails the agent, never writes stdout (some hook events read it as a decision).</summary>
    public static int Run(Runtime rt, Stream stdin, string stateDir, DateTimeOffset now)
    {
        try
        {
            using var sr = new StreamReader(stdin, System.Text.Encoding.UTF8);
            if (Map(sr.ReadToEnd(), now) is not { } m) return 0;
            var (id, s) = m;
            Directory.CreateDirectory(Dir(stateDir));
            var path = File_(stateDir, rt, id);
            var tmp = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, IceJson.Options));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception) { } // best effort: a missing status just means the transcript heuristics apply
        return 0;
    }

    public static HookStatus? Read(string stateDir, Runtime rt, string id)
    {
        if (!SafeId().IsMatch(id)) return null;
        try { return JsonSerializer.Deserialize<HookStatus>(File.ReadAllText(File_(stateDir, rt, id)), IceJson.Options); }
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
            var group = new JsonObject { ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command, ["timeout"] = 10 }) };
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
