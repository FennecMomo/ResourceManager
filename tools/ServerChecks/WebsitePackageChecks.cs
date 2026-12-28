using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ResourceManager.Core;

internal static partial class Program
{
    private interface IWebsiteHost : IAsyncDisposable { string Address { get; } }

    // Run only with the trusted, signed WorkshopSite sample built for this check.
    private static async Task CheckWebsitePackage(string root, string package, string? release)
    {
        using var client = new WorkspaceClient(new NodeStore(), "1.16.0");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var directory = Path.Combine(root, "site-host");
        async Task<IWebsiteHost> Start() => release == null ? await Host.Start(directory) : await WebsiteReleaseHost.Start(directory, release);
        async Task<(ServerBinding Binding, WorkspaceSession Session)> Connect(string address)
        {
            var info = await client.InspectAsync(address);
            var row = new ServerBinding(Guid.NewGuid().ToString("N"), info.Name, address, info.ServerId, info.PublicKey, "测试", null, null);
            return (row, await client.JoinAsync(row));
        }
        async Task<int> Count(Uri link) =>
            (await http.GetFromJsonAsync<JsonElement>(new Uri(link,"api/visits"))).GetProperty("visits").GetInt32();

        var draft = new WebsiteDraft("工作站", "隔离网站部署");
        Uri url;
        Website first;
        await using (var host = await Start())
        {
            var (b,s) = await Connect(host.Address);
            first = await client.DeployWebsiteAsync(b, s, draft, package, default);
            url = first.Link(host.Address);
            Require(first.Backend && first.Running && first.Port >= Website.FirstPort && first.Revision == 1, "signed backend started");
            Require((await http.GetStringAsync(url)).Contains("工作站访问记录") && await Count(url) == 0, "root and backend GET served");
            using var action = await http.PostAsync(new Uri(url, "api/visits"), null);
            Require(action.IsSuccessStatusCode && await Count(url) == 1, "backend POST changes persistent data");
            Require(await first.ProbeAsync(host.Address, default) == "在线", "client sees live host");
            var page = Path.Combine(root, "static.zip");
            using (var archive = ZipFile.Open(page, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("index.html").Open()))
                writer.Write("second site");
            var another = await client.DeployWebsiteAsync(b, s, new WebsiteDraft("公告", "静态网站"), page, default);
            Require(!another.Backend && another.Running && another.Port != first.Port &&
                another.Port is >= Website.FirstPort and <= Website.LastPort && first.Port <= Website.LastPort,
                "two separate listeners use the same website port range");
            Require(await another.ProbeAsync(host.Address, default) == "在线" &&
                await http.GetStringAsync(another.Link(host.Address)) == "second site" && await Count(url) == 1,
                "second site and first backend accessible together");
            Require(await client.RemoveWebsiteAsync(b, s, another, default) && await Count(url) == 1,
                "removing the second site keeps the first backend online");

            var altered = Path.Combine(root, "invalid.zip");
            File.Copy(package, altered);
            using (var zip = ZipFile.Open(altered, ZipArchiveMode.Update))
            {
                zip.GetEntry("WorkshopSite.exe")!.Delete();
                using var write = new StreamWriter(zip.CreateEntry("WorkshopSite.exe").Open());
                write.Write("invalid");
            }
            var edit = draft with { Id = first.Id, Revision = first.Revision };
            try
            {
                await client.DeployWebsiteAsync(b, s, edit, altered, default);
                throw new Exception("Unexpected acceptance of damaged package");
            }
            catch (WorkspaceException ex)
            {
                Require(ex.Code == HttpStatusCode.BadRequest && ex.Message.Contains("清单"), "damaged release rejected before switch");
            }
            Require(await Count(url) == 1 && (await client.WebsitesAsync(b,s,default)).Single() == first, "existing site still active");
            var second = await client.DeployWebsiteAsync(b, s, edit, package, default);
            Require(second.Port == first.Port && second.Revision == 2 && await Count(url) == 1, "replacement preserves address and data");
        }
        Require(await first.ProbeAsync(url.AbsoluteUri, default) == "无法连接", "host shutdown stopped listener");
        await using var restarted = await Start();
        var (binding,session) = await Connect(restarted.Address);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Website current;
        while (!(current = (await client.WebsitesAsync(binding,session,timeout.Token)).Single()).Running)
            await Task.Delay(100, timeout.Token);
        Require(current.Link(binding.Address) == url && await Count(url) == 1, "service restart rechecks signed application and keeps site data");
        Require(await client.RemoveWebsiteAsync(binding, session, current, default) &&
            await current.ProbeAsync(binding.Address, default) == "无法连接", "removal stops backend");
        Require(File.Exists(Path.Combine(directory,"uploads","websites",current.Id,"data","visits.txt")), "unpublishing preserves data");
    }
}
