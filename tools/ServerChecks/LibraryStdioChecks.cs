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
        Require(tools.Count(t => t.Name.StartsWith("resource_manager_library_")) == 14, "stdio exposes 14 resource library tools");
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
        var fetch = await Call("library_fetch", new { serverId, itemId });
        var commit = await Call("library_commit", new { serverId, itemId, baseVersion = 1, path = source, note = "第二版" });
        var updates = (await Call("library_check_updates", new { serverId })).GetProperty("updates");
        Require(File.Exists(fetch.GetProperty("path").GetString()) && commit.GetProperty("currentVersion").GetInt32() == 2 &&
            updates.GetArrayLength() == 1 && updates[0].GetProperty("latestVersion").GetInt32() == 2 && !window.IsVisible,
            "real Agent transport publishes, edits, downloads, commits and checks for updates without activation");
    }
}
