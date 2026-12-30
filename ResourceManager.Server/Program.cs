using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using ResourceManager.Core;
using ResourceManager.Server;

var version = Assembly.GetExecutingAssembly().GetName().Version is { } assemblyVersion
    ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}" : "0.0.1";
if (args.Contains("--version")) { Console.WriteLine(version); return; }
if (args is ["verify-install"] or ["verify-payload", _] or ["install-info", _])
{
    try
    {
        if (args[0] == "install-info")
        {
            var (id, name) = ServerStore.ReadInstallationIdentity(args[1]);
            Console.WriteLine(JsonSerializer.Serialize(new { serverId = id, serverName = name }));
        }
        else if (args[0] == "verify-payload") ServerPackage.VerifyDirectory(args[1], true);
        else ServerPackage.VerifyDirectory(AppContext.BaseDirectory, false);
    }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 4; }
    return;
}
if (args is ["lan-repair-service"])
{
    Environment.ExitCode = OperatingSystem.IsWindows() ? FirewallRepair.Run() : 2;
    return;
}
if (args is ["watch-server", ..])
{
    Environment.ExitCode = await ServerWatchdog.RunAsync(args, version);
    return;
}
if (args is ["apply-update"])
{
    Environment.ExitCode = await ServerUpdateWorker.RunAsync();
    return;
}
if (args.Contains("--help"))
{
    Console.WriteLine("ResourceManager.Server [check-config|doctor|migrate] [--config FILE] [--data-dir PATH] [--server-name NAME] [--api-address IP] [--api-port PORT] [--admin-port PORT] [--admin-lan true|false] [--watchdog-enabled true|false] [--discovery-port PORT] [--discovery-enabled true|false] [--max-devices COUNT] [--upload-dir PATH] [--max-capacity-bytes BYTES] [--max-file-bytes BYTES]\nPrecedence: defaults < JSON < RM_* environment < command line. Exit codes: 0 success, 2 invalid configuration, 3 storage error. Run migrate only while service is stopped."); return;
}
ServerRuntimeOptions options;
try { options = ServerConfiguration.Load(args, version); }
catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
{ Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, code = "CONFIG_INVALID", error = ex.Message })); Environment.ExitCode = 2; return; }
var command = args.FirstOrDefault() is "check-config" or "doctor" or "migrate" ? args[0] : null;
if (command is not null) { Environment.ExitCode = ServerConfiguration.RunCommand(command, options); return; }
var installation = ManagedInstallation.Resolve(options, args);
using var processLease = installation?.AcquireServer();
if (installation != null && processLease == null)
{
    Console.Error.WriteLine("SERVER_INSTANCE_BUSY");
    Environment.ExitCode = 5;
    return;
}
var gitSetup = GitTools.InitializeAsync(Assembly.GetExecutingAssembly(), ServerConfiguration.InstallRoot,
    ex => Console.Error.WriteLine($"Git runtime unavailable: {ex.Message}"));
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Parse(options.ApiAddress), options.ApiPort);
    if (options.AdminLan) server.ListenAnyIP(options.AdminPort);
    else server.ListenLocalhost(options.AdminPort);
    server.Limits.MaxRequestBodySize = 55L * 1024 * 1024;
});
builder.Services.Configure<FormOptions>(form => form.MultipartBodyLengthLimit = 55L * 1024 * 1024);
var protection = builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDirectory, "secrets")));
if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
builder.Services.AddSingleton(options);
ServerStore serverStore;
try { serverStore = new ServerStore(options.DataDirectory, options.ServerName); }
catch (Exception ex) { Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, code = "SERVER_STORAGE_INIT_FAILED", error = ex.GetType().Name })); Environment.ExitCode = 3; return; }
builder.Services.AddSingleton(serverStore);
var recovery = new ServerRecovery(installation, serverStore.ServerId, options, Environment.GetEnvironmentVariable("RM_UPDATE_GATE"));
builder.Services.AddSingleton(recovery);
if (recovery.Enabled) builder.Services.AddHostedService(services => services.GetRequiredService<ServerRecovery>());
builder.Services.AddSingleton<SubmissionLimiter>();
builder.Services.AddSingleton<GitHubFeedbackClient>();
builder.Services.AddSingleton<GitHubSessionManager>();
if (options.DiscoveryEnabled) builder.Services.AddHostedService<FeedbackDiscoveryService>();
builder.Services.AddSingleton<WorkspaceHub>();
builder.Services.AddHostedService(services => services.GetRequiredService<WorkspaceHub>());
builder.Services.AddHostedService<GitHubSyncService>();

var app = builder.Build();
var updateGate = Environment.GetEnvironmentVariable("RM_UPDATE_GATE");
Environment.SetEnvironmentVariable("RM_UPDATE_GATE", null);
recovery.Attach(app);

app.Use(async (context, next) =>
{
    if (updateGate is not null)
    {
        if (!File.Exists(updateGate)) updateGate = null;
        else if (context.Request.Path.Value is not ("/health/ready" or "/admin/api/state"))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "2";
            return;
        }
    }
    var adminPort = context.Connection.LocalPort == options.AdminPort;
    var adminPath = context.Request.Path.StartsWithSegments("/admin");
    if ((adminPort || adminPath) && !AdminAccess.Allows(context, options))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("请从允许的网络直接访问服务端管理端口。");
        return;
    }
    if (adminPort && !adminPath && context.Request.Path != "/")
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    if (context.Request.Path.StartsWithSegments("/api/v1/workspace"))
    {
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        long max = context.Request.Method == "POST" && context.Request.Path.StartsWithSegments("/api/v1/workspace/relay") && context.Request.Path.Value!.Count(c => c == '/') == 5 ? 9 * 1024 * 1024 : 1024 * 1024;
        if (context.Request.Method == "POST" && context.Request.Path == "/api/v1/workspace/websites/package")
            max = (int)Website.PackageLimit;
        if (context.Request.Path.StartsWithSegments(GitProject.Route) &&
            (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.Value!.EndsWith(".git/git-receive-pack", StringComparison.Ordinal) ||
             HttpMethods.IsPut(context.Request.Method) && context.Request.Path.Value!.Contains(".git/info/lfs/objects/", StringComparison.Ordinal)))
            max = 64L * 1024 * 1024 * 1024;
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = max;
        if (context.Request.ContentLength > max) { context.Response.StatusCode = 413; return; }
    }
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});

app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/admin", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.Redirect("/admin/");
        return;
    }
    await next();
});

app.UseDefaultFiles(new DefaultFilesOptions { RequestPath = "/admin" });
app.UseStaticFiles();

app.MapGet("/admin/", (IWebHostEnvironment environment) =>
    Results.File(Path.Combine(environment.WebRootPath, "admin", "index.html"), "text/html; charset=utf-8"));

app.MapGet("/", (HttpContext context) => context.Connection.LocalPort == options.AdminPort
    ? Results.Redirect("/admin/")
    : Results.Json(new { name = "ResourceManager.Server", version = options.Version, protocol = FeedbackRules.Protocol }));

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", (ServerStore store) => Results.Ok(new { status = "ready", store.ServerId }));
app.MapGet("/api/v1/capabilities", (ServerStore store) => Results.Ok(new FeedbackServerCapabilities(store.ServerId,
    store.ServerName, options.Version, FeedbackRules.Protocol, FeedbackRules.MaxAttachments,
    FeedbackRules.MaxOtherBytes, FeedbackRules.MaxTotalBytes)));

app.MapPost("/api/v1/issues", async (HttpContext context, ServerStore store, SubmissionLimiter limiter, CancellationToken token) =>
{
    var clientId = ClientId(context);
    if (clientId is null) return Results.BadRequest("缺少有效的客户端标识。");
    if (!context.Request.HasFormContentType) return Results.BadRequest("反馈请求必须使用 multipart/form-data。");
    var form = await context.Request.ReadFormAsync(token);
    if (!form.TryGetValue("metadata", out var metadata) || metadata.Count != 1) return Results.BadRequest("缺少反馈资料。");
    FeedbackSubmission? submission;
    try { submission = JsonSerializer.Deserialize<FeedbackSubmission>(metadata[0]!, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
    catch (JsonException) { return Results.BadRequest("反馈资料格式无效。"); }
    if (submission is null) return Results.BadRequest("反馈资料格式无效。");
    var idempotency = context.Request.Headers["Idempotency-Key"].ToString();
    if (!string.Equals(idempotency, submission.ClientSubmissionId, StringComparison.Ordinal)) return Results.BadRequest("提交编号不一致。");
    try
    {
        FeedbackRules.ValidateSubmission(submission);
        FeedbackRules.ValidateAttachments(form.Files.Select(file => (Path.GetFileName(file.FileName), file.Length)));
    }
    catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
    var existing = store.GetIssueBySubmission(clientId, submission.ClientSubmissionId);
    if (existing is not null) return Results.Ok(new FeedbackReceipt(existing.SubmissionId, existing.Id, existing.Status, existing.CreatedUtc, existing.UpdatedUtc));
    var limiterKey = $"{context.Connection.RemoteIpAddress}|{clientId}";
    if (!limiter.TryAcquire(limiterKey, DateTimeOffset.UtcNow)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    var client = new FeedbackSubmitter(clientId, submission.UserName);
    var staged = new List<StagedServerAttachment>();
    try
    {
        foreach (var file in form.Files)
        {
            var fileName = Path.GetFileName(file.FileName);
            var id = Guid.NewGuid().ToString("N");
            var temp = Path.Combine(store.TemporaryDirectory, id + ".upload");
            await using (var source = file.OpenReadStream())
            await using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await source.CopyToAsync(destination, token);
            await using var verify = File.OpenRead(temp);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(verify, token)).ToLowerInvariant();
            staged.Add(new StagedServerAttachment(id, fileName, temp, file.Length, hash, FeedbackRules.IsImage(fileName)));
        }
        return Results.Ok(store.SaveIssue(client, submission, staged));
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
    {
        foreach (var file in staged) try { File.Delete(file.TempPath); } catch { }
        return Results.BadRequest(ex.Message);
    }
});

app.MapGet("/api/v1/issues/{submissionId}", (string submissionId, HttpContext context, ServerStore store) =>
{
    var clientId = ClientId(context);
    if (clientId is null) return Results.BadRequest("缺少有效的客户端标识。");
    var issue = store.GetIssueBySubmission(clientId, submissionId);
    return issue is null ? Results.NotFound() : Results.Ok(new FeedbackStatusSnapshot(issue.SubmissionId, issue.Id, issue.Status, issue.UpdatedUtc));
});

app.MapPost("/api/v1/issues/{submissionId}/close", (string submissionId, HttpContext context, ServerStore store) =>
{
    var clientId = ClientId(context);
    if (clientId is null) return Results.BadRequest("缺少有效的客户端标识。");
    var client = new FeedbackSubmitter(clientId, "局域网用户");
    return Try(() => Results.Ok(store.CloseBySubmitter(client, submissionId)));
});

app.MapGet("/admin/api/state", (ServerStore store, GitHubSessionManager github) => Results.Ok(new
{
    server = new { store.ServerId, store.ServerName, options.Version, options.ApiPort, options.DiscoveryPort, options.AdminPort, options.AdminLan },
    github = new { configured = github.IsConfigured, account = github.Account, owner = github.RepositoryOwner,
        repository = github.RepositoryName, lastSync = store.GetSetting("github_last_sync") }
}));

app.MapGet("/admin/api/issues", (ServerStore store) => Results.Ok(new
{
    local = store.GetIssues().Select(issue => new
    {
        source = "local", issue.Id, issue.SubmissionId, issue.Nickname, category = issue.Category.ToString(),
        issue.Title, issue.Body, issue.UserName, issue.AppVersion, issue.OsDescription, issue.OsArchitecture,
        issue.ProcessArchitecture, issue.RejectionReason, status = issue.Status.ToString(), issue.CreatedUtc, issue.UpdatedUtc,
        attachments = issue.Attachments.Select(file => new { file.Id, file.FileName, file.Size, file.IsImage })
    }),
    github = store.GetGitHubIssues().Select(issue => new
    {
        source = "github", id = issue.Number.ToString(), number = issue.Number, issue.Title, issue.Body,
        issue.Author, category = issue.Category?.ToString(), issue.State, issue.StateReason, issue.HtmlUrl,
        issue.CreatedUtc, issue.UpdatedUtc, issue.Labels
    })
}));

app.MapPatch("/admin/api/issues/{id}/status", async (string id, HttpRequest request, ServerStore store) =>
{
    var payload = await request.ReadFromJsonAsync<StatusChange>();
    return payload is null || !Enum.TryParse<LocalIssueStatus>(payload.Status, true, out var status) || !Enum.IsDefined(status)
        ? Results.BadRequest("反馈状态无效。") : Try(() => Results.Ok(store.SetStatus(id, status, payload.Reason)));
});

app.MapGet("/admin/api/attachments/{id}", (string id, ServerStore store) =>
{
    var file = store.GetAttachment(id);
    if (file is null || !File.Exists(file.StoredPath)) return Results.NotFound();
    var contentType = file.IsImage ? ImageContentType(file.FileName) : "application/octet-stream";
    return Results.File(file.StoredPath, contentType, file.FileName, enableRangeProcessing: true);
});

app.MapPost("/admin/api/github/device/start", async (GitHubSessionManager github, CancellationToken token) =>
{
    if (!github.IsConfigured) return Results.BadRequest("尚未配置 GitHub App Client ID。");
    return await TryAsync(async () =>
    {
        var result = await github.StartAsync(token);
        return Results.Ok(new { flowId = result.FlowId, userCode = result.Code.UserCode,
            verificationUri = result.Code.VerificationUri, interval = result.Code.Interval, expiresIn = result.Code.ExpiresIn });
    });
});

app.MapPost("/admin/api/github/device/poll/{flowId}", async (string flowId, GitHubSessionManager github, CancellationToken token) =>
    await TryAsync(async () =>
    {
        var result = await github.PollAsync(flowId, token);
        return Results.Ok(new { complete = result.Complete, account = result.Account });
    }));

app.MapPost("/admin/api/github/bind", async (GitHubBinding payload, GitHubSessionManager github, CancellationToken token) =>
    await TryAsync(async () => Results.Ok(await github.BindRepositoryAsync(payload.Owner, payload.Repository, token))));

app.MapPost("/admin/api/github/sync", async (GitHubSessionManager github, CancellationToken token) =>
    await TryAsync(async () => { await github.SyncAsync(token); return Results.Ok(); }));

app.MapPost("/admin/api/github/logout", (GitHubSessionManager github) => { github.Logout(); return Results.Ok(); });

app.MapPatch("/admin/api/github/issues/{number:int}/state", async (int number, GitHubStateChange payload,
    GitHubSessionManager github, CancellationToken token) =>
    await TryAsync(async () => Results.Ok(await github.SetStateAsync(number, payload.State, payload.StateReason, token))));

app.MapGet("/admin/api/monitor", () => Results.Ok(recovery.Status()));
app.MapFeedbackImport();
app.MapServerUpdates(options, serverStore, args);
app.MapWorkspace();
app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("Code={Code} Version={Version}", "SERVER_READY", options.Version));
// Runtime verification may need a cold disk scan. The update supervisor only waits 45 seconds
// for the workspace and administration listeners. Do not take unrelated services down with Git.
await Task.WhenAny(gitSetup, Task.Delay(TimeSpan.FromSeconds(3)));
try { app.Run(); }
catch (Exception ex) { Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, code = "SERVER_START_OR_RUN_FAILED", error = ex.GetType().Name })); Environment.ExitCode = 3; }

static string? ClientId(HttpContext context)
{
    var value = context.Request.Headers[FeedbackRules.ClientIdHeader].ToString();
    return Guid.TryParse(value, out var id) ? id.ToString("N") : null;
}

static IResult Try(Func<IResult> action)
{
    try { return action(); }
    catch (KeyNotFoundException ex) { return Results.NotFound(ex.Message); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(ex.Message); }
}

static async Task<IResult> TryAsync(Func<Task<IResult>> action)
{
    try { return await action(); }
    catch (KeyNotFoundException ex) { return Results.NotFound(ex.Message); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException) { return Results.BadRequest(ex.Message); }
}

static string ImageContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
{
    ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif",
    ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "application/octet-stream"
};

sealed record StatusChange(string Status, string? Reason);
sealed record GitHubBinding(string Owner, string Repository);
sealed record GitHubStateChange(string State, string? StateReason);

public partial class Program;
