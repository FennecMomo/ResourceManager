using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ResourceManager.App;
using ResourceManager.Core;
using ResourceManager.Server;

internal static partial class Program
{
    // Unpack only signed server code into a fresh test installation. All clients use temporary identities.
    private static async Task CheckGitPackage(string root, string archive, string exe, string? prior, Action<MainWindow> keep)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        var directory = Path.Combine(root, "git-server");
        var profile = Path.Combine(directory, "profile");
        var uploads = Path.Combine(directory, "uploads");
        var user = new NodeStore(Path.Combine(root, "reader"));
        var reader = user.GetSettings().Profile.DeviceId;
        using var peer = new WorkspaceClient(user, typeof(MainWindow).Assembly.GetName().Version!.ToString(3));
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        ServerBinding binding;
        LibraryFolder folder;
        LibraryItem resource;
        Website website;
        string reminder;
        string previousVersion;
        var doc = Path.Combine(root, "资料.txt");
        await File.WriteAllTextAsync(doc, "保留原有资料。", ct);
        await using (var initial = await WebsiteReleaseHost.Start(directory, prior ?? archive))
        {
            var info = await peer.InspectAsync(initial.Address, ct);
            previousVersion = info.Version;
            Require(new Uri(initial.Address).IsLoopback && new Uri(initial.AdminAddress).IsLoopback &&
                (Version.Parse(info.Version) >= new Version(0, 13, 0) || !info.Features!.Contains(GitProject.Feature)), "isolated baseline, no live workspace used");
            binding = new ServerBinding(Guid.NewGuid().ToString("N"), info.Name, initial.Address, info.ServerId,
                info.PublicKey, "测试", null, null);
            var session = await peer.JoinAsync(binding, ct);
            user.SaveServerBinding(binding);
            folder = await peer.CreateLibraryFolderAsync(binding, session, new("原有目录"), ct);
            resource = await peer.PublishLibraryAsync(binding, () => session, null, "项目资料", "其他", "", doc, null, ct);
            await peer.SetLibraryReferenceAsync(binding, session, folder.Id, resource.Id, true, ct);
            website = await peer.SaveWebsiteAsync(binding, session, new("示例网站", "原有链接", "https://example.org/guide/"), ct);
            var plan = new NoticePlan("验证提醒", "仅在临时数据库中保存", [reader],
                DateTime.SpecifyKind(DateTime.Now.AddDays(1), DateTimeKind.Unspecified), false, 1);
            using var notice = await http.PostAsJsonAsync(initial.AdminAddress + "/admin/api/notices", plan, ct);
            notice.EnsureSuccessStatusCode();
            reminder = (await notice.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
            Require(website.Publisher == "" && resource.Versions.Length == 1, "seed source, reference, notice and unattributed website");
        }

        if (prior != null)
        {
            var current = Path.Combine(directory, "current");
            var next = Path.Combine(directory, "next");
            var signed = ServerPackage.Extract(archive, next, previousVersion);
            Directory.Move(current, Path.Combine(directory, "previous"));
            Directory.Move(next, current);
            Require(Version.Parse(signed.Version) > Version.Parse(previousVersion), $"verified signed payload {previousVersion} -> {signed.Version}");
        }

        async Task<WorkspaceSession> Reconnect(WebsiteReleaseHost host, string stage)
        {
            if (GitTools.Runtime.Source == "bundled")
            {
                while (true)
                {
                    var state = await http.GetFromJsonAsync<JsonElement>(host.AdminAddress + "/admin/api/updates/storage", ct);
                    if (state.GetProperty("gitRuntime").GetProperty("source").GetString() != "starting") break;
                    await Task.Delay(250, ct);
                }
            }
            var info = await peer.InspectBoundAsync(binding, ct);
            Require(host.Address == binding.Address && info.ServerId == binding.ServerId && info.PublicKey == binding.PublicKey &&
                info.Features!.Contains(GitProject.Feature), stage + " preserved server identity, key, address and Git support");
            if (GitTools.Runtime.Source == "bundled")
            {
                var storage = await http.GetFromJsonAsync<JsonElement>(host.AdminAddress + "/admin/api/updates/storage", ct);
                var runtime = storage.GetProperty("gitRuntime");
                Require(runtime.GetProperty("source").GetString() == "bundled" &&
                    runtime.GetProperty("gitVersion").GetString() == GitTools.Runtime.GitVersion &&
                    runtime.GetProperty("lfsVersion").GetString() == GitTools.Runtime.LfsVersion &&
                    Directory.Exists(Path.Combine(directory, "runtime")) && !Directory.Exists(Path.Combine(profile, "runtime")),
                    stage + " uses installation-local, bundled Git and LFS");
            }
            var session = await peer.JoinAsync(binding, ct);
            var catalog = await peer.LibraryCatalogAsync(binding, session, ct);
            Require(catalog.Items.Single().Id == resource.Id &&
                catalog.Items.Single().Versions.SequenceEqual(resource.Versions) && catalog.Folders.Single().Id == folder.Id &&
                catalog.References.Single().ItemId == resource.Id && catalog.References.Single().FolderId == folder.Id,
                stage + " preserved resource versions and reference");
            var site = (await peer.WebsitesAsync(binding, session, ct)).Single();
            var notices = await http.GetStringAsync(host.AdminAddress + "/admin/api/notices", ct);
            Require(site.Id == website.Id && site.Revision == website.Revision && site.Publisher == "" && site.Owner == reader &&
                notices.Contains(reminder, StringComparison.Ordinal), stage + " preserved original website and notice");
            return session;
        }

        var source = Directory.CreateDirectory(Path.Combine(root, "装配 工程")).FullName;
        var asset = Path.Combine(source, "Assets");
        Directory.CreateDirectory(asset);
        Directory.CreateDirectory(Path.Combine(source, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(source, "Library"));
        var model = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 15);
        var binary = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 17);
        var oid = Convert.ToHexStringLower(SHA256.HashData(model));
        await File.WriteAllBytesAsync(Path.Combine(asset, "底座.FBX"), model, ct);
        await File.WriteAllBytesAsync(Path.Combine(asset, "工艺数据.bin"), binary, ct);
        await File.WriteAllTextAsync(Path.Combine(asset, "底座.FBX.meta"), "guid: 60f6b1835db8462eb2feec8d23a45dd9\n", ct);
        await File.WriteAllTextAsync(Path.Combine(source, "Library", "cache"), "temporary", ct);

        string id, head;
        await using (var updated = await WebsiteReleaseHost.Start(directory, archive, reuseConfig: true))
        {
            var readerSession = await Reconnect(updated, "upgrade");
            var store = new NodeStore();
            store.SaveServerBinding(binding with { Id = Guid.NewGuid().ToString("N") });
            var settings = new SettingsEditorServices(() => false,
                _ => throw new InvalidOperationException("unexpected registry write"), (_, _) => Task.FromResult(true),
                _ => SettingsLeaveChoice.KeepEditing, (message, error) => throw new Exception(message, error));
            var window = new MainWindow(false, settings, desktopIntegration: false);
            keep(window);
            typeof(MainWindow).GetMethod("StartServers", Private)!.Invoke(window, null);
            await Until(() => window.Servers.Count == 1 && window.Servers.Single().Status == "在线");
            var row = window.Servers.Single();
            (id, head) = await PushSignedProject(window, row, exe, root, source, folder.Id, reader, ct);
            Require((await peer.ProjectsAsync(binding, readerSession, ct)).Single().Role(reader) == "read" &&
                    !window.IsVisible, "MCP granted read to the second device without activating a window");
            var repo = Path.Combine(uploads, "git", "repositories", id + ".git");
            var lfs = Path.Combine(uploads, "git", "lfs", id, oid[..2], oid[2..4], oid);
            var pointer = (await GitTools.RunAsync(GitTools.Command(repo, ["show", "HEAD:Assets/底座.FBX"], server: true), ct)).Require();
            Require(pointer.Contains("oid sha256:" + oid) && File.ReadAllBytes(lfs).SequenceEqual(model) &&
                File.Exists(Path.Combine(profile, "workspace.db")) && !Directory.Exists(Path.Combine(profile, "uploads", "git")),
                "Git contains LFS pointer, checked bytes are under install-root uploads, metadata stays under profile");
            await (Task)typeof(MainWindow).GetMethod("StopServersAsync", Private)!.Invoke(window, null)!;
        }

        await using var restarted = await WebsiteReleaseHost.Start(directory, archive, reuseConfig: true);
        var active = await Reconnect(restarted, "restart");
        var retained = (await peer.ProjectsAsync(binding, active, ct)).Single();
        Require(retained.TeamAlias == "共享装配" && retained.TeamDirectory == "实训/装配" &&
            user.PersonalProjects(binding.ServerId).Count == 0, "second device sees shared labels only after restart");
        Require(retained.Id == id && retained.FolderId == folder.Id && retained.Tip?.Id == head &&
            retained.Role(reader) == "read" && !retained.CanPush(reader), "restart preserved project tip, folder and permissions");
        var dest = Path.Combine(root, "新工作目录");
        var workspace = new GitWorkspace(user, peer, binding, active);
        var local = await workspace.CloneAsync(id, dest, ct);
        Require(local.Clean && local.Head == head && File.ReadAllBytes(Path.Combine(dest, "Assets", "底座.FBX")).SequenceEqual(model) &&
            File.ReadAllBytes(Path.Combine(dest, "Assets", "工艺数据.bin")).SequenceEqual(binary) &&
            File.Exists(Path.Combine(dest, "Assets", "底座.FBX.meta")) && !Directory.Exists(Path.Combine(dest, "Library")),
            "post-restart clone verified real LFS, ordinary pack, Unity metadata and ignored cache");
        var target = Directory.CreateDirectory(Path.Combine(root, "普通资源")).FullName;
        var fetched = await peer.FetchLibraryAsync(binding, () => active, resource.Versions[0], target, ct);
        Require(File.ReadAllBytes(fetched).SequenceEqual(File.ReadAllBytes(doc)), "old resource remains downloadable byte for byte");
    }

    private static async Task<(string Id, string Head)> PushSignedProject(MainWindow window, MainWindow.ServerTabRow row,
        string executable, string root, string path, string folderId, string deviceId, CancellationToken ct)
    {
        var exe = Path.GetFullPath(executable);
        var version = FileVersionInfo.GetVersionInfo(exe);
        var expected = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        Require($"{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}" == expected, "packaged MCP version matches test client");
        await using var bridge = new LocalAiBridge(window.HandleAiBridgeAsync);
        var transport = new StdioClientTransport(new()
        {
            Name = "resource-manager-project-test", Command = exe, Arguments = ["--mcp"],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["RESOURCEMANAGER_CLIENT_PID"] = Environment.ProcessId.ToString(),
                ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root, "client-runtime")
            }
        });
        await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: ct);
        async Task<JsonElement> Call(string name, object args)
        {
            var dict = JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            var reply = await mcp.CallToolAsync("resource_manager_" + name, dict, cancellationToken: ct);
            var text = ((TextContentBlock)reply.Content.Single()).Text;
            if (reply.IsError == true) throw new Exception(name + " / " + text);
            return ReadMcp(text);
        }
        var status = await Call("status", new { });
        var serverId = row.Binding.Id;
        var server = (await Call("list_servers", new { })).GetProperty("servers").EnumerateArray().Single();
        Require(status.GetProperty("processId").GetInt32() == Environment.ProcessId &&
                status.GetProperty("version").GetString() == expected && server.GetProperty("id").GetString() == serverId &&
                server.GetProperty("address").GetString() == row.Address && new Uri(row.Address).IsLoopback &&
                server.GetProperty("supportsGitProjects").GetBoolean(), "packaged stdio targets only this isolated client and server");
        var tools = await mcp.ListToolsAsync(cancellationToken: ct);
        var advertised = (await Call("get_capabilities", new { })).GetProperty("tools").EnumerateArray()
            .Select(x => x.GetProperty("name").GetString()).Order().ToArray();
        Require(tools.Select(x => x.Name).Order().SequenceEqual(advertised) &&
            tools.Count(t => t.Name.StartsWith("resource_manager_project_")) == 15, "stdio catalog matches help including all 15 Git tools");
        foreach (var skill in new[] { ClientSkills.Manager, ClientSkills.Library })
        {
            var current = await Call("get_skill", new { name = skill.Name });
            Require(current.GetProperty("sha256").GetString() == skill.Sha256 &&
                current.GetProperty("content").GetString()!.Contains("project_push"), skill.Name + " includes Git instructions");
        }
        var project = (await Call("project_create", new { serverId, name = "装配工程", folderId })).GetProperty("project");
        var projectId = project.GetProperty("id").GetString()!;
        var revision = project.GetProperty("revision").GetInt32();
        var org = (await Call("project_organize", new { serverId, projectId, scope = "team", alias = "共享装配",
            directory = "实训/装配", organizationRevision = 0 })).GetProperty("project");
        Require(org.GetProperty("organizationRevision").GetInt32() == 1 && org.GetProperty("name").GetString() == "装配工程",
            "signed server accepts team organization without rewriting the repository");
        await Call("project_organize", new { serverId, projectId, scope = "personal", alias = "测试个人", directory = "试用/装配" });
        var match = (await Call("project_list", new { serverId, directory = "试用" })).GetProperty("projects")[0];
        Require(match.GetProperty("displayName").GetString() == "测试个人", "packaged MCP prefers the local name");
        await Call("project_set_member", new { serverId, projectId, deviceId, revision, role = "read" });
        await Call("project_attach", new { serverId, projectId, path, initialize = true });
        var local = await Call("project_status", new { serverId, projectId, path });
        var files = local.GetProperty("files").EnumerateArray().Select(x => x.GetProperty("path").GetString()).ToArray();
        Require(files.Length == 5 && !files.Any(x => x!.StartsWith("Library/")), "stdio status includes templates and assets only");
        var expectedBranch = local.GetProperty("branch").GetString()!;
        var first = await Call("project_commit", new { serverId, projectId, path, files, message = "工站首版",
            expectedBranch, expectedHead = local.GetProperty("head").GetString()! });
        var expectedHead = first.GetProperty("head").GetString()!;
        await Call("project_push", new { serverId, projectId, path, expectedHead, expectedBranch });
        var history = await Call("project_history", new { serverId, projectId });
        Require(history.GetProperty("commits")[0].GetProperty("id").GetString() == expectedHead, "packaged stdio pushed branch with matching server history");
        return (projectId, expectedHead);
    }
}
