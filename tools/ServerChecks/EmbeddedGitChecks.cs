using System.IO;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckEmbeddedGit(string root, bool recovery)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "empty-profile")).FullName;
        var install = Path.Combine(root, "便携 工具");
        Environment.SetEnvironmentVariable("PATH", Environment.GetFolderPath(Environment.SpecialFolder.System));
        Environment.SetEnvironmentVariable("RM_GIT_DIR", null);
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("USERPROFILE", home);
        var assembly = typeof(MainWindow).Assembly;
        async Task Load()
        {
            await GitTools.InitializeAsync(assembly, install, ex => throw new IOException("Embedded Git failed", ex));
            Require(GitTools.Runtime.Source == "bundled" && GitTools.Available && GitTools.HasLfs,
                $"embedded {GitTools.Runtime.GitVersion} and {GitTools.Runtime.LfsVersion}");
        }
        await Load();
        var runtime = Directory.GetDirectories(Path.Combine(install, "runtime")).Single();
        var git = GitTools.Command(install, ["--exec-path"]);
        var result = (await GitTools.RunAsync(git, default)).Require();
        Require(git.FileName == Path.Combine(runtime, "MinGit", "cmd", "git.exe") &&
            Path.GetFullPath(result).StartsWith(runtime + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !git.Environment["PATH"]!.Contains("Program Files", StringComparison.OrdinalIgnoreCase),
            "embedded git, helpers and LFS are resolved without system Git in PATH");
        Require(File.Exists(Path.Combine(runtime, "NOTICE.md")) && File.Exists(Path.Combine(runtime, "GitLfs.LICENSE.md")) &&
            File.Exists(Path.Combine(runtime, "MinGit", "LICENSE.txt")), "third-party license notices extracted");
        if (!recovery) return;
        Require(BundledGit.MatchesInventory(assembly, runtime), "the embedded file inventory matches a fresh installation");
        var lfs = Path.Combine(runtime, "GitLfs", "git-lfs.exe");
        var stamp = File.GetLastWriteTimeUtc(lfs);
        await Load();
        Require(File.GetLastWriteTimeUtc(lfs) == stamp && Directory.GetDirectories(Path.Combine(install, "runtime")).Length == 1,
            "healthy runtime reused without rewriting files");
        File.Delete(lfs);
        Require(!BundledGit.MatchesInventory(assembly, runtime), "missing LFS invalidates inventory");
        await Load();
        Require(File.Exists(lfs), "missing LFS repaired offline from embedded package");
        var license = Path.Combine(runtime, "MinGit", "LICENSE.txt");
        var expected = File.ReadAllBytes(license);
        var modified = expected.ToArray();
        modified[^1] ^= 1;
        var originalStamp = File.GetLastWriteTimeUtc(license);
        File.WriteAllBytes(license, modified);
        File.SetLastWriteTimeUtc(license, originalStamp);
        Require(!BundledGit.MatchesInventory(assembly, runtime), "same length and timestamp do not skip file verification");
        await Load();
        Require(File.ReadAllBytes(license).SequenceEqual(expected) && BundledGit.MatchesInventory(assembly, runtime),
            "modified archive member repaired offline before use");
        var unexpected = Path.Combine(runtime, "unlisted.txt");
        File.WriteAllText(unexpected, "unknown");
        Require(!BundledGit.MatchesInventory(assembly, runtime), "unexpected files invalidate inventory");
        File.Delete(unexpected);
        var config = Path.Combine(runtime, "gitconfig");
        var original = File.ReadAllBytes(config);
        File.WriteAllBytes(config, new byte[original.Length]);
        await Load();
        Require(File.ReadAllBytes(config).SequenceEqual(original), "same-size modified file repaired");
        var checkout = Directory.CreateDirectory(Path.Combine(root, "queued-git-operation")).FullName;
        (await GitTools.RunAsync(GitTools.Command(checkout, ["init", "-b", "startup-test"]), default)).Require();
        var retry = Directory.CreateDirectory(Path.Combine(root, "cold-start")).FullName;
        var obstruction = Path.Combine(retry, "runtime");
        File.WriteAllText(obstruction, "temporary initialization failure");
        var starting = GitTools.InitializeAsync(assembly, retry, ex => throw ex);
        await Until(() => GitTools.Runtime.LastError != null);
        Require(GitTools.Runtime is { Source: "starting", Stage: "extract" } && !GitTools.Available,
            "temporary failure reports its stage and cannot fall back to an external Git");
        var queued = GitWorkspace.CurrentBranchAsync(checkout, default);
        Require(!queued.IsCompleted, "local Git command waits while embedded tools are unavailable");
        using (var stop = new CancellationTokenSource())
        {
            var cancelled = GitWorkspace.CurrentBranchAsync(checkout, stop.Token);
            stop.Cancel();
            try { await cancelled; throw new Exception("cancelled operation ran"); }
            catch (OperationCanceledException) { Require(!starting.IsCompleted, "cancelled command does not cancel shared initialization"); }
        }
        File.Delete(obstruction);
        await starting;
        Require(await queued == "startup-test", "queued branch lookup continues after verification");
        Require(GitTools.Runtime is { Source: "bundled", Stage: "ready", Attempt: 2 } && GitTools.Available && GitTools.HasLfs,
            "automatic retry recovered the bundled tools");
        Require(!File.Exists(Path.Combine(home, ".gitconfig")), "self-test leaves global profile untouched");
    }
}
