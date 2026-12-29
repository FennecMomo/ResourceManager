using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace ResourceManager.Core;

public sealed partial class NodeStore
{
    private static void InitializeAccessTables(SqliteConnection db)
    {
        using var command = Cmd(db, """
            CREATE TABLE IF NOT EXISTS device_nonces(device_id TEXT NOT NULL,nonce TEXT NOT NULL,time INTEGER NOT NULL,PRIMARY KEY(device_id,nonce));
            CREATE TABLE IF NOT EXISTS device_trust(device_id TEXT PRIMARY KEY,public_key TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS group_access(group_id TEXT PRIMARY KEY,access TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS group_allowlist(group_id TEXT NOT NULL,device_id TEXT NOT NULL,PRIMARY KEY(group_id,device_id));
            CREATE TABLE IF NOT EXISTS resource_viewers(resource_id TEXT NOT NULL,peer_id TEXT NOT NULL,PRIMARY KEY(resource_id,peer_id));
            """);
        command.ExecuteNonQuery();
    }

    internal bool AcceptDeviceNonce(string device, string nonce, long time, long now)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var clean = Cmd(db, "DELETE FROM device_nonces WHERE time < $time", "$time", now - 300); clean.Transaction = tx; clean.ExecuteNonQuery();
            using var count = Cmd(db, "SELECT COUNT(*) FROM device_nonces"); count.Transaction = tx;
            if (Convert.ToInt64(count.ExecuteScalar()) >= 20000) return false;
            using var add = Cmd(db, "INSERT OR IGNORE INTO device_nonces(device_id,nonce,time) VALUES($id,$nonce,$time)", "$id", device, "$nonce", nonce, "$time", time); add.Transaction = tx;
            var accepted = add.ExecuteNonQuery() == 1; tx.Commit(); return accepted;
        }
    }

    internal byte[] GetDeviceSigningKey()
    {
        lock (gate)
        {
            var saved = GetSetting("device_signing_key_v1");
            if (saved is not null) return Convert.FromBase64String(saved);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var bytes = key.ExportPkcs8PrivateKey();
            SetSetting("device_signing_key_v1", Convert.ToBase64String(bytes));
            return bytes;
        }
    }

    internal string? GetTrustedDeviceKey(string id)
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = Cmd(db, "SELECT public_key FROM device_trust WHERE device_id=$id", "$id", id);
            return cmd.ExecuteScalar() as string;
        }
    }

    internal void TrustDeviceKey(string id, string publicKey)
    {
        lock (gate)
        {
            var existing = GetTrustedDeviceKey(id);
            if (existing is not null && existing != publicKey) throw new InvalidOperationException("设备身份密钥已变化，拒绝自动替换信任。");
            using var db = Open(); using var cmd = Cmd(db, "INSERT OR IGNORE INTO device_trust(device_id,public_key) VALUES($id,$key)", "$id", id, "$key", publicKey);
            cmd.ExecuteNonQuery();
        }
    }

    public GroupPermission GetGroupPermission(string id)
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = Cmd(db, "SELECT access FROM group_access WHERE group_id=$id", "$id", id);
            var mode = cmd.ExecuteScalar() as string;
            using var members = Cmd(db, "SELECT device_id FROM group_allowlist WHERE group_id=$id ORDER BY device_id", "$id", id);
            using var reader = members.ExecuteReader(); var ids = new List<string>(); while (reader.Read()) ids.Add(reader.GetString(0));
            return new(id, mode is null ? GroupAccess.Inherit : Enum.Parse<GroupAccess>(mode), ids);
        }
    }

    // A snapshot is scoped to one read under gate, never shared across file I/O or requests.
    private Dictionary<string, EffectiveGroupPermission> ResolvePermissions(IReadOnlyDictionary<string, ResourceGroup> groups)
    {
        using var db = Open();
        using var command = Cmd(db, """
            SELECT a.group_id,a.access,l.device_id FROM group_access a
            LEFT JOIN group_allowlist l ON a.group_id=l.group_id ORDER BY a.group_id,l.device_id
            """);
        using var reader = command.ExecuteReader();
        var rules = new Dictionary<string, (GroupAccess Access, List<string> Members)>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (!rules.TryGetValue(id, out var rule))
                rules[id] = rule = (Enum.Parse<GroupAccess>(reader.GetString(1)), []);
            if (!reader.IsDBNull(2)) rule.Members.Add(reader.GetString(2));
        }

        EffectiveGroupPermission Resolve(string id)
        {
            var visited = new HashSet<string>();
            while (groups.TryGetValue(id, out var group) && visited.Add(id))
            {
                if (rules.TryGetValue(id, out var rule) && rule.Access != GroupAccess.Inherit)
                    return new(id, rule.Access, rule.Members);
                if (group.ParentId is null) return new(id, GroupAccess.Public, []);
                id = group.ParentId;
            }
            return new(id, GroupAccess.Private, []);
        }

        return groups.Keys.ToDictionary(id => id, Resolve);
    }

    public EffectiveGroupPermission GetEffectiveGroupPermission(string id)
    {
        lock (gate)
        {
            var groups = GetResourceGroups().ToDictionary(g => g.Id);
            return ResolvePermissions(groups).GetValueOrDefault(id) ?? new(id, GroupAccess.Private, []);
        }
    }

    private ResourceGroup[] VisibleGroups(string? peer)
    {
        var groups = GetResourceGroups().ToDictionary(g => g.Id);
        var permissions = ResolvePermissions(groups);
        bool? known = null;
        return groups.Values.Where(group =>
        {
            var rule = permissions[group.Id];
            return rule.Access == GroupAccess.Public || rule.Access == GroupAccess.AllowList &&
                peer != null && rule.DeviceIds.Contains(peer, StringComparer.Ordinal) &&
                (known ??= GetPeer(peer) != null || GetWorkspaceDevices().Any(m => m.Profile.DeviceId == peer));
        }).ToArray();
    }

    public void SetGroupPermission(string id, GroupAccess access, IEnumerable<string> deviceIds)
    {
        if (!Enum.IsDefined(access)) throw new ArgumentException("无效的权限类型。");
        lock (gate)
        {
            if (!GetResourceGroups().Any(g => g.Id == id)) throw new ArgumentException("分组不存在。");
            var ids = access == GroupAccess.AllowList ? deviceIds.Distinct().ToArray() : [];
            var workspace = GetWorkspaceDevices().ToDictionary(m => m.Profile.DeviceId);
            if (ids.Any(peer => GetPeer(peer) is null && !workspace.ContainsKey(peer))) throw new ArgumentException("白名单中有已移除的设备，请重新选择。");
            foreach (var idToTrust in ids.Where(workspace.ContainsKey)) TrustDeviceKey(idToTrust, workspace[idToTrust].PublicKey!);
            using var db = Open(); using var tx = db.BeginTransaction();
            using var mode = Cmd(db, "INSERT INTO group_access(group_id,access) VALUES($id,$mode) ON CONFLICT(group_id) DO UPDATE SET access=excluded.access", "$id", id, "$mode", access.ToString());
            mode.Transaction = tx; mode.ExecuteNonQuery();
            using var clear = Cmd(db, "DELETE FROM group_allowlist WHERE group_id=$id", "$id", id); clear.Transaction = tx; clear.ExecuteNonQuery();
            foreach (var peer in ids) { using var add = Cmd(db, "INSERT INTO group_allowlist(group_id,device_id) VALUES($id,$peer)", "$id", id, "$peer", peer); add.Transaction = tx; add.ExecuteNonQuery(); }
            tx.Commit();
        }
    }

    public int CountAllowedGroups(string peerId)
    {
        using var db = Open(); using var cmd = Cmd(db, "SELECT COUNT(*) FROM group_allowlist WHERE device_id=$id", "$id", peerId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public bool CanAccessGroup(string groupId, string? authenticatedPeer)
    {
        lock (gate)
        {
            var p = GetEffectiveGroupPermission(groupId);
            return p.Access == GroupAccess.Public || p.Access == GroupAccess.AllowList && authenticatedPeer is not null &&
                (GetPeer(authenticatedPeer) is not null || GetWorkspaceDevices().Any(m => m.Profile.DeviceId == authenticatedPeer)) && p.DeviceIds.Contains(authenticatedPeer, StringComparer.Ordinal);
        }
    }

    internal ResourceTreeCatalog VisibleCatalog(string? peerId, ResourceCatalog catalog, CancellationToken token = default) =>
        VisibleCatalog(peerId, resource => catalog.Describe(resource, token), token);

    internal ResourceTreeCatalog VisibleCatalog(string? peerId, Func<LocalResource, RemoteResource> describe, CancellationToken token = default)
    {
        LocalResource[] snapshot;
        lock (gate)
        {
            var visible = VisibleGroups(peerId).Select(g => g.Id).ToHashSet();
            snapshot = GetResources().Where(r => visible.Contains(r.GroupId)).ToArray();
        }
        // Directory enumeration must not hold the database gate needed by health,
        // chat and UI settings. Recheck publication and permission after inspecting.
        var inspected = snapshot.Select(local =>
        {
            token.ThrowIfCancellationRequested();
            return (Local: local, Remote: describe(local));
        }).ToArray();
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            var groups = VisibleGroups(peerId);
            var ids = groups.Select(g => g.Id).ToHashSet();
            // Explicitly public children of a hidden parent become roots; no hidden ancestor names are exposed.
            groups = groups.Select(g => g.ParentId is not null && !ids.Contains(g.ParentId) ? g with { ParentId = null } : g).ToArray();
            var current = GetResources().ToDictionary(r => r.Id);
            var resources = inspected.Where(item => ids.Contains(item.Local.GroupId) &&
                current.GetValueOrDefault(item.Local.Id) == item.Local).Select(item => item.Remote).ToArray();
            if (peerId is not null && resources.Length > 0)
            {
                using var db = Open(); using var tx = db.BeginTransaction();
                using var cmd = Cmd(db, "INSERT OR IGNORE INTO resource_viewers(resource_id,peer_id) VALUES($id,$peer)", "$id", "", "$peer", peerId);
                cmd.Transaction = tx;
                foreach (var r in resources)
                {
                    cmd.Parameters["$id"].Value = r.Id;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            return new(groups, resources);
        }
    }

    internal bool PreviouslySawResource(string id, string? peer)
    {
        if (peer is null) return false;
        using var db = Open(); using var cmd = Cmd(db, "SELECT 1 FROM resource_viewers WHERE resource_id=$id AND peer_id=$peer", "$id", id, "$peer", peer);
        return cmd.ExecuteScalar() is not null;
    }
}
