namespace ResourceManager.Core;

public sealed record LibraryUpdate(DownloadJob Download, LibraryItem Item, bool Ignored)
{
    public LibraryDownload Local => Download.Library!;
    public LibraryVersion Latest => Item.Versions[0];
}

public sealed record LibraryUpdateReport(int Checked, string[] Unavailable, LibraryUpdate[] Updates);

public sealed partial class NodeStore
{
    public string[] TrackedLibraryServers()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT library FROM downloads WHERE status='已完成' AND library IS NOT NULL");
            using var reader = command.ExecuteReader();
            var identities = new HashSet<string>();
            while (reader.Read())
                if (System.Text.Json.JsonSerializer.Deserialize<LibraryDownload>(reader.GetString(0)) is { Software: false } entry)
                    identities.Add(entry.ServerIdentity);
            return identities.ToArray();
        }
    }

    public LibraryUpdateReport CompareLibraryVersions(string serverIdentity, IEnumerable<LibraryItem> current)
    {
        // A project reference and its global original share one item. A deliberate fetch of an older
        // version must never downgrade our baseline. GetDownloads is newest first for ties.
        var local = GetDownloads().Where(j => j.Status == "已完成" && j.Library is { Software: false } source && source.ServerIdentity == serverIdentity)
            .GroupBy(j => j.Library!.ItemId).Select(g => g.MaxBy(j => j.Library!.Version)!).ToArray();
        var ignored = new Dictionary<string, int>();
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT item,version FROM library_update_ignores WHERE server=$server", "$server", serverIdentity);
            using var reader = command.ExecuteReader();
            while (reader.Read()) ignored[reader.GetString(0)] = reader.GetInt32(1);
        }
        var catalog = current.ToDictionary(i => i.Id);
        var updates = new List<LibraryUpdate>();
        var unavailable = new List<string>();
        foreach (var job in local)
        {
            var entry = job.Library!;
            if (!catalog.TryGetValue(entry.ItemId, out var item) ||
                !item.Versions.Any(v => v.Number == entry.Version && v.Storage == job.ResourceId))
            {
                unavailable.Add(entry.ItemId);
                continue;
            }
            if (item.Versions[0].Number > entry.Version)
                updates.Add(new(job, item, ignored.GetValueOrDefault(item.Id) == item.Versions[0].Number));
        }
        return new(local.Length - unavailable.Count, unavailable.ToArray(), updates.ToArray());
    }

    public void IgnoreLibraryVersion(LibraryUpdate update)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                INSERT INTO library_update_ignores(server,item,version) VALUES($server,$item,$version)
                ON CONFLICT(server,item) DO UPDATE SET version=max(version,excluded.version)
                """, "$server", update.Local.ServerIdentity, "$item", update.Item.Id, "$version", update.Latest.Number);
            command.ExecuteNonQuery();
        }
    }
}
