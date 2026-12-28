using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

internal static class WebsitePackage
{
    private const long MaxExpanded = 512L * 1024 * 1024;
    private const int MaxFiles = 8192;
    private sealed record Manifest(string Product, string Runtime, string EntryPoint, ServerUpdateArchive.Entry[] Files);

    // A static archive is data only. It never supplies a process name, command, or startup arguments.
    internal static async Task<bool> ExtractAsync(string zip, string destination, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count is 0 or > MaxFiles) throw new InvalidDataException("网站包为空或超过 8192 项。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.TrimEnd('/');
            if (!StoredPaths.Valid(name) || name.Length > 400 || name.Contains("//") || !names.Add(name) ||
                (entry.ExternalAttributes & 0x400) != 0 || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                entry.Length > MaxExpanded - total)
                throw new InvalidDataException("网站包存在重复、无效路径、链接或解压后超过 512 MiB。");
            total += entry.Length;
        }
        var backend = names.Contains("website.json") || names.Contains("website.sig");
        if (!backend && archive.GetEntry("index.html") is not { Length: > 0 })
            throw new InvalidDataException("静态站点需要在 ZIP 根目录提供 index.html。后端请使用签名网站包。");
        if (backend && (archive.GetEntry("website.json") is not { Length: > 0 and <= 2097152 } ||
                        archive.GetEntry("website.sig") is not { Length: > 0 and <= 128 }))
            throw new InvalidDataException("后端包缺少有效的网站清单或签名。");

        Directory.CreateDirectory(destination);
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) continue;
            var path = StoredPaths.Resolve(destination, entry.FullName);
            if (!backend && (entry.FullName.Split('/').Any(p => p.StartsWith('.')) ||
                Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll" or ".ps1" or ".bat" or ".cmd" or ".pfx" or ".key" or ".pem" or ".db" or ".sqlite"))
                throw new InvalidDataException("静态包不能包含服务程序、脚本命令、密钥、数据库或隐藏文件。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true);
            long written = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token)) > 0)
            {
                if ((written += count) > entry.Length) throw new InvalidDataException("网站包文件长度异常。");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
            if (written != entry.Length) throw new InvalidDataException("网站包文件不完整。");
        }
        if (backend) await VerifyBackendAsync(destination, token);
        return backend;
    }

    // Recheck the complete signed file set on every start, including automatic recovery.
    internal static async Task<string> VerifyBackendAsync(string directory, CancellationToken token)
    {
        async Task<byte[]> Read(string name, int limit)
        {
            var path = StoredPaths.Resolve(directory, name);
            if (new FileInfo(path).Length > limit) throw new InvalidDataException("网站发布清单过大。");
            return await File.ReadAllBytesAsync(path, token);
        }
        var bytes = await Read("website.json", 2097152);
        var signature = await Read("website.sig", 128);
        if (!ServerUpdateArchive.SignedByPublisher(bytes, signature))
            throw new InvalidDataException("后端网站包未通过发布签名验证。");
        var info = JsonSerializer.Deserialize<Manifest>(bytes, JsonSerializerOptions.Web);
        if (info is not { Product: "ResourceManager.Website", Runtime: "win-x64", Files.Length: > 0 and <= MaxFiles, EntryPoint: { } exe }
            || !StoredPaths.Valid(exe) || exe.Contains('/') || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("需要签名的 Windows x64 后端网站包。");
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "website.json", "website.sig" };
        foreach (var entry in info.Files)
        {
            if (entry == null || !StoredPaths.Valid(entry.Path) || !files.Add(entry.Path))
                throw new InvalidDataException("后端文件清单不完整。");
            var path = StoredPaths.Resolve(directory, entry.Path);
            await using var stream = File.OpenRead(path);
            if (stream.Length != entry.Size || !Convert.ToHexString(await SHA256.HashDataAsync(stream, token))
                    .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("后端网站文件与发布清单不符。");
        }
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var folder))
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("网站目录不允许包含链接。");
                if (file is DirectoryInfo) pending.Push(file.FullName);
                else if (!files.Contains(Path.GetRelativePath(directory, file.FullName).Replace('\\', '/')))
                    throw new InvalidDataException("后端目录存在未签名文件。");
            }
        }
        if (!files.Contains(exe)) throw new InvalidDataException("未找到签名的网站入口。");
        return StoredPaths.Resolve(directory, exe);
    }
}
