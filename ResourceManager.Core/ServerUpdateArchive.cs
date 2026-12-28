using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ResourceManager.Core;

// Both the publishing client and the server validate the same signed bytes. Discovery never needs the full ZIP.
internal static class ServerUpdateArchive
{
    internal sealed record Proof(byte[] Data, byte[] Signature);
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

    internal static Manifest Confirm(byte[] data, byte[] signature)
    {
        if (data is not { Length: > 0 and <= 65536 } || signature is not { Length: > 0 and <= 128 })
            throw new InvalidDataException("安装包清单无效。");
        if (!SignedByPublisher(data, signature))
            throw new InvalidDataException("安装包发布签名无效。");
        return ParseManifest(data);
    }

    internal static bool SignedByPublisher(byte[] data, byte[] signature)
    {
        using var key = ECDsa.Create();
        using var pem = new StreamReader(typeof(ServerUpdateArchive).Assembly.GetManifestResourceStream("ResourceManager.ReleaseKey")!);
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pem.ReadToEnd()), out _);
        return key.VerifyData(data, signature, HashAlgorithmName.SHA256);
    }

    private static Manifest ParseManifest(byte[] data)
    {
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

    internal static Manifest Inspect(ZipArchive archive, out Proof proof)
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
        proof = new(Read("update.json", 65536), Read("update.sig", 128));
        var info = Confirm(proof.Data, proof.Signature);
        if (archive.Entries.Count != info.Files.Length + 2 ||
            info.Files.Any(file => archive.GetEntry(file.Path)?.Length != file.Size))
            throw new InvalidDataException("安装包与发布清单不符。");
        return info;
    }
}
