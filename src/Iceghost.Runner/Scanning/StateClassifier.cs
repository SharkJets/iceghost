using Iceghost.Contracts;
using Iceghost.Runner.Hooks;

namespace Iceghost.Runner.Scanning;

public static class StateClassifier
{
    static readonly TimeSpan PendingToolStale = TimeSpan.FromHours(12);
    // a hook event counts until the transcript moves past it (approval, denial, answer); slack covers writes that trail the hook
    static readonly TimeSpan HookSlack = TimeSpan.FromSeconds(30);
    // ponytail: with hooks live a pending tool is a running tool; past this it is called stalled (a reboot mid-tool looks the same)
    static readonly TimeSpan RunningToolStale = TimeSpan.FromHours(1);

    public static SessionState Classify(SessionSnapshot s, DateTimeOffset now) => Classify(s, now, null).State;

    /// <summary>State plus why it needs you ("permission" | "question"), from the transcript and, when present, the session's last hook event.</summary>
    public static (SessionState State, string? Blocked) Classify(SessionSnapshot s, DateTimeOffset now, HookStatus? hook)
    {
        var age = now - s.LastActivity;
        if (s.TurnEnded)
        {
            var last = s.Tail.LastOrDefault(e => e.Role == "assistant")?.Text.Trim();
            return last is not null && last.EndsWith('?') ? (SessionState.NeedsInput, "question") : (SessionState.Done, null);
        }
        if (hook is { Kind: "permission" or "question" } && hook.At >= s.LastActivity - HookSlack)
            return (age >= PendingToolStale ? SessionState.Stalled : SessionState.NeedsInput, hook.Kind);
        if (s.PendingTool && age >= TimeSpan.FromMinutes(2))
            return hook is not null
                ? (age >= RunningToolStale ? SessionState.Stalled : SessionState.Working, null)
                : (age >= PendingToolStale ? SessionState.Stalled : SessionState.NeedsInput, null);
        return (age > TimeSpan.FromMinutes(10) ? SessionState.Stalled : SessionState.Working, null);
    }
}
