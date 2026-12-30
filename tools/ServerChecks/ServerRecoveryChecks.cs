using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ResourceManager.Core;
using ResourceManager.App;
using ResourceManager.Server;

internal static partial class Program
{
    private static async Task CheckRecoveryAsync(string root, string archive, string? prior)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var dir = Directory.CreateDirectory(Path.Combine(root, "独立服务端")).FullName;
        var exe = Path.Combine(dir, "current", "ResourceManager.Server.exe");
        var recovery = Path.Combine(dir, "recovery");
        var stateFile = Path.Combine(recovery, "status.json");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(4) };
        var node = new NodeStore(Path.Combine(root, "device"));
        using var peer = new WorkspaceClient(node, typeof(MainWindow).Assembly.GetName().Version!.ToString(3));
        await using var host = await WebsiteReleaseHost.Start(dir, prior ?? archive);
        var info = await peer.InspectAsync(host.Address, ct);
        var binding = new ServerBinding(Guid.NewGuid().ToString("N"), info.Name, host.Address, info.ServerId,
            info.PublicKey, "测试", null, null);
        var session = await peer.JoinAsync(binding, ct);
        node.SaveServerBinding(binding);
        var file = Path.Combine(root, "原有文件.txt");
        File.WriteAllText(file, "守护恢复后应能读取");
        var folder = await peer.CreateLibraryFolderAsync(binding, session, new("测试目录"), ct);
        var item = await peer.PublishLibraryAsync(binding, () => session, null, "临时文件", "其他", "", file, null, ct);
        await peer.SetLibraryReferenceAsync(binding, session, folder.Id, item.Id, true, ct);

        GuardState? State() => ManagedInstallation.Read<GuardState>(stateFile);
        Process FixtureProcess(int pid, string path)
        {
            var p = Process.GetProcessById(pid);
            if (!string.Equals(p.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase) ||
                !path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("测试进程不属于隔离安装目录。");
            return p;
        }
        var admin = host.AdminAddress + "/admin/api/";
        async Task CheckStandalone()
        {
            if (Environment.GetEnvironmentVariable("RM_CHECK_LAN_SETUP") is not { Length: > 0 } path) return;
            await Until(() => State()?.State == "healthy");
            using var check = Process.Start(new ProcessStartInfo(Path.GetFullPath(path))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "--check", new Uri(admin).Port.ToString() }
            })!;
            var stdout = check.StandardOutput.ReadToEndAsync(ct);
            var stderr = check.StandardError.ReadToEndAsync(ct);
            await check.WaitForExitAsync(ct);
            Require(check.ExitCode == 0 && (await stdout).Trim() == "ResourceManager.LanRepair." + info.ServerId,
                "standalone helper recognizes isolated service " + await stderr);
        }
        try
        {
            if (prior != null)
            {
                await CheckStandalone();
                using var upgrade = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
                    { Timeout = TimeSpan.FromSeconds(70) };
                upgrade.DefaultRequestHeaders.Add("X-ResourceManager-Update", "1");
                using var package = new StreamContent(File.OpenRead(archive));
                package.Headers.ContentType = new("application/zip");
                using var prepared = await upgrade.PostAsync(admin + "updates/prepare", package, ct);
                prepared.EnsureSuccessStatusCode();
                var pending = await prepared.Content.ReadFromJsonAsync<JsonElement>(ct);
                var expected = pending.GetProperty("version").GetString()!;
                Require(Version.Parse(expected) > Version.Parse(info.Version), $"signed online update from {info.Version} to {expected}");
                using var applied = await upgrade.PostAsync(admin + "updates/apply/" + pending.GetProperty("id").GetString(), null, ct);
                applied.EnsureSuccessStatusCode();
                var path = Path.Combine(dir, "updates", "status.json");
                while (true)
                {
                    await Task.Delay(300, ct);
                    if (!File.Exists(path)) continue;
                    var update = JsonSerializer.Deserialize<UpdateStatus>(File.ReadAllText(path))!;
                    if (update.State == "restarting") continue;
                    Require(update.State == "success" && update.To == expected, "update supervisor completed without interference");
                    break;
                }
                Require((await peer.InspectBoundAsync(binding, ct)).Version == expected, "upgraded service keeps server identity and key");
                session = await peer.JoinAsync(binding, ct);
                var existing = await peer.LibraryCatalogAsync(binding, session, ct);
                Require(existing.Items.Single().Id == item.Id && existing.References.Single().FolderId == folder.Id,
                    "online update preserves existing resource and folder link");
            }
            var upgraded = await peer.InspectBoundAsync(binding, ct);
            await CheckStandalone();
            if (Version.Parse(upgraded.Version) >= new Version(0, 14, 3))
            {
                var library = await http.GetFromJsonAsync<JsonElement>(admin + "library", ct);
                Require(library.GetProperty("serverId").GetString() == info.ServerId &&
                    library.GetProperty("items")[0].GetProperty("id").GetString() == item.Id, "direct library admin");
                var page = await http.GetStringAsync(host.AdminAddress + "/admin/library.html", ct);
                Require(page.Contains("id=\"results\"") && !page.Contains("管理密钥"), "direct library page");
            }
            if (Version.Parse(upgraded.Version) >= new Version(0, 14, 2))
            {
                Require(upgraded.Features?.Contains(LibraryItem.SoftwareCategoriesFeature) == true,
                    "signed service announces software and plugin support");
                var changed = await peer.EditLibraryAsync(binding, session, item.Id,
                    new(item.Name, LibraryItem.Software, item.Description, item.Revision), ct);
                Require(changed.Category == LibraryItem.Software && changed.Versions.SequenceEqual(item.Versions),
                    "old item can become software without replacing stored bytes");
                var plugin = await peer.EditLibraryAsync(binding, session, item.Id,
                    new(item.Name, LibraryItem.Plugin, item.Description, changed.Revision), ct);
                Require(plugin.Id == item.Id && plugin.Category == LibraryItem.Plugin && plugin.Versions.SequenceEqual(item.Versions),
                    "plugin retains exact original identity and version history");
                item = plugin;
            }
            await Until(() => State()?.State == "healthy");
            var state = State()!;
            Require(state.ServerId == info.ServerId && state.RecentRestarts == 0, "guard checks original server identity");
            using var guard = FixtureProcess(state.WatchdogPid, Path.Combine(recovery, "ResourceManager.Guard.exe"));
            // Exercise only the read-only configuration check. Do not install a service or touch machine policy.
            var checkDir = Path.Combine(root, "install-tools");
            System.IO.Compression.ZipFile.ExtractToDirectory(archive, checkDir);
            var verify = new ProcessStartInfo("pwsh.exe")
            {
                WorkingDirectory = checkDir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-File", Path.Combine(checkDir, "Install-Server.ps1"),
                    "-CheckLanRepair", "-WebsiteAdminPort", new Uri(host.AdminAddress).Port.ToString() }
            };
            using (var check = Process.Start(verify)!)
            {
                var stdout = check.StandardOutput.ReadToEndAsync(ct);
                var stderr = check.StandardError.ReadToEndAsync(ct);
                await check.WaitForExitAsync(ct);
                Require(check.ExitCode == 0 && (await stdout).Contains(info.ServerId),
                    "signed installer recognized monitor without enabling a service " + await stderr);
            }
            using var parent = FixtureProcess(state.ServerPid, exe);
            Require(parent.Id != guard.Id && new Uri(host.Address).IsLoopback, "independent guardian for loopback test installation");
            var status = await http.GetFromJsonAsync<JsonElement>(admin + "monitor", ct);
            Require(status.GetProperty("guard").GetProperty("watchdogPid").GetInt32() == guard.Id, "admin status matches guardian");
            parent.Kill();
            await parent.WaitForExitAsync(ct);
            await Until(() => State() is { State: "healthy", RecentRestarts: 1 } next && next.ServerPid != state.ServerPid);
            var current = State()!;
            using var replacement = FixtureProcess(current.ServerPid, exe);
            Require(current.WatchdogPid == guard.Id && !guard.HasExited, "crash recovered exactly once under the same guardian");
            Require((await peer.InspectBoundAsync(binding, ct)).ServerId == info.ServerId,
                "same API, server identity and key after crash");
            session = await peer.JoinAsync(binding, ct);
            var catalog = await peer.LibraryCatalogAsync(binding, session, ct);
            Require(catalog.Items.Single().Id == item.Id && catalog.Items.Single().Category == item.Category &&
                catalog.References.Single().FolderId == folder.Id,
                "original library item and reference preserved");
            var target = Directory.CreateDirectory(Path.Combine(root, "download")).FullName;
            var job = node.CreateLibraryDownload(binding, item, item.Versions[0], target);
            var copy = await peer.RunLibraryDownloadAsync(binding, () => session, job.Id, null, ct);
            Require(File.ReadAllBytes(copy.TargetPath).SequenceEqual(File.ReadAllBytes(file)), "verified original bytes after restart");
            await Until(() => File.ReadAllText(Path.Combine(dir, "profile", "server.pid")).Trim() == replacement.Id.ToString());
            using var stop = new HttpRequestMessage(HttpMethod.Post, admin + "updates/storage/stop-for-move");
            stop.Headers.Add("X-ResourceManager-Server", info.ServerId);
            stop.Headers.Add("X-ResourceManager-Pid", replacement.Id.ToString());
            stop.Headers.Add("X-ResourceManager-Update", "1");
            using var response = await http.SendAsync(stop, ct);
            response.EnsureSuccessStatusCode();
            await replacement.WaitForExitAsync(ct);
            await guard.WaitForExitAsync(ct);
            Require(State()?.State == "stopped" && State()?.RecentRestarts == 1, "planned stop does not restart a second time");
        }
        finally
        {
            if (Directory.Exists(recovery)) File.WriteAllText(Path.Combine(recovery, "paused"), "");
            foreach (var p in Process.GetProcessesByName("ResourceManager.Server")
                .Concat(Process.GetProcessesByName("ResourceManager.Guard")))
            {
                using (p)
                {
                    if (p.HasExited) continue;
                    string? name;
                    try { name = p.MainModule?.FileName; } catch { continue; }
                    if (name == null || !name.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!p.WaitForExit(2000)) { p.Kill(); await p.WaitForExitAsync(); }
                }
            }
        }
    }
}
