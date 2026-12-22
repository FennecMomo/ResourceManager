using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using ResourceManager.Core;
using static ResourceManager.Core.ServerUpdateArchive;

namespace ResourceManager.Server;

// Installation and online upgrade consume the same signed archive. Nothing from it is executed
// until the signer, platform, complete file list, lengths and hashes have all been verified.
internal static class ServerPackage
{
    internal static Manifest Inspect(ZipArchive archive) => ServerUpdateArchive.Inspect(archive, out _);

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

    internal static Manifest Extract(string zip, string destination, string current, byte[]? expectedManifest = null)
    {
        if (new FileInfo(zip).Length > Limit) throw new InvalidDataException("安装包过大。");
        using var archive = ZipFile.OpenRead(zip);
        var manifest = ServerUpdateArchive.Inspect(archive, out var proof);
        if (expectedManifest != null && !proof.Data.AsSpan().SequenceEqual(expectedManifest))
            throw new InvalidDataException("局域网安装包与检查时的签名清单不一致，请重新检查更新。");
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
