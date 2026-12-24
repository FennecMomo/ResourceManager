using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using ResourceManager.Core;

namespace ResourceManager.Server;

internal record UpdateJob(int ProcessId, string ServerId, string Version, string NextVersion, string Data, string Config,
    int AdminPort, string ApiAddress, int ApiPort);

internal record UpdateStatus(string State, string From, string To, DateTimeOffset Time, string Message);

internal static class ServerUpdates
{
    private record Candidate(string Path, Version Version);
    private record Remote(Version Version, Func<string, CancellationToken, Task> Download, byte[]? Manifest = null);
    private record Prepared(string Id, string Directory, string Version);

    public static void MapServerUpdates(this WebApplication app, ServerRuntimeOptions options, ServerStore store, string[] args)
    {
        const string endpoint = "/admin/api/updates";
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        var root = current.Parent?.FullName ?? current.FullName;
        var marker = Path.Combine(root, "managed-v1");
        var enabled = OperatingSystem.IsWindows() && current.Name == "current" &&
            Path.GetFileName(Environment.ProcessPath) == ServerUpdateArchive.ProgramName && args is ["--config", _] &&
            Path.IsPathFullyQualified(args[1]) && File.Exists(marker) &&
            File.ReadAllText(marker).Equals(args[1], StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFullPath(options.DataDirectory).StartsWith(current.FullName.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        var folder = Path.Combine(root, "updates");
        if (enabled && Directory.Exists(folder)) _ = ReleaseWorkersAsync(folder);
        var sources = new[]
        {
            Environment.GetEnvironmentVariable("RM_SERVER_UPDATE_DIRECTORY"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ResourceManager"),
            Path.Combine(options.DataDirectory, "updates", "inbox")
        }.OfType<string>().Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var mutex = new SemaphoreSlim(1, 1);
        Prepared? prepared = null;
        Remote? online = null;
        var restarting = false;
        app.MapGet(endpoint, () => Results.Ok(new
        {
            enabled, options.Version, options.ServerName, lanEnabled = options.DiscoveryEnabled,
            sources = enabled ? sources : [],
            last = enabled ? ReadStatus(folder) : null
        }));

        async Task<IResult> Locked(HttpContext context, Func<Task<IResult>> action)
        {
            if (!enabled) return Results.BadRequest("请使用 Windows x64 安装版服务端。");
            if (!AdminAccess.Allows(context, options) || context.Request.Headers["X-ResourceManager-Update"] != "1")
                return Results.StatusCode(403);
            if (!await mutex.WaitAsync(0)) return Results.Conflict("正在处理其他更新请求。");
            try
            {
                if (restarting) return Results.Conflict("服务端正在重启。");
                return await action();
            }
            catch (BadHttpRequestException ex) { return Results.Text(ex.Message, statusCode: ex.StatusCode); }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            { return Results.BadRequest("更新请求超时，请重试。"); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Logger.LogWarning(ex, "服务端更新请求失败");
                return Results.BadRequest(ex.Message);
            }
            finally { mutex.Release(); }
        }

        var hub = app.Services.GetRequiredService<WorkspaceHub>();
        app.MapGet(endpoint + "/storage", () => Results.Ok(hub.StorageReport(ServerConfiguration.InstallRoot)));
        Task<IResult> MigrateStorage(HttpContext context) => Locked(context, async () =>
        {
            if (context.Request.Headers["X-ResourceManager-Server"] != store.ServerId ||
                Environment.GetEnvironmentVariable("RM_UPLOAD_DIR") != null ||
                ServerConfiguration.Load(args, options.Version) != (options with { UploadDirectory = hub.UploadRoot }))
                return Results.Conflict("服务器身份、环境变量或配置已变化，请核对后再迁移。");
            return Results.Ok(await hub.MigrateUploadsAsync(root, args[1], context.RequestAborted));
        });
        app.MapPost(endpoint + "/storage/migrate", (Delegate)MigrateStorage);

        // Local relocation needs an orderly shutdown of the *specific* verified instance.
        // Do not expose stop to LAN administrators or accept a process/path to launch.
        Task<IResult> StopForMove(HttpContext context) => Locked(context, () =>
        {
            var address = context.Connection.RemoteIpAddress;
            if (address == null || !System.Net.IPAddress.IsLoopback(address) ||
                context.Request.Headers["X-ResourceManager-Server"] != store.ServerId ||
                context.Request.Headers["X-ResourceManager-Pid"] != Environment.ProcessId.ToString())
                return Task.FromResult(Results.StatusCode(403));
            if (prepared != null || ServerConfiguration.Load(args, options.Version) != (options with { UploadDirectory = hub.UploadRoot }))
                return Task.FromResult(Results.Conflict("有待安装的更新或配置发生变化，暂不能搬迁。"));
            restarting = true;
            context.Response.OnCompleted(() => { app.Lifetime.StopApplication(); return Task.CompletedTask; });
            return Task.FromResult(Results.Accepted());
        });
        app.MapPost(endpoint + "/storage/stop-for-move", (Delegate)StopForMove);

        Task<IResult> Check(HttpContext context) => Locked(context, async () =>
        {
            online = null;
            var (best, warnings) = FindPackage(sources, options.Version);
            if (options.DiscoveryEnabled)
            {
                try
                {
                    var lan = await LanServerRelease.FindAsync(store.ServerId, options, warnings, context.RequestAborted);
                    if (lan != null && (best == null || lan.Version >= best.Version))
                    {
                        online = new(lan.Version, lan.DownloadAsync, lan.Package.Proof.Data);
                        return Results.Ok(new
                        {
                            version = lan.Version.ToString(), source = "lan", online = true, warnings,
                            file = $"局域网 · {lan.Peer.Nickname}（{lan.Peer.Ip}）· 我的发布"
                        });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { warnings.Add("无法检查局域网发布。" + ex.Message); }
            }
            if (best == null && context.Request.Query["online"] == "true")
            {
                try
                {
                    var github = await ServerRelease.CheckAsync(Version.Parse(options.Version), context.RequestAborted);
                    if (github != null)
                    {
                        online = new(github.Version, github.DownloadAsync);
                        return Results.Ok(new { version = github.Version.ToString(), file = "GitHub · " + Path.GetFileName(github.Url.AbsolutePath), source = "github", online = true, warnings });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { warnings.Add("无法检查 GitHub 版本。" + ex.Message); }
            }
            return Results.Ok(new { version = best?.Version.ToString(), file = Path.GetFileName(best?.Path), source = best == null ? null : "directory", online = false, warnings });
        });
        app.MapPost(endpoint + "/check", (Delegate)Check);

        Task<IResult> Prepare(HttpContext context) => Locked(context, async () =>
        {
            var request = context.Request;
            var id = Guid.NewGuid().ToString("N");
            var dir = Path.Combine(folder, id);
            Directory.CreateDirectory(dir);
            var uploaded = Path.Combine(dir, "package.zip");
            try
            {
                string zip;
                byte[]? manifest = null;
                if (request.ContentType == "application/zip")
                {
                    if (request.ContentLength is > ServerUpdateArchive.Limit) return Results.StatusCode(413);
                    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                        limit.MaxRequestBodySize = ServerUpdateArchive.Limit;
                    await using (var output = new FileStream(uploaded, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                        await request.Body.CopyToAsync(output, context.RequestAborted);
                    zip = uploaded;
                }
                else if (request.Query.ContainsKey("release"))
                {
                    if (online == null || request.Query["release"] != online.Version.ToString())
                        return Results.Conflict("在线版本已变化，请重新检查。");
                    await online.Download(uploaded, context.RequestAborted);
                    manifest = online.Manifest;
                    zip = uploaded;
                }
                else
                {
                    var (best, _) = FindPackage(sources, options.Version);
                    if (best == null) return Results.BadRequest("未发现更高版本的已签名安装包。");
                    zip = best.Path;
                }
                var info = ServerPackage.Extract(zip, Path.Combine(dir, "staged"), options.Version, manifest);
                if (request.Query.ContainsKey("release") && info.Version != request.Query["release"])
                    return Results.BadRequest("安装包版本与在线发布版本不一致。");
                if (prepared != null) DeleteWork(prepared.Directory);
                prepared = new(id, dir, info.Version);
                return Results.Ok(new { id, info.Version });
            }
            finally
            {
                if (prepared?.Id != id) DeleteWork(dir);
                else if (File.Exists(uploaded)) File.Delete(uploaded);
            }
        });
        app.MapPost(endpoint + "/prepare", (Delegate)Prepare);

        app.MapPost(endpoint + "/cancel/{id}", (HttpContext context, string id) => Locked(context, () =>
        {
            if (prepared?.Id == id)
            {
                DeleteWork(prepared.Directory);
                prepared = null;
            }
            return Task.FromResult(Results.Ok());
        }));

        app.MapPost(endpoint + "/apply/{id}", (HttpContext context, string id) => Locked(context, async () =>
        {
            if (prepared is not { } item || item.Id != id) return Results.Conflict("请重新选择并校验安装包。");
            if (ServerConfiguration.Load(args, options.Version) != (options with { UploadDirectory = hub.UploadRoot }))
                return Results.Conflict("运行配置已更改，请先重启服务端以应用配置。");
            if (ServerPackage.VerifyDirectory(Path.Combine(item.Directory, "staged"), true).Version != item.Version)
                return Results.BadRequest("安装包已变更，请重新校验。");
            var job = new UpdateJob(Environment.ProcessId, store.ServerId, options.Version, item.Version,
                options.DataDirectory, args[1], options.AdminPort, options.ApiAddress, options.ApiPort);
            await ServerUpdateWorker.StartAsync(item.Directory, job);
            restarting = true;
            context.Response.OnCompleted(() => { app.Lifetime.StopApplication(); return Task.CompletedTask; });
            return Results.Accepted(value: new { version = item.Version });
        }));
    }

    private static (Candidate? Best, List<string> Warnings) FindPackage(IEnumerable<string> sources, string version)
    {
        var warnings = new List<string>();
        Candidate? best = null;
        foreach (var source in sources)
        {
            try
            {
                if (!Directory.Exists(source))
                {
                    if (source == Environment.GetEnvironmentVariable("RM_SERVER_UPDATE_DIRECTORY"))
                        warnings.Add("无法访问更新目录 " + source);
                    continue;
                }
                foreach (var file in Directory.EnumerateFiles(source, "ResourceManager.Server*-win-x64.zip"))
                {
                    try
                    {
                        if (new FileInfo(file).Length > ServerUpdateArchive.Limit) throw new InvalidDataException("安装包过大。");
                        using var zip = ZipFile.OpenRead(file);
                        var next = Version.Parse(ServerPackage.Inspect(zip).Version);
                        if (next > (best?.Version ?? Version.Parse(version))) best = new(file, next);
                    }
                    catch (Exception ex) { warnings.Add($"{Path.GetFileName(file)} — {ex.Message}"); }
                }
            }
            catch (Exception ex) { warnings.Add(ex.Message); }
        }
        return (best, warnings);
    }

    private static UpdateStatus? ReadStatus(string folder)
    {
        var path = Path.Combine(folder, "status.json");
        try { return File.Exists(path) ? JsonSerializer.Deserialize<UpdateStatus>(File.ReadAllText(path)) : null; }
        catch (Exception ex) { return new("error", "", "", DateTimeOffset.UtcNow, ex.Message); }
    }

    // The replacement starts while its parent still has worker.exe mapped.
    private static async Task ReleaseWorkersAsync(string folder)
    {
        foreach (var job in new DirectoryInfo(folder).GetDirectories())
        {
            if (!Guid.TryParseExact(job.Name, "N", out _) || job.LinkTarget != null) continue;
            var helper = Path.Combine(job.FullName, "worker.exe");
            for (var attempt = 0; attempt < 120 && File.Exists(helper); attempt++)
            {
                try { File.Delete(helper); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
            }
        }
    }

    internal static void DeleteWork(string directory)
    {
        var entry = new DirectoryInfo(directory);
        if (entry.Parent?.Name != "updates" || !Guid.TryParseExact(entry.Name, "N", out _) || !entry.Exists || entry.LinkTarget != null) return;
        try { entry.Delete(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
