namespace ResourceManager.Core;

public sealed partial class NodeStore
{
    public void SetServerPublication(string server, string kind, string id, bool enabled)
    {
        if (kind is not ("group" or "resource") || !GetServerBindings().Any(b => b.Id == server)) throw new ArgumentException("服务器或发布类型无效。");
        lock (gate) { using var db = Open(); using var cmd = Cmd(db, "INSERT INTO server_publications VALUES($server,$kind,$id,$enabled) ON CONFLICT(server,kind,id) DO UPDATE SET enabled=$enabled", "$server", server, "$kind", kind, "$id", id, "$enabled", enabled ? 1 : 0); cmd.ExecuteNonQuery(); }
    }
    private Dictionary<(string Kind, string Id), bool> ReadSelections(string server)
    {
        using var db = Open();
        using var cmd = Cmd(db, "SELECT kind,id,enabled FROM server_publications WHERE server=$server", "$server", server);
        using var reader = cmd.ExecuteReader();
        var selected = new Dictionary<(string, string), bool>();
        while (reader.Read()) selected.Add((reader.GetString(0), reader.GetString(1)), reader.GetBoolean(2));
        return selected;
    }

    private static bool GroupSelected(string id, Dictionary<(string Kind, string Id), bool> selected, Dictionary<string, ResourceGroup> groups)
    {
        var seen = new HashSet<string>();
        while (groups.TryGetValue(id, out var group) && seen.Add(id))
        {
            if (selected.TryGetValue(("group", id), out var enabled)) return enabled;
            id = group.ParentId ?? "";
        }
        return false;
    }

    public bool IsServerPublished(string server, string kind, string id)
    {
        lock (gate)
        {
            var selected = ReadSelections(server);
            if (kind == "resource")
            {
                if (selected.TryGetValue((kind, id), out var enabled)) return enabled;
                id = GetResource(id)?.GroupId ?? "";
            }
            return GroupSelected(id, selected, GetResourceGroups().ToDictionary(g => g.Id));
        }
    }

    internal (LocalResource[] Resources, Dictionary<string, ResourceGroup> Groups, Dictionary<string, EffectiveGroupPermission> Permissions)
        ReadPublications(string server, bool includePermissions)
    {
        lock (gate)
        {
            var selected = ReadSelections(server);
            if (!selected.ContainsValue(true)) return ([], [], []);
            var groups = GetResourceGroups().ToDictionary(g => g.Id);
            var resources = GetResources().Where(resource =>
                selected.TryGetValue(("resource", resource.Id), out var enabled) ? enabled
                    : GroupSelected(resource.GroupId, selected, groups)).ToArray();
            return (resources, groups, includePermissions ? ResolvePermissions(groups) : []);
        }
    }

    public IReadOnlyList<WorkspaceMember> GetWorkspaceDevices() => GetServerBindings().SelectMany(b => b.Cached?.Members ?? []).Where(m => m.PublicKey is not null).GroupBy(m => m.Profile.DeviceId).Where(g => g.Select(m => m.PublicKey).Distinct().Count() == 1).Select(g => g.First()).ToArray();
    public sealed record DownloadSource(string? Nickname, string? Server, string? OwnerName, bool Stored, string? ServerName);

    // Read only display fields. A binding can contain a large roster with embedded avatars.
    public IReadOnlyDictionary<string, DownloadSource> GetDownloadSources()
    {
        lock (gate)
        {
            using var db = Open();
            using var cmd = Cmd(db, """
                WITH names AS MATERIALIZED (SELECT id,json_extract(json,'$.name') AS name FROM server_bindings)
                SELECT d.id,p.nickname,s.server,s.owner_name,s.stored,n.name
                FROM downloads d
                LEFT JOIN peers p ON d.peer_id=p.device_id
                LEFT JOIN server_downloads s ON d.id=s.job
                LEFT JOIN names n ON n.id=s.server
                WHERE d.library IS NULL
                """);
            using var reader = cmd.ExecuteReader();
            var sources = new Dictionary<string, DownloadSource>();
            while (reader.Read())
                sources.Add(reader.GetString(0), new(reader[1] as string, reader[2] as string, reader[3] as string,
                    !reader.IsDBNull(4) && reader.GetBoolean(4), reader[5] as string));
            return sources;
        }
    }

    public void SaveServerDownload(string job, string server, string ownerName, bool stored = false)
    { using var db = Open(); using var cmd = Cmd(db, "INSERT OR REPLACE INTO server_downloads (job,server,owner_name,stored) VALUES($job,$server,$name,$stored)", "$job", job, "$server", server, "$name", ownerName, "$stored", stored ? 1 : 0); cmd.ExecuteNonQuery(); }
    public (string Server, string OwnerName, bool Stored)? GetServerDownload(string job)
    { using var db = Open(); using var cmd = Cmd(db, "SELECT server,owner_name,stored FROM server_downloads WHERE job=$job", "$job", job); using var reader = cmd.ExecuteReader(); return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetInt32(2) != 0) : null; }
}
