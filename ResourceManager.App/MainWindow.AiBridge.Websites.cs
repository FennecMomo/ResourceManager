using System.IO;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private async Task<AiBridgeResponse> WebsiteActionAsync(string command, JsonElement args, CancellationToken token)
    {
        var row = RequiredServer(args);
        if (row.Status != "在线" || row.Session is not { } session || workspaceClient is not { } client)
            return new(false, "server_offline");
        if (!row.SupportsWebsites) return new(false, "websites_require_server_0.12.0");
        var binding = row.Binding;
        var device = store.DeviceId;
        object Info(Website site) => new
        {
            site.Id, site.Name, site.Description, site.Kind, site.Owner, site.Publisher, site.Revision, site.Updated,
            address = site.Link(binding.Address).AbsoluteUri, hosted = site.Address == null, site.Backend,
            running = site.Address == null ? (bool?)site.Running : null, canManage = site.Owner == device
        };
        if (command == "list_websites")
        {
            var query = Optional(args, "query", 200) ?? "";
            var start = Offset(args);
            var limit = Limit(args, 20);
            var sites = await client.WebsitesAsync(binding, session, token);
            var search = new ChineseSearch(query);
            if (search.Alternate != null) await ChineseSearch.PrepareAsync().WaitAsync(token);
            var matches = sites.Where(s => s.Id.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                WebsitesView.Matches(s, s.Link(binding.Address), search)).ToArray();
            return new(true, Data: new { serverId = binding.Id, total = matches.Length,
                websites = matches.Skip(start).Take(limit).Select(Info).ToArray() });
        }

        async Task<Website> Find()
        {
            var id = Required(args, "websiteId", 32);
            return (await client.WebsitesAsync(binding, session, token)).SingleOrDefault(s => s.Id == id)
                ?? throw new InvalidOperationException("website_not_found");
        }
        if (command == "check_website")
        {
            var site = await Find();
            var status = await site.ProbeAsync(binding.Address, token);
            return new(true, Data: new { serverId = binding.Id, website = Info(site), status });
        }
        if (changingServer || editingServer || Sites.Saving || Sites.Editing(row))
            return new(false, "website_busy_or_unsaved");
        Sites.BridgeWriter = row;
        try
        {
            Website? previous = null;
            if (command is "remove_website" or "update_website" or "replace_website_package")
            {
                var revision = RequiredInt(args, "revision", 1, int.MaxValue);
                previous = await Find();
                if (previous.Owner != device) return new(false, "仅创建此条目的设备可以管理它。");
                if (previous.Revision != revision) return new(false, "网站已被更新，请刷新后再操作。");
                if (command == "remove_website")
                {
                    var removed = await client.RemoveWebsiteAsync(binding, session, previous, token);
                    Sites.Published(row);
                    return new(true, Data: new { serverId = binding.Id, websiteId = previous.Id, removed });
                }
            }

            var name = Optional(args, "name", 80);
            var description = Optional(args, "description", 500);
            var address = Optional(args, "address", 2048);
            if (command == "update_website" && name == null && description == null && address == null)
                return new(false, "请提供要修改的网站名称、说明或网址。");
            if ((address != null && previous is { Address: null }) ||
                (command == "replace_website_package" && previous?.Address != null))
                return new(false, "已有网址和托管网站不能互相替换。");
            var draft = new WebsiteDraft(name ?? previous?.Name ?? "", description ?? previous?.Description ?? "",
                command == "publish_website" || address != null ? Website.Parse(address).AbsoluteUri : previous?.Address,
                previous?.Id, previous?.Revision ?? 0).Normalize();
            Website saved;
            if (command is "deploy_website" or "replace_website_package")
            {
                var path = Required(args, "path", 32700);
                if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || Path.GetPathRoot(path)?.StartsWith(@"\\") == true)
                    return new(false, "请使用本机网站 ZIP 的绝对路径。");
                saved = await client.DeployWebsiteAsync(binding, session, draft, LocalLibrarySource(path), token);
            }
            else saved = await client.SaveWebsiteAsync(binding, session, draft, token);
            Sites.Published(row);
            return new(true, Data: new { serverId = binding.Id, website = Info(saved) });
        }
        finally { Sites.BridgeWriter = null; }
    }
}
