using System.Text.Json;
using Iceghost.Contracts;

namespace Iceghost.Runner.Cli;

public record RunnerConfig(string Server, string Token, Dictionary<Runtime, string[]> ExtraArgs, int TimeoutMinutes = 30, Dictionary<Runtime, string[]>? Roots = null, int MaxParallel = 4, int MaxTurnMinutes = 360, Dictionary<Runtime, string>? Exe = null, bool Hooks = true, bool AllowHttp = false)
{
    private const string FileName = "config.json";

    /// <summary>Why the server URL is refused, or null. The token and transcripts travel on it, so plain http only to this PC unless allowed.</summary>
    public static string? ServerProblem(string? server, bool allowHttp)
    {
        if (server is null) return null; // nothing to check yet: the "run with --server" message covers it
        if (!Uri.TryCreate(server, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http"))
            return $"server must be an http(s) URL: {server}";
        if (u.Scheme == "https" || u.IsLoopback || allowHttp) return null;
        return $"refusing plain http to {u.Host}: the machine token and transcripts would cross the network unencrypted. Use https, or add --allow-http (saved as \"allowHttp\": true) on a network you trust.";
    }

    public static string StateDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Iceghost Runner");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", "Iceghost Runner");
        var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        return string.IsNullOrEmpty(xdg)
            ? Path.Combine(home, ".local", "state", "iceghost-runner")
            : Path.Combine(xdg, "iceghost-runner");
    }

    public static RunnerConfig? Load(string dir)
    {
        var path = Path.Combine(dir, FileName);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<RunnerConfig>(File.ReadAllText(path), IceJson.Options)
            : null;
    }

    public static void Save(string dir, RunnerConfig c)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, FileName);
        // write-then-move so a crash mid-write never leaves a torn config.json
        var tmp = path + ".tmp";
        File.Delete(tmp); // a stale tmp would keep its old mode
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600 from creation
        using (var fs = new FileStream(tmp, opts))
            fs.Write(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(c, IceJson.Options)));
        File.Move(tmp, path, overwrite: true);
    }
}
