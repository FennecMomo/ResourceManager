using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ResourceManager.Core;

public sealed record GitRuntimeInfo(string Source, string? GitVersion = null, string? LfsVersion = null,
    string? Stage = null, int Attempt = 0, string? LastError = null);

internal sealed record GitPrograms(string? Git, string? Lfs, string? Root = null);

internal static class BundledGit
{
    private const string Prefix = "ResourceManager.Git.";
    private const string DefaultConfig = """
        [core]
            symlinks = false
            autocrlf = true
            longpaths = true
        [http]
            sslBackend = schannel
        [filter "lfs"]
            clean = git-lfs clean -- %f
            smudge = git-lfs smudge -- %f
            process = git-lfs filter-process
            required = true
        """;

    private static Stream Asset(Assembly assembly, string name) =>
        assembly.GetManifestResourceStream(Prefix + name) ?? throw new InvalidDataException("内置 Git 资源缺失。");

    private static ZipArchive Verified(Assembly assembly, string key, string digest)
    {
        var stream = Asset(assembly, key + ".zip");
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) != digest)
                throw new InvalidDataException("内置 Git 安装包校验失败。");
            stream.Position = 0;
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }
        catch { stream.Dispose(); throw; }
    }

    private sealed record Entry(long Length, Func<Stream>? Source, byte[]? Digest = null)
    {
        public Stream Open() => Source?.Invoke() ?? throw new InvalidDataException("内置 Git 文件来源缺失。");

        public bool Matches(Stream actual)
        {
            var bytes = SHA256.HashData(actual);
            if (Digest != null) return Digest.AsSpan().SequenceEqual(bytes);
            using var source = Open();
            return SHA256.HashData(source).AsSpan().SequenceEqual(bytes);
        }
    }

    private static void AddEntries(Dictionary<string, Entry> files, Dictionary<string, Entry> entries, string prefix)
    {
        var strip = prefix == "GitLfs"
            ? entries.Keys.Single(path => path.EndsWith("/git-lfs.exe", StringComparison.Ordinal))[..^"git-lfs.exe".Length]
            : "";
        foreach (var (path, entry) in entries)
        {
            if (!path.StartsWith(strip, StringComparison.Ordinal)) throw new InvalidDataException("内置 Git 目录格式无效。");
            var name = path[strip.Length..];
            if (name.Contains('\\') || name.Contains(':') || name.Split('/').Any(p => p is "." or ".." or ""))
                throw new InvalidDataException("内置 Git 含无效路径。");
            files.Add(Path.Combine(prefix, name.Replace('/', Path.DirectorySeparatorChar)), entry);
        }
    }

    private static Dictionary<string, Entry> Contents(ZipArchive zip) =>
        zip.Entries.Where(e => !e.FullName.EndsWith('/')).ToDictionary(e => e.FullName, e => new Entry(e.Length, e.Open));

    private static Dictionary<string, Entry> Inventory(Assembly assembly, string prefix)
    {
        using var input = Asset(assembly, prefix + ".inventory");
        using var reader = new BinaryReader(input);
        var result = new Dictionary<string, Entry>();
        while (input.Position < input.Length)
        {
            var name = reader.ReadString();
            var length = reader.ReadInt64();
            var digest = reader.ReadBytes(32);
            if (length < 0 || digest.Length != 32) throw new InvalidDataException("内置 Git 清单无效。");
            result.Add(name, new(length, null, digest));
        }
        if (result.Count == 0) throw new InvalidDataException("内置 Git 清单为空。");
        return result;
    }

    // Verify the cache directly against embedded resources.
    private static bool Matches(string root, Dictionary<string, Entry> files)
    {
        if (!Directory.Exists(root)) return false;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        int found = 0;
        while (pending.TryPop(out var dir))
        {
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (item is DirectoryInfo child) { pending.Push(child); continue; }
                if (!files.TryGetValue(Path.GetRelativePath(root, item.FullName), out var expected) ||
                    item is not FileInfo file || file.Length != expected.Length) return false;
                using var actual = file.OpenRead();
                if (!expected.Matches(actual)) return false;
                found++;
            }
        }
        return found == files.Count;
    }

    private static void Install(string root, Dictionary<string, Entry> files)
    {
        if (Matches(root, files)) return;
        var staging = root + ".new-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (relative, file) in files)
            {
                var path = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var source = file.Open();
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                source.CopyTo(output);
            }
            if (!Matches(staging, files)) throw new IOException("内置 Git 文件释放后校验失败。");
            if (Directory.Exists(root))
            {
                // Retain unknown or locally altered files for diagnosis. Never execute them.
                if (Matches(root, files)) return;
                Directory.Move(root, root + ".damaged-" + Guid.NewGuid().ToString("N"));
            }
            Directory.Move(staging, root);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    private static Dictionary<string, Entry> SupportFiles(Assembly assembly)
    {
        var files = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "NOTICE.md", "GitLfs.LICENSE.md" })
        {
            using var source = Asset(assembly, name);
            files.Add(name, new(source.Length, () => Asset(assembly, name)));
        }
        var config = Encoding.UTF8.GetBytes(DefaultConfig + "\n");
        files.Add("gitconfig", new(config.Length, () => new MemoryStream(config, writable: false)));
        return files;
    }

    // Read the checksums from the program, never from the writable installation.
    // Keep the original archive verification path for cold starts, repair and older hosts.
    internal static bool MatchesInventory(Assembly assembly, string root)
    {
        if (!Directory.Exists(root) || !assembly.GetManifestResourceNames().Contains(Prefix + "MinGit.inventory")) return false;
        var files = SupportFiles(assembly);
        AddEntries(files, Inventory(assembly, "MinGit"), "MinGit");
        AddEntries(files, Inventory(assembly, "GitLfs"), "GitLfs");
        return Matches(root, files);
    }

    internal static GitPrograms Prepare(Assembly assembly, string directory)
    {
        var meta = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Where(a =>
            a.Key is "BundledMinGitHash" or "BundledGitLfsHash").ToDictionary(a => a.Key, a => a.Value!);
        if (!meta.TryGetValue("BundledMinGitHash", out var gitHash) || !meta.TryGetValue("BundledGitLfsHash", out var lfsHash))
            throw new InvalidDataException("内置 Git 版本信息缺失。");
        var runtime = Directory.CreateDirectory(Path.Combine(directory, "runtime")).FullName;
        if (File.GetAttributes(runtime).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("不支持链接的 Git 工具目录。");
        var root = Path.Combine(runtime, $"git-{gitHash[..12]}-{lfsHash[..12]}");
        var programs = new GitPrograms(Path.Combine(root, "MinGit", "cmd", "git.exe"), Path.Combine(root, "GitLfs", "git-lfs.exe"), root);
        if (MatchesInventory(assembly, root)) return programs;

        var files = SupportFiles(assembly);
        using var minGit = Verified(assembly, "MinGit", gitHash);
        using var gitLfs = Verified(assembly, "GitLfs", lfsHash);
        AddEntries(files, Contents(minGit), "MinGit");
        AddEntries(files, Contents(gitLfs), "GitLfs");
        Install(root, files);
        return programs;
    }
}
