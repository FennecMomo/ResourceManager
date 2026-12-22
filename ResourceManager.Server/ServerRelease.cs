using System.Security.Cryptography;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

// Query only the server channel. The repository's latest release is reserved for the desktop app.
internal record ServerRelease(Version Version, Uri Url, long Size, string Digest)
{
    private const string FileName = "ResourceManager.Server-win-x64.zip";
    private static readonly HttpClient Client = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromMinutes(5),
        DefaultRequestHeaders = { { "User-Agent", "ResourceManager.Server-Updater" } }
    };

    internal static async Task<ServerRelease?> CheckAsync(Version installed, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var endpoint = new Uri(UpdateClient.LatestReleaseUrl, "../releases?per_page=100");
            using var response = await Client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            return Select(document.RootElement, installed);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("GitHub 连接超时。"); }
    }

    internal static ServerRelease? Select(JsonElement releases, Version installed)
    {
        ServerRelease? best = null;
        foreach (var release in releases.EnumerateArray())
        {
            var tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!tag.StartsWith("server-v", StringComparison.Ordinal) || release.GetProperty("draft").GetBoolean() ||
                release.GetProperty("prerelease").GetBoolean() || !Version.TryParse(tag[8..], out var version) ||
                version.Build < 0 || version.Revision >= 0 || tag != "server-v" + version || version <= (best?.Version ?? installed))
                continue;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != FileName) continue;
                var url = new Uri($"https://github.com/FennecMomo/ResourceManager/releases/download/{tag}/{FileName}");
                var size = asset.GetProperty("size").GetInt64();
                var digest = asset.TryGetProperty("digest", out var field) ? field.GetString() : null;
                if (size is <= 0 or > ServerUpdateArchive.Limit || digest is not { Length: 71 } ||
                    !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(Uri.IsHexDigit) ||
                    asset.GetProperty("browser_download_url").GetString() != url.AbsoluteUri)
                    continue;
                best = new(version, url, size, digest[7..]);
            }
        }
        return best;
    }

    internal async Task DownloadAsync(string file, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        using var response = await Client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != Size)
            throw new InvalidDataException("下载大小与发布信息不一致。");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, timeout.Token)) != 0)
        {
            if (output.Position + read > Size) throw new InvalidDataException("下载大小超出发布信息。");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }
        if (output.Length != Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载文件与发布信息不一致。");
    }
}
