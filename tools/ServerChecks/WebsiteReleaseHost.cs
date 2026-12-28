using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using ResourceManager.Server;

internal static partial class Program
{
    // Runs only the verified payload installed into this check's private, random working directory.
    private sealed class WebsiteReleaseHost(Process process, string address, string admin) : IWebsiteHost
    {
        public string Address => address;
        private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        private string? identity;

        internal static async Task<WebsiteReleaseHost> Start(string directory, string archive)
        {
            var payload = Path.Combine(directory, "current");
            var manifest = Directory.Exists(payload) ? ServerPackage.VerifyDirectory(payload, true) :
                ServerPackage.Extract(archive, payload, "0.0.0");
            var data = Directory.CreateDirectory(Path.Combine(directory, "profile")).FullName;
            var config = Path.Combine(data, "server.json");
            int Port()
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            int api = Port(), admin = Port();
            while (admin == api) admin = Port();
            File.WriteAllText(config, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["data-dir"] = data, ["server-name"] = "网站测试", ["api-address"] = "127.0.0.1", ["api-port"] = api,
                ["admin-lan"] = false, ["admin-port"] = admin, ["discovery-enabled"] = false, ["upload-dir"] = "./uploads"
            }));
            File.WriteAllText(Path.Combine(directory, "managed-v1"), config);
            var start = new ProcessStartInfo(Path.Combine(payload, "ResourceManager.Server.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = payload,
                ArgumentList = { "--config", config }, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("RM_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(directory, "temp");
            var proc = Process.Start(start)!;
            proc.BeginOutputReadLine();
            proc.ErrorDataReceived += (_, line) => { if (line.Data != null) Console.Error.WriteLine(line.Data); };
            proc.BeginErrorReadLine();
            var instance = new WebsiteReleaseHost(proc, $"http://127.0.0.1:{api}", $"http://127.0.0.1:{admin}");
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                while (true)
                {
                    if (proc.HasExited) throw new InvalidOperationException($"Isolated server exited {proc.ExitCode}");
                    try
                    {
                        var ready = await instance.http.GetFromJsonAsync<JsonElement>(instance.Address + "/health/ready", timeout.Token);
                        instance.identity = ready.GetProperty("serverId").GetString();
                        break;
                    }
                    catch (HttpRequestException) { await Task.Delay(150, timeout.Token); }
                }
                var info = await instance.http.GetFromJsonAsync<JsonElement>(instance.Address + "/", timeout.Token);
                var storage = await instance.http.GetFromJsonAsync<JsonElement>(instance.AdminPath("storage"), timeout.Token);
                Require(info.GetProperty("version").GetString() == manifest.Version &&
                    storage.GetProperty("uploadDirectory").GetString() == Path.Combine(directory, "uploads"),
                    $"verified server {manifest.Version} uses install-relative uploads");
                return instance;
            }
            catch { await instance.DisposeAsync(); throw; }
        }

        private string AdminPath(string path) => admin + "/admin/api/updates/" + path;

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited && identity != null)
                {
                    using var stop = new HttpRequestMessage(HttpMethod.Post, AdminPath("storage/stop-for-move"));
                    stop.Headers.Add("X-ResourceManager-Server", identity);
                    stop.Headers.Add("X-ResourceManager-Pid", process.Id.ToString());
                    stop.Headers.Add("X-ResourceManager-Update", "1");
                    using var response = await http.SendAsync(stop);
                    response.EnsureSuccessStatusCode();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    Require(process.ExitCode == 0, "isolated server exited normally");
                }
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                process.Dispose();
                http.Dispose();
            }
        }
    }
}
