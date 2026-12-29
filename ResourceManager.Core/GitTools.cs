using System.Diagnostics;
using System.Globalization;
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
    private static readonly string? Executable = Locate("git");
    private static readonly string? LfsExecutable = Locate("git-lfs");
    public static bool Available => Executable != null;
    public static bool HasLfs => LfsExecutable != null;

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
        var start = new ProcessStartInfo(Executable ?? throw new InvalidOperationException("未找到 Git，请安装 Git 后重启程序。"))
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
        else if (LfsExecutable != null)
            start.Environment["PATH"] = Path.GetDirectoryName(LfsExecutable) + Path.PathSeparator + start.Environment["PATH"];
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
