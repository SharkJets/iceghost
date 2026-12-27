using System.Text.Json;
using System.Text.Json.Serialization;

namespace Iceghost.Contracts;

public enum Runtime { Claude, Codex, Pi }
public enum SessionState { Working, NeedsInput, Done, Stalled }
/// <summary>A permission prompt that can be answered remotely. Detail is everything the tool would do; when Cut it is incomplete, so only Deny is offered.</summary>
public sealed record PermissionAsk(string Id, string Tool, string Detail, bool Cut = false);
public sealed record TranscriptEntry(string Role, string Text, DateTimeOffset At); // Role: user|assistant|tool
public sealed record SessionSnapshot(Runtime Runtime, string SessionId, string Cwd, string? Title, DateTimeOffset LastActivity, bool TurnEnded, bool PendingTool, IReadOnlyList<TranscriptEntry> Tail)
{
    /// <summary>Permission mode the user chose for the session (null = default).</summary>
    public string? Permission { get; init; }
    public string? LastAction { get; init; }
    public int? ContextTokens { get; init; }
    public int? ContextWindow { get; init; }
    public int? CacheTtlMinutes { get; init; }
}
public sealed record SessionReport(Runtime Runtime, string SessionId, string Cwd, string? Title, SessionState State, DateTimeOffset LastActivity, IReadOnlyList<TranscriptEntry> Tail)
{
    public string? Permission { get; init; }
    public string? LastAction { get; init; }
    /// <summary>Why a NeedsInput session waits: "permission" | "question" | null (unknown). Old runners omit it.</summary>
    public string? Blocked { get; init; }
    /// <summary>Set while a hook on the machine is waiting for an answer to this prompt.</summary>
    public PermissionAsk? Ask { get; init; }
    /// <summary>Tokens the model read on the last turn (the context size); window when the transcript says (Codex); prompt-cache lifetime when known (Claude: 5 or 60).</summary>
    public int? ContextTokens { get; init; }
    public int? ContextWindow { get; init; }
    public int? CacheTtlMinutes { get; init; }
}
public sealed record RunnerReport(string Hostname, string Os, IReadOnlyList<SessionReport>? Sessions) // null = heartbeat, no change
{
    /// <summary>Runner build version (release tag without "v", or "dev"); old runners omit it.</summary>
    public string? RunnerVersion { get; init; }
    /// <summary>Agents installed on the machine, which new sessions can use. Null from old runners: they cannot start sessions.</summary>
    public IReadOnlyList<Runtime>? Agents { get; init; }
}
public sealed record RunnerCommand(long Id, Runtime Runtime, string SessionId, string Cwd, string Text)
{
    public string? Permission { get; init; }
    public string? LastAction { get; init; }
    /// <summary>Optional screenshot: base64 bytes + mime. Old runners ignore them.</summary>
    public string? Image { get; init; }
    public string? ImageType { get; init; }
    /// <summary>Runner-local (the server never sets it; the runner overwrites any incoming value): dir the agent may read the attachment from.</summary>
    public string? AttachDir { get; init; }
    /// <summary>null = message to an existing session; otherwise one of <see cref="CommandKind"/>.</summary>
    public string? Kind { get; init; }
    /// <summary>For an answer: the <see cref="PermissionAsk"/> it belongs to. Text is "allow" or "deny".</summary>
    public string? AskId { get; init; }
}
public static class CommandKind
{
    public const string Start = "start", Answer = "answer";
}
/// <summary>Permission modes a new session may be started with; null = the agent's own settings. Modes that skip every check are left out on purpose.</summary>
public static class StartModes
{
    public static bool Ok(Runtime rt, string? mode) => mode is null || rt switch
    {
        Runtime.Claude => mode is "acceptEdits" or "auto" or "plan",
        Runtime.Codex => mode is "read-only" or "workspace-write",
        _ => false,
    };
}
public sealed record CommandResult(bool Ok, string Output);
public static class IceJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}
public static class Attachment
{
    /// <summary>File extension for an allowlisted image type whose magic bytes match, else null.</summary>
    public static string? Ext(string? type, ReadOnlySpan<byte> b) => type switch
    {
        "image/png" when b.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }) => ".png",
        "image/jpeg" when b.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) => ".jpg",
        "image/gif" when b.StartsWith("GIF8"u8) => ".gif",
        "image/webp" when b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8) => ".webp",
        _ => null,
    };
}
