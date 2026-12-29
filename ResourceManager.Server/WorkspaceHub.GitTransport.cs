using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private readonly SemaphoreSlim gitProcesses = new(12, 12);
    private readonly SemaphoreSlim[] gitWriters = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task GitRpc(HttpContext c, string id, string service, bool advertise)
    {
        if (service is not ("git-upload-pack" or "git-receive-pack")) throw new ArgumentException("不支持的 Git 操作。");
        var write = service == "git-receive-pack";
        var device = AuthorizeGit(c, id, write);
        var dir = Repository(id);
        if (!Directory.Exists(dir)) throw new IOException();
        var request = c.Request;
        if (!advertise && (!string.Equals(request.ContentType, $"application/x-{service}-request", StringComparison.OrdinalIgnoreCase)
            || request.Headers.ContentEncoding.ToString() is not ("" or "gzip")))
            throw new ArgumentException("Git 请求格式错误。");
        var ct = c.RequestAborted;
        var writer = write && !advertise ? gitWriters[(uint)id.GetHashCode() % (uint)gitWriters.Length] : null;
        if (writer != null) await writer.WaitAsync(ct);
        try
        {
            await gitProcesses.WaitAsync(ct);
            try
            {
                AuthorizeGit(c, id, write);
                var args = new List<string> { "-c", "receive.denyNonFastForwards=true", "-c", "receive.denyDeletes=true",
                    "-c", "transfer.fsckObjects=true", "-c", "gc.auto=0", service[4..], "--stateless-rpc" };
                if (advertise) args.Add("--advertise-refs");
                args.Add(".");
                var start = GitTools.Command(dir, args, server: true);
                start.Environment["GIT_COMMITTER_NAME"] = device;
                start.Environment["GIT_COMMITTER_EMAIL"] = device + "@workspace.local";
                using var git = Process.Start(start) ?? throw new IOException();
                using var cancel = ct.Register(() => GitTools.Stop(git));
                try
                {
                    var err = git.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
                    c.Response.ContentType = $"application/x-{service}-" + (advertise ? "advertisement" : "result");
                    if (advertise)
                    {
                        var prefix = $"# service={service}\n";
                        await c.Response.WriteAsync($"{prefix.Length + 4:x4}{prefix}0000", ct);
                    }
                    // Git pack data is binary and may be several GB. Drain the output while sending the request.
                    async Task Feed()
                    {
                        await using var input = git.StandardInput.BaseStream;
                        if (advertise) return;
                        if (request.Headers.ContentEncoding == "gzip")
                        {
                            await using var stream = new GZipStream(request.Body, CompressionMode.Decompress, true);
                            await stream.CopyToAsync(input, ct);
                        }
                        else await request.Body.CopyToAsync(input, ct);
                    }
                    await Task.WhenAll(Feed(), git.StandardOutput.BaseStream.CopyToAsync(c.Response.Body, ct), err);
                    await git.WaitForExitAsync(ct);
                    if (git.ExitCode != 0) throw new IOException();
                }
                finally { GitTools.Stop(git); }
                if (writer != null)
                {
                    // receive-pack may have finished just as the pushing client disconnected.
                    var tip = (await GitTools.HistoryAsync(dir, 1, CancellationToken.None, server: true)).FirstOrDefault();
                    lock (gate)
                    {
                        using var db = Open();
                        var p = Project(db, id);
                        SaveProject(db, p with { Tip = tip, Updated = DateTimeOffset.UtcNow });
                    }
                    Audit("project.receive", device, id, "OK");
                }
            }
            finally { gitProcesses.Release(); }
        }
        finally { writer?.Release(); }
    }

    private const long LfsLimit = 64L * 1024 * 1024 * 1024;
    private long MaxLfsBytes => options.MaxFileBytes > 0 ? Math.Min(LfsLimit, options.MaxFileBytes) : LfsLimit;
    private const string LfsMedia = "application/vnd.git-lfs+json";
    private sealed record LfsObject(string Oid, long Size);
    private sealed record LfsRequest(string Operation, LfsObject[] Objects, string[]? Transfers, string? HashAlgo);

    private string LfsPath(string id, string oid)
    {
        if (oid is not { Length: 64 } || !oid.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("LFS 对象编号无效。");
        return StoredPaths.Resolve(UploadRoot, $"git/lfs/{GitProject.Key(id)}/{oid[..2]}/{oid[2..4]}/{oid}");
    }

    internal async Task LfsBatch(HttpContext c, string id)
    {
        AuthorizeGit(c, id, false);
        var ct = c.RequestAborted;
        var batch = await JsonSerializer.DeserializeAsync<LfsRequest>(c.Request.Body, WorkspaceProtocol.Json, ct);
        if (batch?.Operation is not ("download" or "upload") || batch.Objects is not { Length: > 0 and <= 1000 } ||
            batch.Transfers is { Length: > 0 } && !batch.Transfers.Contains("basic") || batch.HashAlgo is not (null or "sha256"))
            throw new ArgumentException("仅支持 Git LFS basic 传输。");
        var upload = batch.Operation == "upload";
        AuthorizeGit(c, id, upload);
        // A TLS-terminating proxy forwards the original HTTPS scheme to a plain HTTP listener.
        // Only allow an upgrade here. Do not consume a forwarded host or affect authorization.
        var scheme = c.Request.IsHttps || string.Equals(c.Request.Headers["X-Forwarded-Proto"], Uri.UriSchemeHttps,
            StringComparison.OrdinalIgnoreCase) ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var objects = new List<object>();
        foreach (var obj in batch.Objects)
        {
            if (obj == null || obj.Size < 0) throw new ArgumentException("LFS 对象长度无效。");
            var file = new FileInfo(LfsPath(id, obj.Oid));
            var oid = obj.Oid;
            var size = obj.Size;
            if (upload && size > MaxLfsBytes)
                objects.Add(new { oid, size, error = new { code = 413, message = "LFS 文件超过服务端限制。" } });
            else if (file.Exists && file.Length != size)
                objects.Add(new { oid, size, error = new { code = 422, message = "LFS 对象长度不匹配。" } });
            else if (upload && file.Exists)
                objects.Add(new { oid, size });
            else if (!upload && !file.Exists)
                objects.Add(new { oid, size, error = new { code = 404, message = "此项目缺少 LFS 对象。" } });
            else
            {
                var href = $"{scheme}://{c.Request.Host}{GitProject.Route}/{id}.git/info/lfs/objects/{oid}?size={size}";
                var action = new { href };
                objects.Add(new { oid, size, authenticated = true, actions = new Dictionary<string, object> { [batch.Operation] = action } });
            }
        }
        await c.Response.WriteAsJsonAsync(new { transfer = "basic", objects }, WorkspaceProtocol.Json, LfsMedia, ct);
    }

    internal async Task LfsObjectTransfer(HttpContext c, string id, string oid)
    {
        var upload = HttpMethods.IsPut(c.Request.Method);
        var device = AuthorizeGit(c, id, upload);
        var path = LfsPath(id, oid);
        if (!upload)
        {
            if (!File.Exists(path)) { c.Response.StatusCode = 404; return; }
            await Results.File(path, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(c);
            return;
        }
        if (!long.TryParse(c.Request.Query["size"], out var size) || size < 0 ||
            c.Request.ContentLength is { } length && length != size)
            throw new ArgumentException("LFS 文件长度无效。");
        if (size > MaxLfsBytes) throw new WorkspaceException("LFS 文件超过服务端限制。", HttpStatusCode.RequestEntityTooLarge);
        var ct = c.RequestAborted;
        var limit = c.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = size;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var block = new byte[81920];
                int count;
                while ((count = await c.Request.Body.ReadAsync(block, ct)) != 0)
                {
                    if (file.Position + count > size) throw new ArgumentException("LFS 对象过长。");
                    hash.AppendData(block, 0, count);
                    await file.WriteAsync(block.AsMemory(0, count), ct);
                }
                if (file.Position != size || Convert.ToHexStringLower(hash.GetHashAndReset()) != oid)
                    throw new WorkspaceException("LFS 对象校验失败。", HttpStatusCode.UnprocessableEntity);
            }
            AuthorizeGit(c, id, true);
            try { File.Move(staged, path); }
            catch (IOException) when (File.Exists(path) && new FileInfo(path).Length == size) { }
            Audit("project.lfs", device, id, "OK");
            c.Response.StatusCode = 200;
        }
        finally { File.Delete(staged); }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapGitTransport(WebApplication app)
    {
        const string path = GitProject.Route + "/{id}.git";
        app.MapGet(path + "/info/refs", (HttpContext c, WorkspaceHub h, string id) =>
            GitResponse(c, () => h.GitRpc(c, id, c.Request.Query["service"].ToString(), true)));
        app.MapPost(path + "/{service}", (HttpContext c, WorkspaceHub h, string id, string service) =>
            GitResponse(c, () => h.GitRpc(c, id, service, false)));
        app.MapPost(path + "/info/lfs/objects/batch", (HttpContext c, WorkspaceHub h, string id) =>
            GitResponse(c, () => h.LfsBatch(c, id)));
        app.MapMethods(path + "/info/lfs/objects/{oid}", ["GET", "PUT"], (HttpContext c, WorkspaceHub h, string id, string oid) =>
            GitResponse(c, () => h.LfsObjectTransfer(c, id, oid)));
    }

    private static async Task GitResponse(HttpContext c, Func<Task> action)
    {
        c.Response.Headers.CacheControl = "no-store";
        try { await action(); }
        catch (Exception e) when (e is WorkspaceException or ArgumentException or JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (c.Response.HasStarted) { c.Abort(); return; }
            c.Response.StatusCode = e switch
            {
                WorkspaceException w => (int)w.Code,
                BadHttpRequestException b => b.StatusCode,
                ArgumentException or JsonException => 400,
                _ => 500
            };
            if (c.Response.StatusCode == 401) c.Response.Headers.WWWAuthenticate = "Basic realm=\"ResourceManager Git\"";
            await c.Response.WriteAsJsonAsync(new { message = e is WorkspaceException or ArgumentException ? e.Message : "Git 传输失败。" });
        }
    }
}
