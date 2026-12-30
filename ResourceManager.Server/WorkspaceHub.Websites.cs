using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private sealed record SiteRow(Website Site, string? Release);
    private readonly SemaphoreSlim siteChanges = new(1, 1);
    private readonly ConcurrentDictionary<string, WebsiteRuntime> runtimes = new();
    private CancellationToken websiteShutdown;
    internal ServerRecovery? Recovery { get; set; }

    private SiteRow[] SiteRows()
    {
        using var db = Open();
        using var read = Command(db, "SELECT json FROM websites");
        using var reader = read.ExecuteReader();
        var result = new List<SiteRow>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<SiteRow>(reader.GetString(0), WorkspaceProtocol.Json)!);
        return result.ToArray();
    }

    internal Website[] Websites(string token, string device)
    {
        lock (gate) Authenticate(token, device, false);
        return SiteRows().Select(r => r.Site with
        {
            Running = r.Release == null || runtimes.TryGetValue(r.Site.Id, out var host) && host.Running
        }).OrderByDescending(s => s.Updated).ToArray();
    }

    private static SiteRow Owned(SiteRow[] rows, string device, string id, int revision)
    {
        var row = rows.SingleOrDefault(r => r.Site.Id == id)
            ?? throw new WorkspaceException("该网站已撤下，请刷新。", HttpStatusCode.NotFound);
        if (row.Site.Owner != device) throw new WorkspaceException("仅创建此条目的设备可以管理它。", HttpStatusCode.Forbidden);
        if (row.Site.Revision != revision) throw new WorkspaceException("网站已被更新，请刷新后再操作。", HttpStatusCode.Conflict);
        return row;
    }

    private int AvailablePort(SiteRow[] rows)
    {
        var occupied = rows.Select(r => r.Site.Port).Append(options.ApiPort).Append(options.AdminPort).ToHashSet();
        for (var p = Website.FirstPort; p <= Website.LastPort; p++)
        {
            if (occupied.Contains(p)) continue;
            using var listener = new TcpListener(IPAddress.Parse(options.ApiAddress), p);
            try { listener.Start(); return p; }
            catch (SocketException) { }
        }
        throw new InvalidDataException("没有空闲的网站端口。");
    }

    private string SitePath(string id, string folder)
    {
        if (!Guid.TryParseExact(id, "N", out _) || folder != "data" && !Guid.TryParseExact(folder, "N", out _))
            throw new InvalidDataException("网站目录标识无效。");
        return StoredPaths.Resolve(UploadRoot, $"websites/{id}/{folder}");
    }

    private async Task StartSiteAsync(SiteRow row, CancellationToken ct)
    {
        var site = row.Site;
        if (row.Release == null) return;
        if (site.Port is < Website.FirstPort or > Website.LastPort) throw new InvalidDataException("网站端口无效。");
        runtimes[site.Id] = await WebsiteRuntime.StartAsync(options.ApiAddress, site.Port,
            SitePath(site.Id, row.Release), SitePath(site.Id, "data"), site.Backend, ct, Recovery);
    }

    private async Task StopSiteAsync(string id)
    {
        if (runtimes.TryRemove(id, out var runtime)) await runtime.DisposeAsync();
    }

    private async Task ResumeSiteAsync(SiteRow row, CancellationToken ct)
    {
        try { await StartSiteAsync(row, ct); }
        catch (Exception ex) { Audit("website.start", row.Site.Owner, row.Site.Id, ex.GetType().Name); }
    }

    private async Task RunWebsitesAsync(CancellationToken stop)
    {
        websiteShutdown = stop;
        await siteChanges.WaitAsync(stop);
        try
        {
            foreach (var row in SiteRows())
            {
                if (stop.IsCancellationRequested) break;
                if (row.Release != null) await ResumeSiteAsync(row, stop);
            }
        }
        finally { siteChanges.Release(); }
        try { await Task.Delay(Timeout.Infinite, stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        await siteChanges.WaitAsync();
        try { await Task.WhenAll(runtimes.Keys.Select(StopSiteAsync)); }
        finally { siteChanges.Release(); }
    }

    private void DiscardRelease(string id, string? release)
    {
        if (release == null) return;
        try
        {
            var directory = SitePath(id, release);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
            // A rejected upload or the last static release must not block later storage migration.
            // Remove only empty parents. Never recursively remove the sibling backend data.
            var owner = Directory.GetParent(directory)!;
            if (owner.Exists && !owner.EnumerateFileSystemInfos().Any()) owner.Delete();
            var root = owner.Parent!;
            if (root.Exists && !root.EnumerateFileSystemInfos().Any()) root.Delete();
        }
        catch (Exception ex) { Audit("website.cleanup", "", id, ex.GetType().Name); }
    }

    private async Task<bool> StageSiteAsync(string id, string release, HttpRequest upload, CancellationToken ct)
    {
        if (upload.ContentType != "application/zip" || upload.ContentLength is not > 0 or > Website.PackageLimit ||
            options.MaxFileBytes > 0 && upload.ContentLength > options.MaxFileBytes)
            throw new InvalidDataException("请选择符合服务器大小限制的 ZIP，最大 256 MiB。");
        var target = SitePath(id, release);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var zip = target + ".zip";
        try
        {
            await using (var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await upload.Body.CopyToAsync(output, ct);
                if (output.Length != upload.ContentLength) throw new InvalidDataException("网站包上传不完整。");
            }
            return await WebsitePackage.ExtractAsync(zip, target, ct);
        }
        finally { File.Delete(zip); }
    }

    internal async Task<Website> SaveWebsiteAsync(string token, string device, WebsiteDraft draft, HttpRequest? upload, CancellationToken ct)
    {
        lock (gate) Authenticate(token, device, false);
        draft = draft.Normalize();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, websiteShutdown);
        ct = linked.Token;
        if (!await siteChanges.WaitAsync(0, ct)) throw new WorkspaceException("网站正在部署或恢复，请稍后重试。", HttpStatusCode.Conflict);
        var id = draft.Id ?? Guid.NewGuid().ToString("N");
        string? staged = null;
        try
        {
            var rows = SiteRows();
            var prior = draft.Id == null ? null : Owned(rows, device, id, draft.Revision);
            if (prior == null && rows.Length >= 500) throw new InvalidDataException("网站数量已达上限。");
            if (rows.Any(r => r.Site.Id != id && r.Site.Name.Equals(draft.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("已存在同名网站，请更换名称或编辑原记录。");
            var hosted = upload != null || prior?.Release != null;
            if (prior != null && hosted != (prior.Release != null) || hosted && draft.Address != null)
                throw new InvalidDataException("已有网址和托管网站不能互相替换。");
            var address = hosted ? null : Website.Parse(draft.Address).AbsoluteUri;
            var port = hosted ? prior?.Site.Port ?? AvailablePort(rows) : 0;
            var backend = prior?.Site.Backend ?? false;
            if (upload != null)
            {
                staged = Guid.NewGuid().ToString("N");
                backend = await StageSiteAsync(id, staged, upload, ct);
                if (prior != null && prior.Site.Backend != backend) throw new InvalidDataException("更换包时请保持网站类型一致。");
            }
            var member = Snapshot().Members.FirstOrDefault(m => m.Profile.DeviceId == device)
                ?? throw new WorkspaceException("该设备已失去访问权限。", HttpStatusCode.Forbidden);
            var site = new Website(id, draft.Name, draft.Description, device, hosted ? member.Profile.Nickname : "", draft.Revision + 1,
                DateTimeOffset.UtcNow, address, port, backend);
            var next = new SiteRow(site, staged ?? prior?.Release);
            var replace = hosted && (staged != null || !runtimes.TryGetValue(id, out var host) || !host.Running);
            try
            {
                if (replace)
                {
                    await StopSiteAsync(id);
                    await StartSiteAsync(next, ct);
                }
                ct.ThrowIfCancellationRequested();
                lock (gate)
                {
                    Authenticate(token, device, false);
                    using var db = Open();
                    using var save = Command(db, "INSERT OR REPLACE INTO websites VALUES($id,$json)",
                        "$id", id, "$json", JsonSerializer.Serialize(next, WorkspaceProtocol.Json));
                    save.ExecuteNonQuery();
                }
            }
            catch
            {
                if (replace)
                {
                    await StopSiteAsync(id);
                    if (prior != null && !websiteShutdown.IsCancellationRequested) await ResumeSiteAsync(prior, websiteShutdown);
                }
                throw;
            }
            if (staged != null && prior != null) DiscardRelease(id, prior.Release);
            staged = null;
            Audit("website.save", device, id, "OK");
            return site;
        }
        finally
        {
            DiscardRelease(id, staged);
            siteChanges.Release();
        }
    }

    internal async Task<bool> RemoveWebsiteAsync(string token, string device, string id, int revision, CancellationToken ct)
    {
        lock (gate) Authenticate(token, device, false);
        if (!await siteChanges.WaitAsync(0, ct)) throw new WorkspaceException("正在部署，请稍后重试。", HttpStatusCode.Conflict);
        try
        {
            var prior = Owned(SiteRows(), device, id, revision);
            using var db = Open();
            using var remove = Command(db, "DELETE FROM websites WHERE id=$id", "$id", id);
            remove.ExecuteNonQuery();
            await StopSiteAsync(id);
            DiscardRelease(id, prior.Release);
            // Persistent backend data belongs to the publisher, not to a disposable release.
            Audit("website.remove", device, id, "OK");
            return true;
        }
        finally { siteChanges.Release(); }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapWebsites(this WebApplication app)
    {
        const string prefix = "/api/v1/workspace/websites";
        app.MapGet(prefix, (HttpContext c, WorkspaceHub hub) => Execute(() => Results.Ok(hub.Websites(Token(c), Device(c)))));
        app.MapPost(prefix, (WebsiteDraft draft, HttpContext c, WorkspaceHub hub, CancellationToken t) =>
            SiteResult(() => hub.SaveWebsiteAsync(Token(c), Device(c), draft, null, t)));
        app.MapPost(prefix + "/package", (HttpContext c, WorkspaceHub hub, CancellationToken t) =>
            SiteResult(() =>
            {
                var data = Convert.FromBase64String(c.Request.Headers["X-RM-Website"].ToString());
                var draft = JsonSerializer.Deserialize<WebsiteDraft>(data, WorkspaceProtocol.Json) ?? throw new InvalidDataException();
                return hub.SaveWebsiteAsync(Token(c), Device(c), draft, c.Request, t);
            }));
        app.MapDelete(prefix + "/{id}", (string id, int revision, HttpContext c, WorkspaceHub hub, CancellationToken t) =>
            SiteResult(() => hub.RemoveWebsiteAsync(Token(c), Device(c), id, revision, t)));
    }

    private static async Task<IResult> SiteResult<T>(Func<Task<T>> run)
    {
        try { return Results.Ok(await run()); }
        catch (WorkspaceException ex) { return Results.Json(new { error = ex.Message }, statusCode: (int)ex.Code); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        catch (Exception ex) when (ex is JsonException or FormatException or System.Security.Cryptography.CryptographicException)
        { return Results.Json(new { error = "网站清单或签名无效。" }, statusCode: 400); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return Results.Json(new { error = "网站文件或端口不可用，请检查部署目录、签名入口及端口占用。" }, statusCode: 409); }
    }
}
