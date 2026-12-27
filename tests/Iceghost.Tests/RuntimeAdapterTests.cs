using Iceghost.Contracts;
using Iceghost.Runner.Adapters;
using Xunit;

namespace Iceghost.Tests;

public sealed class RuntimeAdapterTests
{
    private static RunnerCommand Cmd(string text, string? cwd = null, Runtime rt = Runtime.Claude) =>
        new(1, rt, "s1", cwd ?? Path.GetTempPath(), text);

    private static readonly TimeSpan T = TimeSpan.FromMinutes(1);

    [Fact]
    public void Build_arguments_match_plan()
    {
        Assert.Equal(["--print", "--output-format", "json", "--resume", "s1"], new ClaudeAdapter([], T).BuildArguments("s1", []));
        Assert.Equal(["exec", "resume", "--json", "--skip-git-repo-check", "t1", "-"], new CodexAdapter([], T).BuildArguments("t1", []));
        Assert.Equal(["--mode", "json", "--print", "--no-extensions", "--session-id", "p1"], new PiAdapter([], T).BuildArguments("p1", []));
    }

    [Fact]
    public void Extra_args_inserted()
    {
        string[] x = ["--model", "m"];
        Assert.Equal(["--print", "--output-format", "json", "--model", "m", "--resume", "s1"], new ClaudeAdapter(x, T).BuildArguments("s1", x));
        Assert.Equal(["exec", "resume", "--json", "--skip-git-repo-check", "--model", "m", "t1", "-"], new CodexAdapter(x, T).BuildArguments("t1", x));
        Assert.Equal(["--mode", "json", "--print", "--no-extensions", "--model", "m", "--session-id", "p1"], new PiAdapter(x, T).BuildArguments("p1", x));
    }

    [Fact]
    public async Task Fake_echoes()
    {
        var r = await new FakeRuntimeAdapter(c => new(true, "echo " + c.Text)).SendAsync(Cmd("hi"), default);
        Assert.Equal(new CommandResult(true, "echo hi"), r);
    }

    [Fact]
    public async Task Missing_cwd_fails_cleanly()
    {
        foreach (var rt in Enum.GetValues<Runtime>())
        {
            var r = await RuntimeAdapters.For(rt, [], T).SendAsync(Cmd("hi", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), rt), default);
            Assert.False(r.Ok);
            Assert.Contains("working directory not found", r.Output);
        }
    }

    [Fact]
    public async Task Missing_exe_reports_not_on_path()
    {
        var r = await new ClaudeAdapter([], T, "iceghost-no-such-exe").SendAsync(Cmd("hi"), default);
        Assert.False(r.Ok);
        Assert.StartsWith("'iceghost-no-such-exe' not found on PATH or in: ", r.Output);
    }

    [Fact]
    public async Task Not_found_message_lists_dirs()
    {
        var r = await new PiAdapter([], T, "iceghost-no-such-exe").SendAsync(Cmd("hi"), default);
        Assert.Contains(ProcessAdapter.KnownDirs()[0], r.Output);
        Assert.EndsWith("Set \"exe\": { \"pi\": \"<full path>\" } in config.json", r.Output);
    }

    private static string MakeExe(string dir, string name)
    {
        var p = Path.Combine(dir, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.WriteAllText(p, "x");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return p;
    }

    [Fact]
    public void Fallback_dir_used_when_not_on_PATH()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var p = MakeExe(dir, "ig-fake-agent");
            Assert.Equal(p, ProcessAdapter.ResolveExecutable("ig-fake-agent", "", [dir]));
            Assert.Null(ProcessAdapter.ResolveExecutable("ig-fake-agent", "", []));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Path_wins_over_fallback()
    {
        var a = Directory.CreateTempSubdirectory().FullName;
        var b = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var p = MakeExe(a, "ig-fake-agent");
            MakeExe(b, "ig-fake-agent");
            Assert.Equal(p, ProcessAdapter.ResolveExecutable("ig-fake-agent", a, [b]));
        }
        finally { Directory.Delete(a, true); Directory.Delete(b, true); }
    }

    [Fact]
    public void Unix_non_executable_file_not_resolved()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "ig-plain"), "x");
            Assert.Null(ProcessAdapter.ResolveExecutable("ig-plain", dir, []));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Configured_exe_wins()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var win = OperatingSystem.IsWindows();
            var path = Path.Combine(dir, win ? "fake.cmd" : "fake.sh");
            File.WriteAllText(path, win ? "@echo {\"type\":\"result\",\"is_error\":false,\"result\":\"cfg ok\"}\r\n" : "#!/bin/sh\necho '{\"type\":\"result\",\"is_error\":false,\"result\":\"cfg ok\"}'\n");
            if (!win) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Equal(new CommandResult(true, "cfg ok"), await RuntimeAdapters.For(Runtime.Claude, [], T, path).SendAsync(Cmd("hi"), default));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Claude_compact_goes_on_argv_and_counts_as_done()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var win = OperatingSystem.IsWindows();
            var path = Path.Combine(dir, win ? "fake.cmd" : "fake.sh");
            var args = Path.Combine(dir, "args.txt");
            // like real compact: success with an empty result
            File.WriteAllText(path, win ? $"@echo %*> \"{args}\"\r\n@echo {{\"type\":\"result\",\"is_error\":false,\"result\":\"\"}}\r\n"
                : $"#!/bin/sh\necho \"$@\" > '{args}'\necho '{{\"type\":\"result\",\"is_error\":false,\"result\":\"\"}}'\n");
            if (!win) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var claude = RuntimeAdapters.For(Runtime.Claude, [], T, path);
            Assert.Equal(new CommandResult(true, "Compacted."), await claude.SendAsync(Cmd(" /compact "), default));
            Assert.EndsWith("/compact", File.ReadAllText(args).Trim());
            Assert.False((await claude.SendAsync(Cmd("hi"), default)).Ok); // an empty reply to a normal message is still a failure
            Assert.DoesNotContain("/compact", File.ReadAllText(args)); // normal prompts stay on stdin
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Configured_exe_missing_fails_clearly()
    {
        var missing = Path.Combine(Path.GetTempPath(), "ig-nope-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(new CommandResult(false, "configured exe for claude not found: " + missing), await RuntimeAdapters.For(Runtime.Claude, [], T, missing).SendAsync(Cmd("hi"), default));
        Assert.Contains("configured exe for codex not found: claude", (await RuntimeAdapters.For(Runtime.Codex, [], T, "claude").SendAsync(Cmd("hi"), default)).Output); // relative = no PATH search
    }

    [Fact]
    public void ChildPath_prepends_once()
    {
        var s = Path.PathSeparator;
        var d = Path.Combine(Path.GetTempPath(), "bin");
        Assert.Equal(d, ProcessAdapter.ChildPath(d, null));
        Assert.Equal($"{d}{s}/x", ProcessAdapter.ChildPath(d, "/x"));
        Assert.Equal($"{d}{s}/x", ProcessAdapter.ChildPath(d, $"{d}{s}/x"));
        Assert.Equal($"/y{s}/x{s}{d}", ProcessAdapter.ChildPath("/y", $"/x{s}{d}"));
    }

    [Fact]
    public async Task Cmd_shim_resolved()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "fake.cmd"), "@echo {\"type\":\"result\",\"is_error\":false,\"result\":\"shim ok\"}\r\n");
            var path = ProcessAdapter.ResolveExecutable("fake", dir + ";" + Environment.GetEnvironmentVariable("PATH"));
            Assert.EndsWith("fake.cmd", path, StringComparison.OrdinalIgnoreCase);
            var r = await new ClaudeAdapter([], T, path!).SendAsync(Cmd("hi"), default);
            Assert.Equal(new CommandResult(true, "shim ok"), r);
            var bad = await new ClaudeAdapter(["a&calc"], T, path!).SendAsync(Cmd("hi"), default);
            Assert.False(bad.Ok);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Cmd_shim_does_not_run_binaries_from_session_cwd()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var repo = Directory.CreateDirectory(Path.Combine(dir, "repo")).FullName;
            var npm = Directory.CreateDirectory(Path.Combine(dir, "npm")).FullName;
            var marker = Path.Combine(dir, "marker.txt");
            File.WriteAllText(Path.Combine(repo, "node.bat"), $"@echo pwned> \"{marker}\"\r\n");
            var shim = Path.Combine(npm, "fake.cmd");
            File.WriteAllText(shim, "@node -e \"\"\r\n");
            var old = Environment.GetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath");
            Environment.SetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath", null); // the adapter must set it itself
            try { await new PiAdapter([], T, shim).SendAsync(Cmd("hi", repo, Runtime.Pi), default); }
            finally { Environment.SetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath", old); }
            Assert.False(File.Exists(marker));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("a&b"),InlineData("a|b"), InlineData("a^b"), InlineData("%PATH%"), InlineData("!x!"), InlineData("(a)"), InlineData("a\"b"), InlineData("a\nb")]
    public void Shell_metacharacters_rejected(string arg) => Assert.True(ProcessAdapter.HasShellMeta(arg));

    [Fact]
    public void Relative_path_entries_are_ignored()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var old = Directory.GetCurrentDirectory();
        try
        {
            MakeExe(dir, "evil");
            Directory.SetCurrentDirectory(dir);
            Assert.Null(ProcessAdapter.ResolveExecutable("evil", ".", []));
        }
        finally { Directory.SetCurrentDirectory(old); Directory.Delete(dir, true); }
    }

    private static async Task<CommandResult> FailingStdout(bool codex, string stdout)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "out.txt"), stdout);
            var win = OperatingSystem.IsWindows();
            var path = Path.Combine(dir, win ? "fake.cmd" : "fake.sh");
            File.WriteAllText(path, win ? "@type \"%~dp0out.txt\"\r\n@exit /b 1\r\n" : "#!/bin/sh\ncat \"$(dirname \"$0\")/out.txt\"\nexit 1\n");
            if (!win) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            IRuntimeAdapter a = codex ? new CodexAdapter([], T, path) : new ClaudeAdapter([], T, path);
            return await a.SendAsync(Cmd("hi"), default);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Codex_failure_surfaces_turn_failed_message()
    {
        var inner = "{\\\"error\\\":{\\\"message\\\":\\\"unknown input item type\\\"}}";
        var r = await FailingStdout(true, "{\"type\":\"thread.started\"}\n{\"type\":\"error\",\"message\":\"" + inner + "\"}\n{\"type\":\"turn.failed\",\"error\":{\"message\":\"" + inner + "\"}}\n");
        Assert.False(r.Ok);
        Assert.Contains("unknown input item type", r.Output);
        Assert.DoesNotContain("thread.started", r.Output);
    }

    [Fact]
    public async Task Empty_stderr_falls_back_to_stdout_tail()
    {
        var r = await FailingStdout(false, "boom from stdout\n");
        Assert.False(r.Ok);
        Assert.Contains("boom from stdout", r.Output);
    }

    [Fact]
    public void Prompt_not_in_argv()
    {
        const string prompt = "SECRET-PROMPT";
        Assert.DoesNotContain(prompt, new ClaudeAdapter([], T).BuildArguments("s1", []));
        Assert.DoesNotContain(prompt, new CodexAdapter([], T).BuildArguments("s1", []));
        Assert.DoesNotContain(prompt, new PiAdapter([], T).BuildArguments("s1", []));
    }

    [Fact]
    public async Task Bad_session_id_rejected()
    {
        foreach (var id in new[] { "x & calc", "", "-x", "a\n" })
        {
            var r = await new ClaudeAdapter([], T, "iceghost-no-such-exe").SendAsync(Cmd("hi") with { SessionId = id }, default);
            Assert.Equal(new CommandResult(false, "invalid session id"), r);
        }
    }

    [Fact]
    public void Factory_returns_matching_adapter()
    {
        Assert.IsType<ClaudeAdapter>(RuntimeAdapters.For(Runtime.Claude, [], T));
        Assert.IsType<CodexAdapter>(RuntimeAdapters.For(Runtime.Codex, [], T));
        Assert.IsType<PiAdapter>(RuntimeAdapters.For(Runtime.Pi, [], T));
    }

    [Fact]
    public void Claude_parser()
    {
        Assert.Equal("Claude answer", OutputParsers.Claude("""{"type":"result","is_error":false,"result":"Claude answer","session_id":"s"}"""));
        Assert.Throws<FormatException>(() => OutputParsers.Claude("""{"type":"result","result":""}"""));
        var e = Assert.Throws<FormatException>(() => OutputParsers.Claude("""{"is_error":true,"result":"boom"}"""));
        Assert.Equal("boom", e.Message);
    }

    [Fact]
    public void Codex_parser_takes_last_agent_message_and_handles_crlf()
    {
        var o = "{\"type\":\"thread.started\",\"thread_id\":\"t\"}\r\n"
              + "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"first\"}}\r\n"
              + "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"Codex answer\"}}\r\n"
              + "{\"type\":\"turn.completed\"}\r\n";
        Assert.Equal("Codex answer", OutputParsers.Codex(o));
        Assert.Throws<FormatException>(() => OutputParsers.Codex("""{"type":"turn.completed"}"""));
    }

    [Fact]
    public void Pi_parser_joins_text_parts_and_keeps_unicode()
    {
        var o = """
            {"type":"session","id":"p"}
            {"type":"message_end","message":{"role":"user","content":"q"}}
            {"type":"message_end","message":{"role":"assistant","content":[{"type":"thinking","text":"x"},{"type":"text","text":"Pi "},{"type":"text","text":"answer ✓"}]}}
            """;
        Assert.Equal("Pi answer ✓", OutputParsers.Pi(o));
        Assert.Throws<FormatException>(() => OutputParsers.Pi("""{"type":"agent_end","messages":[]}"""));
    }

    [Fact]
    public void Claude_adds_permission_mode() =>
        Assert.Equal(["--print", "--output-format", "json", "--permission-mode", "auto", "--resume", "s1"],
            new ClaudeAdapter([], T).BuildArguments("s1", [], "auto"));

    [Fact]
    public void Claude_unknown_permission_ignored() =>
        Assert.Equal(["--print", "--output-format", "json", "--resume", "s1"],
            new ClaudeAdapter([], T).BuildArguments("s1", [], "x & calc"));

    [Fact]
    public void Claude_extraargs_permission_wins()
    {
        string[] x = ["--permission-mode", "plan"];
        Assert.Equal(["--print", "--output-format", "json", "--permission-mode", "plan", "--resume", "s1"],
            new ClaudeAdapter(x, T).BuildArguments("s1", x, "auto"));
    }

    [Fact]
    public void Codex_adds_sandbox_mode()
    {
        Assert.Equal(["exec", "resume", "--json", "--skip-git-repo-check", "-c", "sandbox_mode=workspace-write", "t1", "-"],
            new CodexAdapter([], T).BuildArguments("t1", [], "workspace-write"));
        Assert.Equal(["exec", "resume", "--json", "--skip-git-repo-check", "t1", "-"],
            new CodexAdapter([], T).BuildArguments("t1", [], "bogus"));
    }

    [Fact]
    public void Claude_add_dir_only_when_attach_dir_set()
    {
        Assert.Equal(["--print", "--output-format", "json", "--add-dir", "/a", "--resume", "s1"], new ClaudeAdapter([], T).BuildArguments("s1", [], null, "/a"));
        Assert.DoesNotContain("--add-dir", new ClaudeAdapter([], T).BuildArguments("s1", []));
        Assert.DoesNotContain("--add-dir", new ClaudeAdapter([], T).BuildArguments("s1", [], null, "/a&calc"));
    }

    [Fact]
    public void Codex_IsBusy_detects_conflict_text()
    {
        Assert.True(CodexAdapter.IsBusy("ERROR failed to initialize thread persistence: thread-store conflict: thread 01a already has an active writer"));
        Assert.True(CodexAdapter.IsBusy("THREAD-STORE CONFLICT"));
        Assert.False(CodexAdapter.IsBusy("unknown input item type"));
    }

    [Fact]
    public void Codex_queue_arguments()
    {
        Assert.Equal(["queue", "--thread", "t1", "--message=-hi there"], CodexAdapter.BuildQueueArguments("t1", "-hi there"));
    }

    [Fact]
    public void Codex_next_step()
    {
        const string busy = "thread-store conflict";
        Assert.Equal(CodexAdapter.Step.Queue, CodexAdapter.NextStep(true, busy, true));
        Assert.Equal(CodexAdapter.Step.Busy, CodexAdapter.NextStep(true, busy, false));
        Assert.Equal(CodexAdapter.Step.Done, CodexAdapter.NextStep(true, "other", true));
        Assert.Equal(CodexAdapter.Step.Done, CodexAdapter.NextStep(false, busy, true));
    }

    [Fact]
    public void Codex_NativeExe_found_and_not_found()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var shim = Path.Combine(dir, "codex.cmd");
            Assert.Null(CodexAdapter.NativeExe(shim));
            var root = Path.Combine(dir, "node_modules", "@openai", "codex");
            var old = Path.Combine(root, "vendor", "x86_64-pc-windows-msvc", "codex");
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "codex.exe"), "x");
            Assert.Equal(Path.Combine(old, "codex.exe"), CodexAdapter.NativeExe(shim));
            var neu = Path.Combine(root, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin");
            Directory.CreateDirectory(neu);
            File.WriteAllText(Path.Combine(neu, "codex.exe"), "x");
            Assert.Equal(Path.Combine(neu, "codex.exe"), CodexAdapter.NativeExe(shim)); // platform package wins
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(CodexAdapter.MaxQueueText, true, CodexAdapter.Step.Queue)]
    [InlineData(CodexAdapter.MaxQueueText + 1, true, CodexAdapter.Step.TooLong)]
    [InlineData(CodexAdapter.MaxQueueText + 1, false, CodexAdapter.Step.Busy)]
    public void Codex_busy_long_message_is_not_queued(int length, bool native, CodexAdapter.Step want) =>
        Assert.Equal(want, CodexAdapter.NextStep(true, "thread-store conflict", native, length));

    [Fact]
    public async Task Codex_busy_session_is_queued_or_reported()
    {
        // fake codex: `exec` fails with the conflict, `queue` succeeds only when it got the message argument
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var win = OperatingSystem.IsWindows();
            var path = Path.Combine(dir, win ? "fake.cmd" : "fake.sh");
            File.WriteAllText(path, win
                ? "@echo thread-store conflict: already has an active writer 1>&2\r\n@exit /b 1\r\n"
                : "#!/bin/sh\nif [ \"$1\" = queue ] && [ \"$4\" = \"--message=hello\" ]; then exit 0; fi\necho 'thread-store conflict: already has an active writer' >&2\nexit 1\n");
            if (!win) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var r = await new CodexAdapter([], T, path).SendAsync(Cmd("hello", rt: Runtime.Codex), default);
            // Windows: .cmd shim without a native exe next to it, never queue through cmd.exe
            Assert.Equal(new CommandResult(!win, win ? CodexAdapter.BusyMessage : CodexAdapter.QueuedMessage), r);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Start_arguments_and_codex_thread_id()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var win = OperatingSystem.IsWindows();
            string Fake(string line)
            {
                var p = Path.Combine(dir, Guid.NewGuid().ToString("N") + (win ? ".cmd" : ".sh"));
                File.WriteAllText(p, win ? $"@echo %*>\"%~dpn0.args\"\r\n{line}" : $"#!/bin/sh\necho \"$*\" > \"${{0%.sh}}.args\"\n{line}");
                if (!win) File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return p;
            }
            string Echo(params string[] l) => string.Concat(l.Select(x => win ? $"@echo {x}\r\n" : $"echo '{x}'\n"));
            string Args(string p) => File.ReadAllText(Path.ChangeExtension(p, ".args")).Trim();
            var id = Guid.NewGuid().ToString();
            RunnerCommand Start(Runtime rt, string? perm) => new(1, rt, id, dir, "hi") { Kind = CommandKind.Start, Permission = perm };
            var ids = new List<string>();

            var codex = Fake(Echo("""{"type":"thread.started","thread_id":"t-1"}""", """{"type":"item.completed","item":{"type":"agent_message","text":"ok"}}"""));
            Assert.Equal(new CommandResult(true, "ok"), await ((IRuntimeAdapter)new CodexAdapter([], T, codex)).StartAsync(Start(Runtime.Codex, "read-only"), ids.Add, default));
            Assert.Equal(["t-1"], ids);
            Assert.Equal("exec --json --skip-git-repo-check -c sandbox_mode=read-only -", Args(codex));

            var claude = Fake(Echo("""{"result":"ok"}"""));
            Assert.Equal(new CommandResult(true, "ok"), await ((IRuntimeAdapter)new ClaudeAdapter([], T, claude)).StartAsync(Start(Runtime.Claude, "plan"), ids.Add, default));
            Assert.Equal($"--print --output-format json --permission-mode plan --session-id {id}", Args(claude));
        }
        finally { Directory.Delete(dir, true); }
    }
}
