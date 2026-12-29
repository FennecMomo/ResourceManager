using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace ResourceManager.Core;

public sealed record GitResult(int ExitCode, string Output, string Error)
{
    public string Text => Output.TrimEnd('\r', '\n');
    public string Require()
    {
        if (ExitCode != 0)
        {
            var error = Error.Trim();
            throw new InvalidOperationException(string.IsNullOrEmpty(error) ? $"Git 操作失败（{ExitCode}）。" :
                error[..Math.Min(1200, error.Length)]);
        }
        return Text;
    }
}

// No shell, interactive password prompts, inherited trace files, or ambient repository overrides.
public static class GitTools
{
    private static readonly Lazy<GitPrograms> SystemTools = new(() => new(Locate("git"), Locate("git-lfs")));
    private static GitPrograms? bundled;
    private static GitPrograms Tools => bundled ?? SystemTools.Value;
    public static bool Available => Tools.Git != null;
    public static bool HasLfs => Tools.Lfs != null;
    public static GitRuntimeInfo Runtime { get; private set; } = new("system");

    // Called once before accepting work. Published Windows builds never mix in an unrelated
    // system Git, including after an extraction or self-test failure.
    public static async Task InitializeAsync(Assembly host, string directory, Action<Exception> report)
    {
        if (!OperatingSystem.IsWindows() || !host.GetManifestResourceNames().Contains("ResourceManager.Git.MinGit.zip")) return;
        try
        {
            var installed = await Task.Run(() => BundledGit.Prepare(host, directory)).ConfigureAwait(false);
            bundled = installed;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            async Task<string> Version(params string[] args)
            {
                var start = Command(installed.Root!, args, server: true);
                var result = (await RunAsync(start, deadline.Token).ConfigureAwait(false)).Require();
                return result.Split('\n')[0].Trim();
            }
            var git = await Version("--version");
            var lfs = await Version("lfs", "version");
            if (!git.StartsWith("git version ") || !lfs.StartsWith("git-lfs/"))
                throw new InvalidDataException("内置 Git 自检失败。");
            Runtime = new("bundled", git, lfs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            bundled = new(null, null);
            Runtime = new("unavailable");
            report(ex);
        }
    }

    private static string? Locate(string tool)
    {
        var file = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        var folders = new List<string>();
        if (Environment.GetEnvironmentVariable("RM_GIT_DIR") is { Length: > 0 } configured) folders.Add(configured);
        if (OperatingSystem.IsWindows())
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
            folders.Add(Path.Combine(root, "cmd"));
            folders.Add(Path.Combine(root, "mingw64", "bin"));
        }
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        return folders.Select(x => x.Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, file)).FirstOrDefault(File.Exists);
    }

    public static ProcessStartInfo Command(string directory, IEnumerable<string> args, bool server = false)
    {
        var tools = Tools;
        var start = new ProcessStartInfo(tools.Git ?? throw new InvalidOperationException("Git 工具不可用，请重启资源管理器并检查运行日志。"))
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = directory
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
                     || k.StartsWith("GCM_", StringComparison.OrdinalIgnoreCase) || k is "SSH_ASKPASS" or "RM_SERVER_SIGNING_KEY").ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["LC_ALL"] = "C";
        if (server)
        {
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        }
        if (tools.Root is { } root)
        {
            // The upstream MinGit config includes Program Files. Use our own process-local
            // defaults instead so a machine without Git has exactly the same LFS behavior.
            if (!server) start.Environment["GIT_CONFIG_SYSTEM"] = Path.Combine(root, "gitconfig");
            start.Environment["PATH"] = string.Join(Path.PathSeparator, Path.GetDirectoryName(tools.Git)!,
                Path.GetDirectoryName(tools.Lfs)!, Path.Combine(root, "MinGit", "ucrt64", "bin"),
                Path.Combine(root, "MinGit", "usr", "bin"), start.Environment["PATH"]);
        }
        else if (!server && tools.Lfs != null)
            start.Environment["PATH"] = Path.GetDirectoryName(tools.Lfs) + Path.PathSeparator + start.Environment["PATH"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    public static async Task<GitResult> RunAsync(ProcessStartInfo start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Git 启动失败。");
        using var registration = ct.Register(() => Stop(process));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        finally { Stop(process); }
    }

    public static async Task<ProjectCommit[]> HistoryAsync(string directory, int limit, CancellationToken ct, bool server = false)
    {
        var head = await RunAsync(Command(directory, ["rev-parse", "--verify", "--quiet", "HEAD"], server), ct).ConfigureAwait(false);
        if (head.ExitCode == 1) return [];
        head.Require();
        var log = await RunAsync(Command(directory, ["log", "--no-show-signature", "--no-decorate",
            "--format=%H%x00%an%x00%aI%x00%s", "-n", Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture), "HEAD", "--"], server), ct)
            .ConfigureAwait(false);
        return log.Require().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var fields = line.Split('\0', 4);
            return new ProjectCommit(fields[0], fields[1], DateTimeOffset.Parse(fields[2], CultureInfo.InvariantCulture),
                fields[3][..Math.Min(fields[3].Length, 500)]);
        }).ToArray();
    }
}
