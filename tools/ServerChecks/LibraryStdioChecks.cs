using System.IO;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ResourceManager.App;

internal static partial class Program
{
    private static async Task CheckLibraryStdio(MainWindow window, MainWindow.ServerTabRow row, string source)
    {
        await using var pipe = new ResourceManager.Core.LocalAiBridge(window.HandleAiBridgeAsync);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var exe = Environment.GetEnvironmentVariable("RESOURCEMANAGER_TEST_MCP_EXE") ?? Path.Combine(AppContext.BaseDirectory, "ResourceManager.exe");
        var transport = new StdioClientTransport(new()
        {
            Name = "resource-manager-test",
            Command = exe, Arguments = ["--mcp"],
            EnvironmentVariables = new Dictionary<string, string?> { ["RESOURCEMANAGER_CLIENT_PID"] = Environment.ProcessId.ToString() }
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);
        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        Require(tools.Count(t => t.Name.StartsWith("resource_manager_library_")) == 26 &&
            tools.Count(t => t.Name.StartsWith("resource_manager_project_")) == 14, "stdio exposes resource and Git tools separately");
        async Task<JsonElement> Call(string name, object args)
        {
            var values = JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            var response = await client.CallToolAsync("resource_manager_" + name, values, cancellationToken: deadline.Token);
            var text = ((TextContentBlock)response.Content.Single()).Text;
            if (response.IsError == true) throw new Exception(text);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        // Never send a write until both endpoints are proved to be the isolated test processes.
        var self = await Call("status", new { });
        var serverId = row.Binding.Id;
        var servers = (await Call("list_servers", new { })).GetProperty("servers");
        Require(self.GetProperty("processId").GetInt32() == Environment.ProcessId &&
            servers.EnumerateArray().Any(s => s.GetProperty("id").GetString() == serverId &&
                s.GetProperty("address").GetString() == row.Address && new Uri(row.Address).IsLoopback),
            "MCP process bound exclusively to isolated desktop and loopback server");
        var capabilities = await Call("get_capabilities", new { });
        var advertised = capabilities.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Require(tools.Select(t => t.Name).Order().SequenceEqual(advertised.Order()) &&
            !capabilities.GetProperty("serverAdmin").GetBoolean() &&
            !tools.Any(t => t.Name.StartsWith("resource_manager_admin_")),
            $"all {tools.Count} actual stdio tools match the client's capability list, no server administration");
        var group = (await Call("create_group", new { name = "隔离测试组" })).GetProperty("groupId").GetString()!;
        var permission = await Call("get_publication_permissions", new { kind = "group", id = group });
        Require(permission.GetProperty("subtree").GetProperty("resources").GetArrayLength() == 0 &&
            (await Call("delete_group", new { groupId = group, revokePublications = false })).GetProperty("deleted").GetBoolean(),
            "typed group creation, permission inspection and removal");
        var sessions = window.Servers.ToDictionary(s => s.Binding.Id, s => s.Session);
        var settings = await Call("update_settings", new { nickname = "隔离设备" });
        Require(settings.GetProperty("pendingProfileServers").GetArrayLength() == 0 &&
            window.Servers.All(s => s.Status == "在线" && s.Session != null && s.Session != sessions[s.Binding.Id] &&
            s.Binding.Cached!.Members.Any(m => m.Profile.DeviceId == settings.GetProperty("deviceId").GetString() &&
                m.Profile.Nickname == "隔离设备")), "nickname change settles both sessions before subsequent writes");
        sessions = window.Servers.ToDictionary(s => s.Binding.Id, s => s.Session);
        await Call("update_settings", new { closeToTray = !settings.GetProperty("closeToTray").GetBoolean() });
        Require(window.Servers.All(s => s.Session == sessions[s.Binding.Id] && s.Status == "在线"),
            "unrelated preferences do not interrupt healthy sessions");
        var draft = await Call("get_feedback_draft", new { });
        var saved = await Call("save_feedback_draft", new { draftVersion = draft.GetProperty("draftVersion").GetString(), title = "测试草稿" });
        Require(settings.GetProperty("nickname").GetString() == "隔离设备" && saved.GetProperty("title").GetString() == "测试草稿" &&
            (await Call("list_feedback", new { })).GetProperty("total").GetInt32() == 0,
            "partial optional settings and draft changes through stdio with no submission");
        Require((await Call("list_server_directory", new { })).GetProperty("servers").GetArrayLength() == 2 &&
            (await Call("get_ai_settings", new { })).GetProperty("scopes").GetArrayLength() == 0 &&
            (await Call("list_resource_reminders", new { })).GetProperty("reminders").GetArrayLength() == 0,
            "other client tool groups reachable through the same stdio transport");
        var cover = Path.ChangeExtension(source, ".png");
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(source)!, "portable-skill")).FullName;
        File.WriteAllText(Path.Combine(directory, "SKILL.md"), "# Portable");
        await Call("library_publish", new { serverId, name = "独立示例", category = "Skill", path = directory });
        var filtered = await Call("library_search", new { serverId, category = "代码模块" });
        Require(filtered.GetProperty("total").GetInt32() == 0 &&
            (await Call("library_search", new { serverId, category = "Skill" })).GetProperty("total").GetInt32() == 1,
            "packaged MCP exposes the exact category filter and accepts native Skill folders");
        File.WriteAllBytes(cover, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        var publish = await Call("library_publish", new { serverId, name = "示例模块", category = "代码模块", path = source,
            tags = new[] { "代码", "SDK" }, coverPath = cover });
        var itemId = publish.GetProperty("item").GetProperty("id").GetString()!;
        var revision = publish.GetProperty("item").GetProperty("revision").GetInt32();
        var picture = await client.CallToolAsync("resource_manager_library_get_cover",
            new Dictionary<string, object?> { ["serverId"] = serverId, ["itemId"] = itemId }, cancellationToken: deadline.Token);
        Require(picture.Content.Single() is ImageContentBlock { MimeType: "image/png" } image && image.DecodedData.Length > 8,
            "stdio receives binary PNG as a native image content block");
        var edit = (await Call("library_edit", new { serverId, itemId, revision, name = "新名称" })).GetProperty("item");
        Require(edit.GetProperty("name").GetString() == "新名称" && edit.GetProperty("tags").GetArrayLength() == 2,
            "omitted edit fields survive MCP parameter binding");
        var conflict = await client.CallToolAsync("resource_manager_library_edit", new Dictionary<string, object?>
        {
            ["serverId"] = serverId, ["itemId"] = itemId, ["revision"] = revision, ["name"] = "冲突"
        }, cancellationToken: deadline.Token);
        Require(conflict.IsError == true && ((TextContentBlock)conflict.Content.First()).Text.Contains("资料已更改"),
            "agent receives a useful conflict error over stdio");
        var targetDirectory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(source)!, "downloads")).FullName;
        var fetch = await Call("library_fetch", new { serverId, itemId, targetDirectory });
        var commit = await Call("library_commit", new { serverId, itemId, baseVersion = 1, path = source, note = "第二版" });
        var updates = (await Call("library_check_updates", new { serverId })).GetProperty("updates");
        Require(File.Exists(fetch.GetProperty("path").GetString()) && commit.GetProperty("currentVersion").GetInt32() == 2 &&
            updates.GetArrayLength() == 1 && updates[0].GetProperty("latestVersion").GetInt32() == 2 && !window.IsVisible,
            "real Agent transport publishes, edits, downloads, commits and checks for updates without activation");
        var current = await Call("library_get", new { serverId, itemId });
        revision = current.GetProperty("item").GetProperty("revision").GetInt32();
        Require(current.GetProperty("canDelete").GetBoolean(), "publisher can delete an unreferenced original");
        var trashed = await Call("library_delete", new { serverId, itemId, revision, baseVersion = 2 });
        var listing = (await Call("library_list_trash", new { serverId })).GetProperty("items")[0];
        revision = listing.GetProperty("revision").GetInt32();
        var restored = await Call("library_restore", new { serverId, itemId, revision, baseVersion = 2 });
        Require(trashed.GetProperty("trashed").GetBoolean() && listing.GetProperty("itemId").GetString() == itemId &&
            restored.GetProperty("item").GetProperty("versions").GetArrayLength() == 2, "trash and restore both versions");
        revision = restored.GetProperty("item").GetProperty("revision").GetInt32();
        trashed = await Call("library_delete", new { serverId, itemId, revision, baseVersion = 2 });
        revision = trashed.GetProperty("revision").GetInt32();
        Require((await Call("library_purge", new { serverId, itemId, revision, baseVersion = 2 })).GetProperty("purged").GetBoolean() &&
            (await Call("library_list_trash", new { serverId })).GetProperty("total").GetInt32() == 0 &&
            File.Exists(source) && File.Exists(fetch.GetProperty("path").GetString()), "permanent purge preserves independent local originals and downloads");
    }
}
