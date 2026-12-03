using System.Text.Json;

namespace Iceghost.Runner.Scanning;

using Iceghost.Contracts;

/// <summary>Parses transcript JSONL lines (claude, codex, pi) into a snapshot. Never throws on bad lines.</summary>
public static class TranscriptReader
{
    const int TailMessages = 40, TextMax = 1000, ToolMax = 300, LatestMax = 16000, BudgetMax = 60000, TitleMax = 80;

    /// <summary>User-role text the harness injects, not the human speaking.</summary>
    static readonly string[] Synthetic = ["<command-name>", "<command-message>", "<local-command-stdout>",
        "<local-command-caveat>", "<environment_context>", "<user_instructions>",
        "<task-notification>", "<system-reminder>"];

    static bool IsSynthetic(string? t) => t is not null && Synthetic.Any(t.TrimStart().StartsWith);

    sealed class Acc
    {
        public string? LastAction, Id, Cwd, Title, FirstUser, ModeLine, CliMode, CodexMode;
        public bool HasModeLine, Ttl1h;
        public int? Context, Window;
        public DateTimeOffset Last = DateTimeOffset.MinValue;
        public bool Ended;
        public readonly HashSet<string> Pending = [];
        public readonly List<TranscriptEntry> Tail = [];
        int msgs; // user+assistant entries in Tail; tool entries ride along uncounted

        public void Add(string role, string? text, DateTimeOffset at)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (role == "assistant") LastAction = Action(text) ?? LastAction;
            if (role == "user") FirstUser ??= text.Length <= TitleMax ? text : text[..(TitleMax - 1)] + "…";
            Tail.Add(new(role, role == "tool" ? Cut(text, ToolMax) : text, at));
            if (role == "tool" || ++msgs <= TailMessages) return;
            var n = Tail.FindIndex(e => e.Role != "tool") + 1; // oldest message and the tools before it
            while (n < Tail.Count && Tail[n].Role == "tool") n++; // tools before the new oldest message
            Tail.RemoveRange(0, n);
            msgs--;
        }
    }

    public static SessionSnapshot? Read(Runtime runtime, IReadOnlyList<string> lines)
    {
        var a = new Acc();
        foreach (var raw in lines)
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;
                switch (runtime)
                {
                    case Runtime.Claude: Claude(r, a); break;
                    case Runtime.Codex: Codex(r, a); break;
                    default: Pi(r, a); break;
                }
            }
            catch (JsonException) { } // torn or garbage line
        }
        if (a.Id is null) return null;
        return new(runtime, a.Id, a.Cwd ?? "", a.Title ?? a.FirstUser,
            a.Last, a.Ended, a.Pending.Count > 0, Capped(a.Tail))
        {
            LastAction = a.LastAction,
            ContextTokens = a.Context,
            ContextWindow = a.Window,
            CacheTtlMinutes = runtime == Runtime.Claude && a.Context is not null ? a.Ttl1h ? 60 : 5 : null,
            Permission = runtime switch
            {
                Runtime.Claude => (a.HasModeLine ? a.ModeLine : a.CliMode) is { } m && m != "default" ? m : null,
                Runtime.Codex => a.CodexMode,
                _ => null,
            },
        };
    }

    static void Claude(JsonElement r, Acc a)
    {
        var type = Str(r, "type");
        if (type == "permission-mode") { a.ModeLine = Str(r, "permissionMode"); a.HasModeLine = true; return; }
        if (type == "ai-title") { a.Title = Str(r, "aiTitle") ?? a.Title; return; }
        if (r.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True) return;
        if (type is not ("user" or "assistant")) return;
        a.Id ??= Str(r, "sessionId");
        a.Cwd ??= Str(r, "cwd");
        if (type == "user" && !(Str(r, "entrypoint") == "sdk-cli" && Str(r, "permissionMode") == "default")) a.CliMode = Str(r, "permissionMode"); // sdk-cli default = old headless resume
        if (Flag(r, "isMeta") || Flag(r, "isCompactSummary")) return;
        var at = Stamp(r, a);
        if (!r.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object) return;
        if (type == "assistant" && m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            // context the model just read = fresh input + cache written + cache read
            var n = Int(u, "input_tokens") + Int(u, "cache_creation_input_tokens") + Int(u, "cache_read_input_tokens");
            if (n > 0) a.Context = n;
            if (u.TryGetProperty("cache_creation", out var cc) && Int(cc, "ephemeral_1h_input_tokens") > 0) a.Ttl1h = true;
        }
        var content = m.TryGetProperty("content", out var c) ? c : default;
        if (content.ValueKind == JsonValueKind.String) Text(type, content.GetString(), at, a);
        else if (content.ValueKind == JsonValueKind.Array)
            foreach (var p in content.EnumerateArray())
                switch (Str(p, "type"))
                {
                    case "text": Text(type, Str(p, "text"), at, a); break;
                    case "tool_use":
                        if (Str(p, "id") is { } id) a.Pending.Add(id);
                        a.LastAction = ToolAction(Str(p, "name"), p.TryGetProperty("input", out var inp) ? inp : default) ?? a.LastAction;
                        break;
                    case "tool_result":
                        if (Str(p, "tool_use_id") is { } rid) a.Pending.Remove(rid);
                        a.Add("tool", Flatten(p.TryGetProperty("content", out var tc) ? tc : default), at);
                        a.Ended = false;
                        break;
                }
        if (type == "assistant")
        {
            var stop = Str(m, "stop_reason");
            a.Ended = stop is not null && stop != "tool_use";
            if (a.Ended) a.Pending.Clear(); // turn over: unanswered calls were abandoned
        }
    }

    /// <summary>Records text; a real user prompt reopens the turn and abandons unanswered tool calls (interrupts).</summary>
    static void Text(string role, string? text, DateTimeOffset at, Acc a)
    {
        if (role == "user" && (IsSynthetic(text) || string.IsNullOrWhiteSpace(text))) return;
        a.Add(role, text, at);
        if (role == "user") { a.Ended = false; a.Pending.Clear(); }
    }

    static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    static void Codex(JsonElement r, Acc a)
    {
        var at = Stamp(r, a);
        if (!r.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
        switch (Str(r, "type"))
        {
            case "session_meta": a.Id ??= Str(p, "id"); a.Cwd ??= Str(p, "cwd"); break;
            case "turn_context": // first one = the user's own launch; later exec turns record read-only
                if (a.CodexMode is null && p.TryGetProperty("sandbox_policy", out var sp))
                    a.CodexMode = Str(sp, "type") ?? Str(sp, "mode");
                break;
            case "event_msg":
                var et = Str(p, "type");
                if (et == "task_complete")
                {
                    a.Ended = true;
                    a.Pending.Clear();
                    var err = p.TryGetProperty("error", out var e) ? e : default;
                    if ((err.ValueKind == JsonValueKind.String ? err.GetString() : Str(err, "message")) is { } msg)
                        a.Add("assistant", "error: " + msg, at);
                }
                else if (et == "task_started") a.Ended = false;
                else if (et == "token_count" && p.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
                {
                    if (info.TryGetProperty("last_token_usage", out var lu) && Int(lu, "input_tokens") is > 0 and var n) a.Context = n; // includes cached
                    if (Int(info, "model_context_window") is > 0 and var w) a.Window = w;
                }
                break;
            case "response_item":
                switch (Str(p, "type"))
                {
                    case "message":
                        var role = Str(p, "role");
                        if (role is not ("user" or "assistant")) break;
                        Text(role, Flatten(p.TryGetProperty("content", out var c) ? c : default), at, a);
                        break;
                    case "function_call" or "local_shell_call" or "custom_tool_call":
                        if (Str(p, "call_id") is { } id) a.Pending.Add(id);
                        JsonElement args = default;
                        try { if (Str(p, "arguments") is { } aj) args = JsonDocument.Parse(aj).RootElement.Clone(); } catch (JsonException) { }
                        a.LastAction = ToolAction(Str(p, "name") ?? "shell", args, "cmd", "command") ?? a.LastAction;
                        break;
                    case "function_call_output":
                        if (Str(p, "call_id") is { } rid) a.Pending.Remove(rid);
                        a.Add("tool", Flatten(p.TryGetProperty("output", out var o) ? o : default), at);
                        break;
                }
                break;
        }
    }

    static void Pi(JsonElement r, Acc a)
    {
        var at = Stamp(r, a);
        var type = Str(r, "type");
        if (type == "session") { a.Id ??= Str(r, "id"); a.Cwd ??= Str(r, "cwd"); return; }
        if (type != "message" || !r.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object) return;
        var content = m.TryGetProperty("content", out var c) ? c : default;
        switch (Str(m, "role"))
        {
            case "user": Text("user", Flatten(content), at, a); break;
            case "assistant":
                a.Add("assistant", Flatten(content), at);
                if (content.ValueKind == JsonValueKind.Array)
                    foreach (var p in content.EnumerateArray())
                        if (Str(p, "type") == "toolCall")
                        {
                            if (Str(p, "id") is { } id) a.Pending.Add(id);
                            a.LastAction = ToolAction(Str(p, "name"), p.TryGetProperty("arguments", out var ar) ? ar : default) ?? a.LastAction;
                        }
                a.Ended = Str(m, "stopReason") is { } s && s != "toolUse";
                if (a.Ended) a.Pending.Clear();
                break;
            case "toolResult":
                if (Str(m, "toolCallId") is { } rid) a.Pending.Remove(rid);
                a.Add("tool", Flatten(content), at);
                a.Ended = false;
                break;
        }
    }

    static readonly string[] InputKeys = ["command", "file_path", "path", "pattern", "url", "query", "description", "prompt"];

    /// <summary>"Tool: main input" (or the tool name alone); null without a name.</summary>
    internal static string? ToolAction(string? name, JsonElement input, params string[]? keys)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var k in keys is { Length: > 0 } ? keys : InputKeys)
        {
            if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(k, out var v)) continue;
            var t = v.ValueKind == JsonValueKind.String ? v.GetString()
                : v.ValueKind == JsonValueKind.Array ? string.Join(" ", v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())) : null;
            if (!string.IsNullOrWhiteSpace(t)) return Action(name + ": " + t);
        }
        return Action(name);
    }

    /// <summary>First line, whitespace collapsed, max 140 chars.</summary>
    static string? Action(string text)
    {
        var line = text.Split('\n').Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"\s+", " ").Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? null : line.Length <= 140 ? line : line[..139] + "…";
    }

    static DateTimeOffset Stamp(JsonElement r, Acc a)
    {
        var at = Str(r, "timestamp") is { } s && DateTimeOffset.TryParse(s, null,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : a.Last;
        if (at > a.Last) a.Last = at;
        return at;
    }

    static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i > 0 ? i : 0;

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>String, or the text parts of a parts array joined by newline.</summary>
    static string? Flatten(JsonElement c) => c.ValueKind switch
    {
        JsonValueKind.String => c.GetString(),
        JsonValueKind.Array => string.Join("\n", c.EnumerateArray().Select(p => Str(p, "text")).Where(t => t is not null)),
        _ => null,
    };

    /// <summary>Newest assistant entry up to LatestMax, the rest up to TextMax (tools ToolMax, cut on Add); then oldest entries drop until the total fits BudgetMax (the newest reply stays).
    /// Report bound: 50 sessions x 60 000 chars = ~3 M chars, under the server's 8 MiB request limit.</summary>
    static List<TranscriptEntry> Capped(List<TranscriptEntry> tail)
    {
        var latest = tail.FindLastIndex(e => e.Role == "assistant");
        var capped = tail.Select((e, i) => e with { Text = Cut(e.Text, i == latest ? LatestMax : TextMax) }).ToList();
        int total = capped.Sum(e => e.Text.Length), drop = 0;
        while (total > BudgetMax && drop < capped.Count - 1 && drop != latest) total -= capped[drop++].Text.Length;
        return capped[drop..];
    }

    static string Cut(string t, int max) => t.Length <= max ? t : t[..(max - 1)] + "…";
}
