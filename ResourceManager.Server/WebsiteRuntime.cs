using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Yarp.ReverseProxy.Forwarder;

namespace ResourceManager.Server;

// Every hosted website gets its own browser origin. The business API and the admin site
// never serve website HTML. The proxy has one fixed target on loopback, not an input URL.
internal sealed class WebsiteRuntime : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly HttpMessageInvoker transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5), ActivityHeadersPropagator = null
    });
    private PhysicalFileProvider? files;
    private Process? worker;
    private IDisposable? lifetime;
    private volatile bool started;
    public bool Running
    {
        get
        {
            try { return started && worker is not { HasExited: true }; }
            catch (InvalidOperationException) { return false; } // Concurrent replacement already closed the process.
        }
    }

    private WebsiteRuntime(string address, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(address), port));
        builder.Services.AddHttpForwarder();
        app = builder.Build();
    }

    internal static async Task<WebsiteRuntime> StartAsync(string address, int port, string directory, string data, bool backend, CancellationToken token, ServerRecovery? recovery = null)
    {
        var runtime = new WebsiteRuntime(address, port);
        try
        {
            if (recovery != null) runtime.app.Use((HttpContext context, RequestDelegate next) => recovery.ProtectAsync(context, next));
            if (backend) await runtime.StartBackendAsync(directory, data, token);
            else runtime.ServeStatic(directory);
            await runtime.app.StartAsync(token);
            runtime.started = true;
            return runtime;
        }
        catch { await runtime.DisposeAsync(); throw; }
    }

    private void ServeStatic(string directory)
    {
        if (!File.Exists(Path.Combine(directory, "index.html"))) throw new InvalidDataException("缺少网站首页 index.html。");
        files = new PhysicalFileProvider(directory);
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".glb"] = "model/gltf-binary";
        types.Mappings[".gltf"] = "model/gltf+json";
        types.Mappings[".wasm"] = "application/wasm";
        types.Mappings[".mjs"] = "text/javascript";
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = types,
            OnPrepareResponse = ctx =>
            {
                ctx.Context.Response.Headers.XContentTypeOptions = "nosniff";
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            }
        });
    }

    private async Task StartBackendAsync(string directory, string data, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("运行后端网站需要 Windows x64 服务器。");
        var exe = await WebsitePackage.VerifyBackendAsync(directory, token);
        var temp = Directory.CreateDirectory(Path.Combine(data, "temp")).FullName;
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var local = $"http://127.0.0.1:{port}";
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            ArgumentList = { "--urls", local }
        };
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "ProgramData", "ProgramFiles", "SystemDrive" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["PATH"] = Environment.SystemDirectory;
        start.Environment["TEMP"] = start.Environment["TMP"] = temp;
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(temp, "dotnet");
        start.Environment["ASPNETCORE_URLS"] = local;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["RM_SITE_DATA"] = data;

        worker = Process.Start(start) ?? throw new IOException("网站后端启动失败。");
        lifetime = WebsiteJob.Attach(worker);
        using var check = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(2) };
        var timer = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (worker.HasExited) throw new InvalidDataException("网站后端提前退出，请检查启动入口和所需配置。");
            if (timer.Elapsed >= TimeSpan.FromSeconds(30)) throw new InvalidDataException("网站后端未在 30 秒内通过 /health/ready 检查。");
            try
            {
                using var result = await check.GetAsync(local + "/health/ready", HttpCompletionOption.ResponseHeadersRead, token);
                if (result.IsSuccessStatusCode && !worker.HasExited) break;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(250, token);
        }
        var proxy = app.Services.GetRequiredService<IHttpForwarder>();
        app.UseWebSockets();
        app.Run(async context =>
        {
            if (worker.HasExited) { context.Response.StatusCode = 503; return; }
            await proxy.SendAsync(context, local, transport);
        });
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (started)
            {
                started = false;
                await app.StopAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            lifetime?.Dispose();
            if (worker != null)
            {
                try
                {
                    if (lifetime == null && !worker.HasExited) worker.Kill(entireProcessTree: true);
                    await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) when (worker.HasExited) { }
                finally { worker.Dispose(); }
            }
            transport.Dispose();
            files?.Dispose();
            await app.DisposeAsync();
        }
    }
}
