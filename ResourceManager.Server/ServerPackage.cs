using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ResourceManager.Server;

// Installation and online upgrade consume the same signed archive. Nothing from it is executed
// until the signer, platform, complete file list, lengths and hashes have all been verified.
internal static class ServerPackage
{
    internal const long Limit = 256L * 1024 * 1024;
    internal const string ProgramName = "ResourceManager.Server.exe";
    internal record Entry(string Path, long Size, string Sha256);
    internal record Manifest(string Product, string Version, string Runtime, Entry[] Files);
    private static readonly string[] Required =
    [
        ProgramName, "Install.cmd", "Install-Server.ps1", "wwwroot/admin/index.html", "wwwroot/admin/app.js",
        "wwwroot/admin/styles.css", "wwwroot/admin/notices.html", "wwwroot/admin/notices.js",
        "wwwroot/admin/notices.css", "wwwroot/admin/updates.html", "wwwroot/admin/updates.js", "wwwroot/admin/updates.css"
    ];

    private static Manifest Confirm(byte[] data, byte[] signature)
    {
        using var key = ECDsa.Create();
        using var pem = new StreamReader(typeof(ServerPackage).Assembly.GetManifestResourceStream("ResourceManager.ReleaseKey")!);
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pem.ReadToEnd()), out _);
        if (!key.VerifyData(data, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("安装包发布签名无效。");
        var manifest = JsonSerializer.Deserialize<Manifest>(data, JsonSerializerOptions.Web);
        if (manifest is not { Product: "ResourceManager.Server", Runtime: "win-x64", Files.Length: > 0 and <= 80 } ||
            !Version.TryParse(manifest.Version, out var version) || version.Build < 0 || version.Revision != -1)
            throw new InvalidDataException("需要 Windows x64 版资源管理器服务端安装包。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in manifest.Files)
        {
            if (file.Size < 0 || file.Size > Limit || (total += file.Size) > Limit || !names.Add(file.Path) ||
                file.Path is not (ProgramName or "Install.cmd" or "Install-Server.ps1" or "README.md" or "DEPLOYMENT.md") &&
                !Regex.IsMatch(file.Path, @"\Awwwroot/admin/[a-zA-Z0-9_-]+\.(js|html|css|png|svg)\z"))
                throw new InvalidDataException("安装包包含不支持的文件或大小。");
        }
        if (Required.Any(name => !names.Contains(name))) throw new InvalidDataException("服务端文件或管理页面不完整。");
        return manifest;
    }

    internal static Manifest Inspect(ZipArchive archive)
    {
        if (archive.Entries.Count > 82) throw new InvalidDataException("安装包文件过多。");
        byte[] Read(string name, int limit)
        {
            var item = archive.GetEntry(name) ?? throw new InvalidDataException("请选择包含发布签名的原始服务端 ZIP。");
            if (item.Length <= 0 || item.Length > limit) throw new InvalidDataException("安装包清单无效。");
            using var stream = item.Open();
            var buffer = new byte[(int)item.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }
        var info = Confirm(Read("update.json", 65536), Read("update.sig", 128));
        if (archive.Entries.Count != info.Files.Length + 2 ||
            info.Files.Any(file => archive.GetEntry(file.Path)?.Length != file.Size))
            throw new InvalidDataException("安装包与发布清单不符。");
        return info;
    }

    private static void Verify(Stream input, Entry file, Stream? output)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            if ((total += count) > file.Size) throw new InvalidDataException("文件超出清单长度。");
            hash.AppendData(buffer, 0, count);
            output?.Write(buffer, 0, count);
        }
        if (total != file.Size || !string.Equals(file.Sha256, Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包文件校验失败：" + file.Path);
    }

    internal static bool IsPayload(Entry f) => f.Path == ProgramName || f.Path.StartsWith("wwwroot/admin/", StringComparison.Ordinal);

    internal static Manifest VerifyDirectory(string directory, bool payloadOnly)
    {
        var manifest = Confirm(File.ReadAllBytes(Path.Combine(directory, "update.json")), File.ReadAllBytes(Path.Combine(directory, "update.sig")));
        if (payloadOnly)
        {
            var expected = manifest.Files.Where(IsPayload).Select(f => f.Path)
                .Append("update.json").Append("update.sig").ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Any(path => !expected.Contains(Path.GetRelativePath(directory, path).Replace('\\', '/'))))
                throw new InvalidDataException("待更新目录包含清单外的文件。");
        }
        foreach (var file in manifest.Files.Where(f => !payloadOnly || IsPayload(f)))
        {
            using var stream = File.OpenRead(Path.Combine(directory, file.Path));
            Verify(stream, file, null);
        }
        var exe = FileVersionInfo.GetVersionInfo(Path.Combine(directory, ProgramName));
        if (OperatingSystem.IsWindows() && $"{exe.FileMajorPart}.{exe.FileMinorPart}.{exe.FileBuildPart}" != manifest.Version)
            throw new InvalidDataException("程序版本与发布清单不一致。");
        return manifest;
    }

    internal static Manifest Extract(string zip, string destination, string current)
    {
        if (new FileInfo(zip).Length > Limit) throw new InvalidDataException("安装包过大。");
        using var archive = ZipFile.OpenRead(zip);
        var manifest = Inspect(archive);
        if (Version.Parse(manifest.Version) <= Version.Parse(current))
            throw new InvalidDataException("安装包版本必须高于当前版本。");
        if (Directory.Exists(destination)) throw new IOException("暂存目录已被占用。");
        Directory.CreateDirectory(destination);
        foreach (var file in manifest.Files)
        {
            var target = Path.Combine(destination, file.Path);
            using var input = archive.GetEntry(file.Path)!.Open();
            if (IsPayload(file))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                Verify(input, file, output);
            }
            else Verify(input, file, null);
        }
        foreach (var name in new[] { "update.json", "update.sig" })
            archive.GetEntry(name)!.ExtractToFile(Path.Combine(destination, name));
        return VerifyDirectory(destination, true);
    }
}
