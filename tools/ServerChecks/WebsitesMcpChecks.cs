using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;

internal static partial class Program
{
    private static async Task CheckWebsitesMcp(MainWindow window, MainWindow.ServerTabRow row,
        WorkspaceClient other, WorkspaceSession session, string root, string? sample)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        Require(ReadMcp(await GetCapabilities("网站")).GetProperty("total").GetInt32() == 7 &&
            ReadMcp(await GetCapabilities("网站 部署")).GetProperty("tools")[0].GetProperty("name").GetString() == "resource_manager_deploy_website",
            "website tools discoverable by page and action");
        await RejectMcp(ListWebsites("not-bound"), "server_not_found");
        row.SupportsWebsites = false;
        await RejectMcp(ListWebsites(server), "websites_require_server_0.12.0");
        row.SupportsWebsites = true;
        await RejectMcp(PublishWebsite(server, "仅本机", "http://localhost:1234"), "局域网");
        var otherSite = await other.SaveWebsiteAsync(row.Binding, session, new("外部", "项目", "https://example.org/"), default);
        var link = ReadMcp(await PublishWebsite(server, "测试看板", "http://192.0.2.12:8080/", "原说明")).GetProperty("website");
        var id = link.GetProperty("id").GetString()!;
        Require(link.GetProperty("publisher").GetString() == "" && link.GetProperty("owner").GetString()?.Length > 0 &&
            ReadMcp(await ListWebsites(server, "另一台设备")).GetProperty("total").GetInt32() == 0,
            "registering a link does not claim publication or match its registrant");
        Require(link.GetProperty("canManage").GetBoolean() && link.GetProperty("revision").GetInt32() == 1 &&
            ReadMcp(await ListWebsites(server, "看板")).GetProperty("websites").GetArrayLength() == 1 &&
            !ReadMcp(await ListWebsites(server, "EXAMPLE")).GetProperty("websites")[0].GetProperty("canManage").GetBoolean() &&
            ReadMcp(await ListWebsites(server, offset: 1, limit: 1)).GetProperty("websites").GetArrayLength() == 1,
            "link visibility, ownership, search and pagination without fetching untrusted links");
        await RejectMcp(RemoveWebsite(server, otherSite.Id, 1), "仅创建此条目的设备");
        await RejectMcp(UpdateWebsite(server, id, 1), "请提供");
        await RejectMcp(ReplaceWebsitePackage(server, id, 1, "site.zip"), "不能互相替换");
        var edited = ReadMcp(await UpdateWebsite(server, id, 1, description: "")).GetProperty("website");
        Require(edited.GetProperty("publisher").GetString() == "" && edited.GetProperty("canManage").GetBoolean(),
            "editing a link preserves blank credit and control");
        Require(edited.GetProperty("description").GetString() == "" && edited.GetProperty("name").GetString() == "测试看板" &&
            edited.GetProperty("address").GetString() == "http://192.0.2.12:8080/", "partial edit preserves omitted fields");
        await RejectMcp(RemoveWebsite(server, id, 1), "已被更新");
        await RemoveWebsite(server, id, 2);
        await RejectMcp(CheckWebsite(server, id), "website_not_found");
        await RejectMcp(DeployWebsite(server, "测试站", "relative.zip"), "绝对路径");

        string Package(string text)
        {
            var path = Path.Combine(root, text + ".zip");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using var writer = new StreamWriter(zip.CreateEntry("index.html").Open());
            writer.Write(text);
            return path;
        }

        var hosted = ReadMcp(await DeployWebsite(server, "隔离静态网站", Package("initial"))).GetProperty("website");
        var hostedId = hosted.GetProperty("id").GetString()!;
        var publisher = hosted.GetProperty("publisher").GetString();
        Require(!string.IsNullOrWhiteSpace(publisher) &&
            ReadMcp(await ListWebsites(server, publisher)).GetProperty("websites")[0].GetProperty("id").GetString() == hostedId,
            "hosted publisher is visible and searchable");
        var address = hosted.GetProperty("address").GetString()!;
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Require(await http.GetStringAsync(address) == "initial" && McpId(await CheckWebsite(server, hostedId), "status") == "在线",
            "real HTTP probe and content for the isolated deployment");
        await RejectMcp(UpdateWebsite(server, hostedId, 1, address: "https://example.org/"), "不能互相替换");
        await UpdateWebsite(server, hostedId, 1, name: "更新静态网站");
        var next = Package("next");
        await RejectMcp(ReplaceWebsitePackage(server, hostedId, 1, next), "已被更新");
        var updated = ReadMcp(await ReplaceWebsitePackage(server, hostedId, 2, next)).GetProperty("website");
        Require(updated.GetProperty("address").GetString() == address && updated.GetProperty("revision").GetInt32() == 3 &&
            updated.GetProperty("name").GetString() == "更新静态网站" && await http.GetStringAsync(address) == "next",
            "replacement keeps metadata and same origin with new bytes");
        Require(ReadMcp(await RemoveWebsite(server, hostedId, 3)).GetProperty("removed").GetBoolean() &&
            ReadMcp(await ListWebsites(server)).GetProperty("total").GetInt32() == 1 && !window.Sites.Saving && !window.IsVisible,
            "withdrawal leaves other publisher's site intact and does not show windows");

        // Optional trusted, signed WorkshopSite only. All requests stay on the isolated loopback server.
        if (sample == null) return;
        var zip = Path.GetFullPath(sample);
        var backend = ReadMcp(await DeployWebsite(server, "工作站访问记录", zip)).GetProperty("website");
        var backendId = backend.GetProperty("id").GetString()!;
        var url = new Uri(backend.GetProperty("address").GetString()!);
        Require(url.IsLoopback && backend.GetProperty("backend").GetBoolean() &&
            McpId(await CheckWebsite(server, backendId), "status") == "在线", "signed backend launched from MCP");
        var api = new Uri(url, "api/visits");
        async Task<int> Count() => (await http.GetFromJsonAsync<JsonElement>(api)).GetProperty("visits").GetInt32();
        Require(await Count() == 0 && (await http.GetStringAsync(url)).Contains("工作站访问记录"), "sample starts empty");
        using (var response = await http.PostAsync(api, null))
            Require(response.IsSuccessStatusCode && await Count() == 1, "backend write followed by independent read");
        await RejectMcp(ReplaceWebsitePackage(server, backendId, 1, next), "保持网站类型一致");
        var redeployed = ReadMcp(await ReplaceWebsitePackage(server, backendId, 1, zip)).GetProperty("website");
        Require(redeployed.GetProperty("address").GetString() == url.AbsoluteUri && await Count() == 1,
            "backend replacement keeps original address and data");
        await RemoveWebsite(server, backendId, 2);
    }
}
