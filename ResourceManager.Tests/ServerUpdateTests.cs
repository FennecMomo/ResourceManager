using System.IO.Compression;
using System.Text.Json;
using ResourceManager.Server;

namespace ResourceManager.Tests;

public class ServerUpdateTests
{
    private static object Release(string tag, bool draft = false, bool prerelease = false, string? url = null,
        long size = 1024, string? hash = null, string name = "ResourceManager.Server-win-x64.zip") => new
    {
        tag_name = tag, draft, prerelease,
        assets = new[] { new { name, size, digest = hash ?? "sha256:" + new string('d', 64),
            browser_download_url = url ?? $"https://github.com/FennecMomo/ResourceManager/releases/download/{tag}/{name}" } }
    };

    [Fact]
    public void OnlyTheHighestStableServerPackageIsSelected()
    {
        var releases = JsonSerializer.SerializeToElement(new[]
        {
            Release("v9.9.9"), Release("server-v1.2.3"), Release("server-v2.0.0", draft: true),
            Release("server-v3.0.0", prerelease: true), Release("server-v1.10.0"), Release("server-v1.9.0"),
            Release("server-v4.0.0", name: "ResourceManager.Server-portable-win-x64.zip"),
            Release("server-v4.1.0", name: "ResourceManager.Server-linux-x64.tar.gz"),
            Release("server-v1.11.0-rc.1"), Release("server-v2.1.0.0")
        });
        var next = ServerRelease.Select(releases, new(1, 0, 0));
        Assert.Equal(new Version(1, 10, 0), next?.Version);
        Assert.Null(ServerRelease.Select(releases, new(1, 10, 0)));
    }

    [Fact]
    public void InvalidAssetAddressSizeOrDigestCannotBecomeAnUpdate()
    {
        var releases = JsonSerializer.SerializeToElement(new[]
        {
            Release("server-v1.0.1", url: "https://example.com/other.zip"),
            Release("server-v1.0.2", size: ResourceManager.Core.ServerUpdateArchive.Limit + 1), Release("server-v1.0.3", size: 0),
            Release("server-v1.0.4", hash: "sha256:fa"), Release("server-v1.0.5", hash: "sha256:" + new string('z', 64))
        });
        Assert.Null(ServerRelease.Select(releases, new(1, 0, 0)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsMissingAndForgedSignature(bool addSignature)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            using (var manifest = zip.CreateEntry("update.json").Open()) manifest.Write("{}"u8);
            if (addSignature) { using var signature = zip.CreateEntry("update.sig").Open(); signature.Write(new byte[64]); }
        }
        stream.Position = 0;
        using var archive = new ZipArchive(stream);
        Assert.Throws<InvalidDataException>(() => ServerPackage.Inspect(archive));
    }
}
