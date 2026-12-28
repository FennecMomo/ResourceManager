using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResourceManager.Core;

namespace ResourceManager.Tests;

public sealed partial class WorkspaceTests
{
    [Theory]
    [InlineData("file:///C:/notes.txt")]
    [InlineData("javascript:void(0)")]
    [InlineData("http://localhost:8080")]
    [InlineData("http://127.0.0.1")]
    [InlineData("https://user:secret@example.org")]
    public void WebsiteAddressesAreSharedWebLinksOnly(string address) =>
        Assert.Throws<ArgumentException>(() => Website.Parse(address));

    [Fact]
    public async Task WebsiteLinksEnforceOwnershipAndOptimisticConcurrency()
    {
        using var space = new Space();
        await using var server = await Host.Start(space.Path("server"));
        using var a = new WorkspaceClient(new NodeStore(space.Path("a")), "1.16.0");
        using var b = new WorkspaceClient(new NodeStore(space.Path("b")), "1.16.0");
        var binding = await Bind(a, server.Address);
        var first = await a.JoinAsync(binding);
        var other = await b.JoinAsync(binding);
        Assert.Contains(Website.Feature, (await a.InspectAsync(server.Address)).Features!);
        var draft = new WebsiteDraft("  工位  ", "说明", "http://192.168.0.6:9090/example/#start");
        var site = await a.SaveWebsiteAsync(binding, first, draft, default);
        Assert.Equal("工位", site.Name);
        Assert.Equal("", site.Publisher);
        Assert.False(string.IsNullOrWhiteSpace(site.Owner));
        Assert.Equal(draft.Address, site.Link(server.Address).AbsoluteUri);
        Assert.Equal(site, Assert.Single(await b.WebsitesAsync(binding, other, default)));
        var edit = draft with { Id = site.Id, Revision = 1, Name = "新工位" };
        Assert.Equal(HttpStatusCode.Forbidden,(await Assert.ThrowsAsync<WorkspaceException>(() =>
            b.SaveWebsiteAsync(binding, other, edit, default))).Code);
        await Assert.ThrowsAsync<WorkspaceException>(() => b.RemoveWebsiteAsync(binding, other, site, default));
        var updated = await a.SaveWebsiteAsync(binding, first, edit, default);
        Assert.Equal(2, updated.Revision);
        Assert.Equal("", updated.Publisher);
        Assert.Equal(site.Owner, updated.Owner);
        await Assert.ThrowsAsync<WorkspaceException>(() => a.RemoveWebsiteAsync(binding, first, site, default));
        Assert.True(await a.RemoveWebsiteAsync(binding, first, updated, default));
        Assert.Empty(await a.WebsitesAsync(binding, first, default));
    }

    [Fact]
    public async Task WebsiteUpgradeClearsLegacyLinkCreditAndKeepsTheOriginalOwner()
    {
        using var space = new Space();
        using var publisher = new WorkspaceClient(new NodeStore(space.Path("author")), "1.16.0");
        var path = space.Path("service");
        Website first;
        await using (var app = await Host.Start(path))
        {
            var server = await Bind(publisher, app.Address);
            var session = await publisher.JoinAsync(server);
            var link = new WebsiteDraft("工位日报", "当日统计", "https://example.org/line/1?mode=today#done");
            first = await publisher.SaveWebsiteAsync(server, session, link, default);
            var duplicate = await Assert.ThrowsAsync<WorkspaceException>(() =>
                publisher.SaveWebsiteAsync(server, session, link, default));
            Assert.Contains("同名", duplicate.Message);
        }
        // Simulate the stored row and the response returned by a 0.12.0 server.
        using var db = new SqliteConnection($"Data Source={Path.Combine(path, "workspace.db")};Pooling=False");
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE websites SET json=json_set(json,'$.site.publisher','登记设备')";
        Assert.Equal(1, sql.ExecuteNonQuery());
        sql.CommandText = "SELECT json_extract(json,'$.site') FROM websites";
        var legacy = Assert.IsType<string>(sql.ExecuteScalar());
        using var payload = JsonDocument.Parse(legacy);
        Assert.Equal("登记设备", payload.RootElement.GetProperty("publisher").GetString());
        var decoded = JsonSerializer.Deserialize<Website>(legacy, WorkspaceProtocol.Json);
        Assert.Equal(first, decoded);
        Assert.Equal("", JsonSerializer.SerializeToElement(decoded, WorkspaceProtocol.Json).GetProperty("publisher").GetString());
        await using var restarted = await Host.Start(path);
        sql.CommandText = "SELECT json_extract(json,'$.site.publisher') FROM websites";
        Assert.Equal("", sql.ExecuteScalar());
        var binding = await Bind(publisher, restarted.Address);
        var owner = await publisher.JoinAsync(binding);
        Assert.Equal(first, Assert.Single(await publisher.WebsitesAsync(binding, owner, default)));
        Assert.True(await publisher.RemoveWebsiteAsync(binding, owner, first, default));
        Assert.False(Directory.Exists(Path.Combine(path, "uploads", "websites")));
    }

    private static string SiteZip(Space space, params (string path, string value)[] files)
    {
        var name = space.Path(Guid.NewGuid() + ".zip");
        using var zip = ZipFile.Open(name, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(file.path).Open());
            writer.Write(file.value);
        }
        return name;
    }

    [Fact]
    public async Task WebsiteStaticHostingChecksArchivesRestoresAfterFailureAndSurvivesRestart()
    {
        using var space = new Space();
        var path = space.Path("server");
        using var user = new WorkspaceClient(new NodeStore(space.Path("a")), "1.16.0");
        Website saved;
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await using (var server = await Host.Start(path))
        {
            var binding = await Bind(user, server.Address);
            var session = await user.JoinAsync(binding);
            var draft = new WebsiteDraft("展示站", "静态");
            Task<Website> Upload(WebsiteDraft spec, string file) => user.DeployWebsiteAsync(binding, session, spec, file, default);
            foreach (var bad in new[] { SiteZip(space, ("readme.txt","no index")),
                         SiteZip(space, ("index.html","ok"),("../escape","invalid")),
                         SiteZip(space, ("index.html","ok"),("INDEX.HTML","conflict")),
                         SiteZip(space, ("index.html","ok"),("bad.exe","invalid")),
                         SiteZip(space, ("website.json","{}"),("website.sig","invalid")) })
                Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<WorkspaceException>(() => Upload(draft, bad))).Code);
            Assert.Empty(await user.WebsitesAsync(binding, session, default));
            Assert.False(Directory.Exists(Path.Combine(path, "uploads", "websites")));
            var first = await Upload(draft, SiteZip(space, ("index.html","original"),("子目录/icon.svg","svg")));
            Assert.False(string.IsNullOrWhiteSpace(first.Publisher));
            var url = first.Link(binding.Address);
            Assert.Equal("在线", await first.ProbeAsync(binding.Address, default));
            Assert.Equal("original", await http.GetStringAsync(url));
            Assert.Equal("svg", await http.GetStringAsync(new Uri(url, "子目录/icon.svg")));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(new Uri(url, "/admin/"))).StatusCode);
            var edit = draft with { Id = first.Id, Revision = first.Revision };
            var replacement = SiteZip(space, ("index.html", "replacement"));
            // Fail only the metadata commit after the new listener has started.
            using (var db = new SqliteConnection($"Data Source={Path.Combine(path,"workspace.db")};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER refuse BEFORE INSERT ON websites BEGIN SELECT RAISE(ABORT, 'fixture'); END";
                cmd.ExecuteNonQuery();
                await Assert.ThrowsAsync<WorkspaceException>(() => Upload(edit, replacement));
                Assert.Equal("original", await http.GetStringAsync(url));
                Assert.Equal(first, Assert.Single(await user.WebsitesAsync(binding, session, default)));
                cmd.CommandText = "DROP TRIGGER refuse";
                cmd.ExecuteNonQuery();
            }
            saved = await Upload(edit, replacement);
            Assert.Equal(first.Port, saved.Port);
            Assert.Equal(first.Publisher, saved.Publisher);
            Assert.Equal("replacement", await http.GetStringAsync(url));
            await Assert.ThrowsAsync<WorkspaceException>(() => Upload(edit, replacement));
        }
        await using var reopened = await Host.Start(path);
        var next = await Bind(user, reopened.Address);
        var s = await user.JoinAsync(next);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!Assert.Single(await user.WebsitesAsync(next, s, wait.Token)).Running) await Task.Delay(50, wait.Token);
        Assert.Equal(saved, Assert.Single(await user.WebsitesAsync(next, s, wait.Token)));
        Assert.Equal("replacement", await http.GetStringAsync(saved.Link(next.Address)));
        Assert.True(await user.RemoveWebsiteAsync(next, s, saved, default));
        Assert.Equal("无法连接", await saved.ProbeAsync(next.Address, default));
        Assert.False(Directory.Exists(Path.Combine(path, "uploads", "websites")));
    }
}
