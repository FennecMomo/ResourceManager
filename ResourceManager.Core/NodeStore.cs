using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ResourceManager.Core;

public sealed partial class NodeStore
{
    private readonly object gate = new();
    private readonly object resourceCopyGate = new();
    private readonly string connectionString;
    public string DataDirectory { get; }
    public string LibraryDirectory => Path.Combine(DataDirectory, "library");
    public string PrivateResourceDirectory => Path.Combine(DataDirectory, "chat-resources");

    public NodeStore(string? dataDirectory = null)
    {
        DataDirectory = Path.GetFullPath(dataDirectory ?? NodeDefaults.DataDirectory);
        Directory.CreateDirectory(DataDirectory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(DataDirectory, "resources.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS personal_tools(id TEXT PRIMARY KEY,kind TEXT NOT NULL,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS server_uploads(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS server_favorites(server TEXT NOT NULL,owner TEXT NOT NULL,resource TEXT NOT NULL,mode INTEGER NOT NULL,json TEXT NOT NULL,PRIMARY KEY(server,owner,resource,mode));
            CREATE TABLE IF NOT EXISTS software_updates(id TEXT PRIMARY KEY,path TEXT UNIQUE COLLATE NOCASE NOT NULL,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS git_project_personal(server TEXT NOT NULL,project TEXT NOT NULL,alias TEXT NOT NULL,directory TEXT,PRIMARY KEY(server,project));
            CREATE TABLE IF NOT EXISTS git_worktrees(path TEXT PRIMARY KEY COLLATE NOCASE, server TEXT NOT NULL, project TEXT NOT NULL, remote TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS server_bindings(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS server_publications(server TEXT NOT NULL,kind TEXT NOT NULL,id TEXT NOT NULL,enabled INTEGER NOT NULL,PRIMARY KEY(server,kind,id));
            CREATE TABLE IF NOT EXISTS server_downloads(job TEXT PRIMARY KEY,server TEXT NOT NULL,owner_name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS peers (device_id TEXT PRIMARY KEY, ip TEXT NOT NULL, port INTEGER NOT NULL, nickname TEXT NOT NULL, avatar BLOB, last_seen TEXT);
            CREATE TABLE IF NOT EXISTS peer_notes (device_id TEXT PRIMARY KEY, note TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS gateways (
                id TEXT PRIMARY KEY, name TEXT NOT NULL, wan_ip TEXT NOT NULL UNIQUE, router_udn TEXT,
                port_start INTEGER NOT NULL, port_end INTEGER NOT NULL, last_refresh TEXT, last_status TEXT);
            CREATE TABLE IF NOT EXISTS peer_endpoints (
                device_id TEXT NOT NULL, ip TEXT NOT NULL, port INTEGER NOT NULL, kind TEXT NOT NULL,
                gateway_id TEXT, source TEXT NOT NULL, last_success TEXT,
                PRIMARY KEY(device_id, ip, port));
            CREATE INDEX IF NOT EXISTS ix_peer_endpoints_gateway ON peer_endpoints(gateway_id, last_success);
            CREATE TABLE IF NOT EXISTS local_port_mappings (
                router_udn TEXT PRIMARY KEY, router_name TEXT NOT NULL, lan_ip TEXT NOT NULL, wan_ip TEXT NOT NULL,
                external_port INTEGER NOT NULL, internal_port INTEGER NOT NULL, lease_seconds INTEGER NOT NULL,
                last_verified TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS resources (id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL, mode TEXT NOT NULL, source_path TEXT NOT NULL, published_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS private_resources (id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL,
                mode TEXT NOT NULL, source_path TEXT NOT NULL, published_utc TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', private_peer TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS favorites (peer_id TEXT NOT NULL, resource_id TEXT NOT NULL, name TEXT NOT NULL, kind TEXT NOT NULL, PRIMARY KEY(peer_id, resource_id));
            CREATE TABLE IF NOT EXISTS download_files (
                job TEXT NOT NULL, relative TEXT NOT NULL, sha256 TEXT, partial_hash TEXT, tag TEXT,
                PRIMARY KEY(job,relative));
            CREATE TABLE IF NOT EXISTS downloads (id TEXT PRIMARY KEY, peer_id TEXT NOT NULL, resource_id TEXT NOT NULL, resource_name TEXT NOT NULL, kind TEXT NOT NULL, target_path TEXT NOT NULL, status TEXT NOT NULL, downloaded_bytes INTEGER NOT NULL, total_bytes INTEGER NOT NULL, error TEXT);
            CREATE TABLE IF NOT EXISTS library_update_ignores (
                server TEXT NOT NULL, item TEXT NOT NULL, version INTEGER NOT NULL, PRIMARY KEY(server,item));
            CREATE TABLE IF NOT EXISTS peer_capabilities (device_id TEXT PRIMARY KEY, capabilities TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS chat_progress_cache(peer_id TEXT NOT NULL,message_id TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(peer_id,message_id));
            CREATE TABLE IF NOT EXISTS chat_download_progress(peer_id TEXT NOT NULL,message_id TEXT NOT NULL,state TEXT NOT NULL,done INTEGER NOT NULL,total INTEGER NOT NULL,PRIMARY KEY(peer_id,message_id));
            CREATE TABLE IF NOT EXISTS chat_conversations (peer_id TEXT PRIMARY KEY, nickname TEXT NOT NULL, read_through INTEGER NOT NULL DEFAULT 0, muted_until TEXT, removed INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS chat_messages (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, message_id TEXT NOT NULL, peer_id TEXT NOT NULL,
                outgoing INTEGER NOT NULL, kind TEXT NOT NULL, text TEXT, resource_id TEXT, resource_name TEXT,
                sent_utc TEXT NOT NULL, received_utc TEXT, state TEXT NOT NULL, next_attempt_utc TEXT,
                attempts INTEGER NOT NULL DEFAULT 0, error TEXT, auto_expire_utc TEXT,
                UNIQUE(peer_id, message_id, outgoing));
            CREATE INDEX IF NOT EXISTS ix_chat_pending ON chat_messages(outgoing,state,next_attempt_utc,peer_id,seq);
            CREATE INDEX IF NOT EXISTS ix_chat_timeline ON chat_messages(peer_id,seq);
            """;
        command.ExecuteNonQuery();
        EnsureColumn(db, "server_downloads", "stored", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(db, "downloads", "library", "TEXT");
        EnsureColumn(db, "resources", "note", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(db, "resources", "group_id", "TEXT NOT NULL DEFAULT 'default'");
        using (var groups = Cmd(db, """
            CREATE TABLE IF NOT EXISTS resource_groups(id TEXT PRIMARY KEY,name TEXT NOT NULL,parent_id TEXT,
                sort_order INTEGER NOT NULL,created_utc TEXT NOT NULL);
            INSERT OR IGNORE INTO resource_groups(id,name,parent_id,sort_order,created_utc)
                VALUES('default','默认组',NULL,0,$created);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_resource_group_name ON resource_groups(COALESCE(parent_id,''),name COLLATE NOCASE);
            """, "$created", DateTimeOffset.UtcNow.ToString("O"))) groups.ExecuteNonQuery();
        InitializeAccessTables(db);
        EnsureColumn(db, "chat_messages", "auto_expire_utc", "TEXT");
        using (var migrate = db.CreateCommand())
        {
            migrate.CommandText = """
                INSERT OR IGNORE INTO peer_endpoints(device_id,ip,port,kind,gateway_id,source,last_success)
                SELECT device_id,ip,port,'Direct',NULL,'Legacy',last_seen FROM peers;
                """;
            migrate.ExecuteNonQuery();
        }
        var settings = ReadProfileSettings(db);
        if (!settings.ContainsKey("device_id"))
        {
            SetSetting("startup_default_pending", "1");
            SetSetting("device_id", Guid.NewGuid().ToString("N"));
        }
        if (!settings.ContainsKey("nickname")) SetSetting("nickname", Environment.UserName);
        if (!settings.ContainsKey("port")) SetSetting("port", NodeDefaults.Port.ToString(CultureInfo.InvariantCulture));
        if (!settings.ContainsKey("close_to_tray")) SetSetting("close_to_tray", "1");
        if (!settings.ContainsKey("auto_update")) SetSetting("auto_update", "0");
    }

    // Identity checks outside an established session must observe the current database.
    public string DeviceId => GetSetting("device_id") ?? throw new InvalidDataException("设备标识缺失。");

    private static Dictionary<string, string> ReadProfileSettings(SqliteConnection db)
    {
        using var command = Cmd(db, """
            SELECT key,value FROM settings
            WHERE key IN ('device_id','nickname','port','close_to_tray','auto_update','auto_connect_server')
            """);
        using var reader = command.ExecuteReader();
        var values = new Dictionary<string, string>();
        while (reader.Read()) values.Add(reader.GetString(0), reader.GetString(1));
        return values;
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static void EnsureColumn(SqliteConnection db, string table, string column, string definition)
    {
        using (var check = db.CreateCommand())
        {
            check.CommandText = $"PRAGMA table_info({table})";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return;
            }
        }
        using var alter = Cmd(db, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
        alter.ExecuteNonQuery();
    }

    private static SqliteCommand Cmd(SqliteConnection db, string sql, params object?[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i += 2)
            command.Parameters.AddWithValue((string)args[i]!, args[i + 1] ?? DBNull.Value);
        return command;
    }

    private string? GetSetting(string key)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT value FROM settings WHERE key=$key", "$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    private void SetSetting(string key, string value)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", "$key", key, "$value", value);
            command.ExecuteNonQuery();
        }
    }

    // Existing profiles keep their Windows login preference. Only a new profile opts in once.
    public bool NeedsStartupDefault => GetSetting("startup_default_pending") == "1";
    public void CompleteStartupDefault() => SetSetting("startup_default_pending", "0");

    public AppSettings GetSettings()
    {
        lock (gate)
        {
            using var db = Open();
            var settings = ReadProfileSettings(db);
            var avatarPath = Path.Combine(DataDirectory, "avatar.png");
            var profile = new NodeProfile(settings["device_id"], settings["nickname"], File.Exists(avatarPath) ? File.ReadAllBytes(avatarPath) : null);
            return new AppSettings(profile, int.Parse(settings["port"], CultureInfo.InvariantCulture),
                settings["close_to_tray"] == "1", settings["auto_update"] == "1", settings.GetValueOrDefault("auto_connect_server") != "0");
        }
    }

    public void SaveSettings(string nickname, byte[]? avatar, int port, bool closeToTray)
        => SaveSettings(nickname, avatar, port, closeToTray, GetSetting("auto_update") == "1");

    public void SaveSettings(string nickname, byte[]? avatar, int port, bool closeToTray, bool autoUpdate, bool? autoConnectServer = null)
    {
        nickname = nickname.Trim();
        if (nickname.Length is < 1 or > 80) throw new ArgumentException("昵称须为 1 至 80 个字符。");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (avatar?.Length > 512 * 1024) throw new ArgumentException("头像文件过大。");
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                INSERT INTO settings(key,value) VALUES
                    ('nickname',$name), ('port',$port), ('close_to_tray',$tray), ('auto_update',$update)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value
                """, "$name", nickname, "$port", port.ToString(CultureInfo.InvariantCulture),
                "$tray", closeToTray ? "1" : "0", "$update", autoUpdate ? "1" : "0");
            command.ExecuteNonQuery();
            var path = Path.Combine(DataDirectory, "avatar.png");
            if (avatar is null) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllBytes(path, avatar);
            if (autoConnectServer.HasValue) SetSetting("auto_connect_server", autoConnectServer.Value ? "1" : "0");
        }
    }

    public IReadOnlyDictionary<string, string> GetPeerNames()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT device_id,nickname FROM peers ORDER BY nickname COLLATE NOCASE");
            using var reader = command.ExecuteReader();
            var names = new Dictionary<string, string>();
            while (reader.Read()) names.Add(reader.GetString(0), reader.GetString(1));
            return names;
        }
    }

    public IReadOnlyList<PeerInfo> GetPeers() => ReadPeers(null);
    private IReadOnlyList<PeerInfo> ReadPeers(string? deviceId)
    {
        lock (gate)
        {
            using var db = Open();
            const string sql = "SELECT device_id,ip,port,nickname,avatar,last_seen FROM peers ";
            using var command = deviceId is null ? Cmd(db, sql + "ORDER BY nickname COLLATE NOCASE")
                : Cmd(db, sql + "WHERE device_id=$id", "$id", deviceId);
            using var reader = command.ExecuteReader();
            var result = new List<PeerInfo>();
            while (reader.Read()) result.Add(new PeerInfo(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.IsDBNull(4) ? null : (byte[])reader[4], reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture)));
            return result;
        }
    }

    public PeerInfo? GetPeer(string deviceId) => deviceId is null ? null : ReadPeers(deviceId).FirstOrDefault();

    public void UpdatePeerProfile(PeerInfo peer)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                UPDATE peers SET ip=$ip,port=$port,nickname=$name,avatar=$avatar,last_seen=$seen
                WHERE device_id=$id
                """, "$ip", peer.Ip, "$port", peer.Port, "$name", peer.Nickname, "$avatar", peer.Avatar,
                "$seen", peer.LastSeenUtc?.ToString("O"), "$id", peer.DeviceId);
            command.ExecuteNonQuery();
            using var chatName = Cmd(db, "UPDATE chat_conversations SET nickname=$name WHERE peer_id=$id",
                "$name", peer.Nickname, "$id", peer.DeviceId);
            chatName.ExecuteNonQuery();
        }
    }

    public IReadOnlyDictionary<string, string> GetPeerNotes()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT device_id,note FROM peer_notes");
            using var reader = command.ExecuteReader();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
            return result;
        }
    }

    public string GetPeerNote(string deviceId) => GetPeerNotes().GetValueOrDefault(deviceId, "");

    public void SavePeerNote(string deviceId, string note)
    {
        if (deviceId.Length is < 1 or > 100) throw new ArgumentException("设备编号无效。");
        note = NormalizeNote(note, 100, "设备备注");
        lock (gate)
        {
            using var db = Open();
            using (var exists = Cmd(db, "SELECT 1 FROM peers WHERE device_id=$id LIMIT 1", "$id", deviceId))
            {
                if (exists.ExecuteScalar() is null) throw new InvalidOperationException("设备已不在本机列表中。");
            }
            if (note.Length == 0)
            {
                using var remove = Cmd(db, "DELETE FROM peer_notes WHERE device_id=$id", "$id", deviceId);
                remove.ExecuteNonQuery();
                return;
            }
            using var command = Cmd(db, """
                INSERT INTO peer_notes(device_id,note) VALUES($id,$note)
                ON CONFLICT(device_id) DO UPDATE SET note=excluded.note
                """, "$id", deviceId, "$note", note);
            command.ExecuteNonQuery();
        }
    }

    internal static string NormalizeNote(string note, int maxLength, string label)
    {
        var builder = new StringBuilder(note.Length);
        var pendingSpace = false;
        foreach (var ch in note)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace) { builder.Append(' '); pendingSpace = false; }
            builder.Append(ch);
        }
        var normalized = builder.ToString();
        if (normalized.Length > maxLength) throw new ArgumentException($"{label}不能超过 {maxLength} 个字符。");
        return normalized;
    }

    public bool IsKnownIp(string ip)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT 1 FROM peer_endpoints WHERE ip=$ip LIMIT 1", "$ip", ip);
            return command.ExecuteScalar() is not null;
        }
    }

    public void UpsertPeer(PeerInfo peer, PeerEndpointKind endpointKind = PeerEndpointKind.Direct,
        string? gatewayId = null, string source = "Direct")
    {
        if (peer.DeviceId.Length > 100 || peer.Nickname.Length > 80 || peer.Avatar?.Length > 512 * 1024 || peer.Port is < 1 or > 65535)
            throw new ArgumentException("设备资料无效。");
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                INSERT INTO peers(device_id,ip,port,nickname,avatar,last_seen) VALUES($id,$ip,$port,$name,$avatar,$seen)
                ON CONFLICT(device_id) DO UPDATE SET ip=excluded.ip,port=excluded.port,nickname=excluded.nickname,avatar=excluded.avatar,last_seen=excluded.last_seen
                """, "$id", peer.DeviceId, "$ip", peer.Ip, "$port", peer.Port, "$name", peer.Nickname, "$avatar", peer.Avatar, "$seen", peer.LastSeenUtc?.ToString("O"));
            command.ExecuteNonQuery();
            using var endpoint = Cmd(db, """
                INSERT INTO peer_endpoints(device_id,ip,port,kind,gateway_id,source,last_success)
                VALUES($id,$ip,$port,$kind,$gateway,$source,$seen)
                ON CONFLICT(device_id,ip,port) DO UPDATE SET
                    kind=excluded.kind,gateway_id=excluded.gateway_id,source=excluded.source,last_success=excluded.last_success
                """, "$id", peer.DeviceId, "$ip", peer.Ip, "$port", peer.Port,
                "$kind", endpointKind.ToString(), "$gateway", gatewayId, "$source", source,
                "$seen", peer.LastSeenUtc?.ToString("O"));
            endpoint.ExecuteNonQuery();
            using var restoreChat = Cmd(db, "UPDATE chat_conversations SET nickname=$name,removed=0 WHERE peer_id=$id",
                "$name", peer.Nickname, "$id", peer.DeviceId);
            restoreChat.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<PeerEndpoint> GetPeerEndpoints(string? deviceId = null, string? gatewayId = null)
    {
        lock (gate)
        {
            using var db = Open();
            var clauses = new List<string>();
            if (deviceId is not null) clauses.Add("device_id=$device");
            if (gatewayId is not null) clauses.Add("gateway_id=$gateway");
            var where = clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
            using var command = Cmd(db, $"SELECT device_id,ip,port,kind,gateway_id,source,last_success FROM peer_endpoints{where} ORDER BY last_success DESC",
                "$device", deviceId, "$gateway", gatewayId);
            using var reader = command.ExecuteReader();
            var result = new List<PeerEndpoint>();
            while (reader.Read())
                result.Add(new PeerEndpoint(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                    Enum.Parse<PeerEndpointKind>(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5), reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture)));
            return result;
        }
    }

    public void UpsertPeerEndpoint(PeerEndpoint endpoint)
    {
        if (endpoint.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(endpoint));
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                INSERT INTO peer_endpoints(device_id,ip,port,kind,gateway_id,source,last_success)
                VALUES($id,$ip,$port,$kind,$gateway,$source,$seen)
                ON CONFLICT(device_id,ip,port) DO UPDATE SET
                    kind=excluded.kind,gateway_id=excluded.gateway_id,source=excluded.source,last_success=excluded.last_success
                """, "$id", endpoint.DeviceId, "$ip", endpoint.Ip, "$port", endpoint.Port,
                "$kind", endpoint.Kind.ToString(), "$gateway", endpoint.GatewayId, "$source", endpoint.Source,
                "$seen", endpoint.LastSuccessUtc?.ToString("O"));
            command.ExecuteNonQuery();
        }
    }

    public void MarkEndpointDeviceChanged(PeerEndpoint endpoint)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                UPDATE peer_endpoints SET source='DeviceChanged',last_success=NULL
                WHERE device_id=$device AND ip=$ip AND port=$port
                """, "$device", endpoint.DeviceId, "$ip", endpoint.Ip, "$port", endpoint.Port);
            command.ExecuteNonQuery();
        }
    }

    public void TouchPeerEndpoint(string deviceId, string ip, int port)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                UPDATE peer_endpoints SET last_success=$seen
                WHERE device_id=$device AND ip=$ip AND port=$port
                """, "$seen", DateTimeOffset.UtcNow.ToString("O"), "$device", deviceId, "$ip", ip, "$port", port);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<GatewayInfo> GetGateways()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT id,name,wan_ip,router_udn,port_start,port_end,last_refresh,last_status FROM gateways ORDER BY name COLLATE NOCASE");
            using var reader = command.ExecuteReader();
            var result = new List<GatewayInfo>();
            while (reader.Read())
                result.Add(new GatewayInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            return result;
        }
    }

    public GatewayInfo SaveGateway(string name, string wanIp, string? existingId = null)
    {
        name = name.Trim();
        wanIp = wanIp.Trim();
        if (name.Length is < 1 or > 80) throw new ArgumentException("路由器名称须为 1 至 80 个字符。");
        if (!System.Net.IPAddress.TryParse(wanIp, out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("请输入有效的路由器 WAN IPv4 地址。");
        var id = existingId ?? Guid.NewGuid().ToString("N");
        lock (gate)
        {
            using var db = Open();
            using (var duplicate = Cmd(db, "SELECT 1 FROM gateways WHERE wan_ip=$ip AND id<>$id LIMIT 1",
                       "$ip", wanIp, "$id", id))
            {
                if (duplicate.ExecuteScalar() is not null)
                    throw new ArgumentException("这个路由器地址已经保存在其他入口中。");
            }
            using var command = Cmd(db, """
                INSERT INTO gateways(id,name,wan_ip,router_udn,port_start,port_end,last_refresh,last_status)
                VALUES($id,$name,$ip,NULL,$start,$end,NULL,'未检查')
                ON CONFLICT(id) DO UPDATE SET name=excluded.name,wan_ip=excluded.wan_ip
                """, "$id", id, "$name", name, "$ip", wanIp, "$start", NodeDefaults.GatewayPortStart,
                "$end", NodeDefaults.GatewayPortEnd);
            command.ExecuteNonQuery();
        }
        return GetGateways().Single(item => item.Id == id);
    }

    public void SaveGatewayRefresh(string id, string? routerUdn, string status)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "UPDATE gateways SET router_udn=COALESCE($udn,router_udn),last_refresh=$time,last_status=$status WHERE id=$id",
                "$udn", routerUdn, "$time", DateTimeOffset.UtcNow.ToString("O"), "$status", status, "$id", id);
            command.ExecuteNonQuery();
        }
    }

    public void RemoveGateway(string id)
    {
        lock (gate)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            foreach (var sql in new[] { "DELETE FROM peer_endpoints WHERE gateway_id=$id", "DELETE FROM gateways WHERE id=$id" })
            {
                using var command = Cmd(db, sql, "$id", id);
                command.Transaction = transaction;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public IReadOnlyList<LocalPortMapping> GetLocalPortMappings()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT router_udn,router_name,lan_ip,wan_ip,external_port,internal_port,lease_seconds,last_verified FROM local_port_mappings ORDER BY router_name COLLATE NOCASE");
            using var reader = command.ExecuteReader();
            var result = new List<LocalPortMapping>();
            while (reader.Read())
                result.Add(new LocalPortMapping(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt32(4), reader.GetInt32(5), checked((uint)reader.GetInt64(6)),
                    DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture)));
            return result;
        }
    }

    public void SaveLocalPortMapping(LocalPortMapping mapping)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                INSERT INTO local_port_mappings(router_udn,router_name,lan_ip,wan_ip,external_port,internal_port,lease_seconds,last_verified)
                VALUES($udn,$name,$lan,$wan,$external,$internal,$lease,$seen)
                ON CONFLICT(router_udn) DO UPDATE SET router_name=excluded.router_name,lan_ip=excluded.lan_ip,
                    wan_ip=excluded.wan_ip,external_port=excluded.external_port,internal_port=excluded.internal_port,
                    lease_seconds=excluded.lease_seconds,last_verified=excluded.last_verified
                """, "$udn", mapping.RouterUdn, "$name", mapping.RouterName, "$lan", mapping.LanIp,
                "$wan", mapping.WanIp, "$external", mapping.ExternalPort, "$internal", mapping.InternalPort,
                "$lease", mapping.LeaseSeconds, "$seen", mapping.LastVerifiedUtc.ToString("O"));
            command.ExecuteNonQuery();
        }
    }

    public void RemoveLocalPortMapping(string routerUdn)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "DELETE FROM local_port_mappings WHERE router_udn=$udn", "$udn", routerUdn);
            command.ExecuteNonQuery();
        }
    }

    public void UpdatePeerAddress(string deviceId, string ip, int port)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "UPDATE peers SET ip=$ip,port=$port WHERE device_id=$id", "$ip", ip, "$port", port, "$id", deviceId);
            command.ExecuteNonQuery();
            using var endpoint = Cmd(db, """
                INSERT INTO peer_endpoints(device_id,ip,port,kind,gateway_id,source,last_success)
                VALUES($id,$ip,$port,'Direct',NULL,'Manual',$seen)
                ON CONFLICT(device_id,ip,port) DO UPDATE SET kind='Direct',gateway_id=NULL,source='Manual',last_success=excluded.last_success
                """, "$id", deviceId, "$ip", ip, "$port", port, "$seen", DateTimeOffset.UtcNow.ToString("O"));
            endpoint.ExecuteNonQuery();
        }
    }

    public void RemovePeer(string deviceId, bool deleteChatHistory = false)
    {
        if (deleteChatHistory) RemovePrivateResources(deviceId);
        lock (gate)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            var commands = new List<string> { "DELETE FROM group_allowlist WHERE device_id=$id", "DELETE FROM resource_viewers WHERE peer_id=$id", "DELETE FROM favorites WHERE peer_id=$id", "DELETE FROM peer_notes WHERE device_id=$id", "DELETE FROM peer_endpoints WHERE device_id=$id", "DELETE FROM peer_capabilities WHERE device_id=$id", "DELETE FROM peers WHERE device_id=$id" };
            if (deleteChatHistory)
            {
                commands.Add("DELETE FROM chat_messages WHERE peer_id=$id");
                commands.Add("DELETE FROM chat_conversations WHERE peer_id=$id");
            }
            else
            {
                commands.Add("UPDATE chat_messages SET state='Canceled',next_attempt_utc=NULL,error='设备已移除' WHERE peer_id=$id AND outgoing=1 AND state IN ('Queued','Sending')");
                commands.Add("UPDATE chat_conversations SET removed=1 WHERE peer_id=$id");
            }
            foreach (var sql in commands)
            {
                using var command = Cmd(db, sql, "$id", deviceId);
                command.Transaction = transaction;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public LocalResource AddResource(string sourcePath, PublishMode mode, string? privatePeer = null, string groupId = DefaultResourceGroupId,
        CancellationToken cancellationToken = default, IProgress<long>? progress = null)
    {
        lock (resourceCopyGate) return AddResourceCore(sourcePath, mode, privatePeer, groupId, cancellationToken, progress);
    }

    private LocalResource AddResourceCore(string sourcePath, PublishMode mode, string? privatePeer,
        string groupId, CancellationToken cancellationToken, IProgress<long>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(mode)) throw new ArgumentException("无效的发布方式。");
        if (privatePeer is null && !GetResourceGroups().Any(g => g.Id == groupId)) throw new ArgumentException("分组不存在。");
        if (privatePeer is not null && GetPeer(privatePeer) is null) throw new InvalidOperationException("设备已移除。");
        sourcePath = Path.GetFullPath(sourcePath);
        if (sourcePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Git 元数据不能作为普通资源发布。", nameof(sourcePath));
        var kind = File.Exists(sourcePath) ? ResourceKind.File : Directory.Exists(sourcePath) ? ResourceKind.Folder : throw new FileNotFoundException("资源路径不存在。", sourcePath);
        var id = privatePeer is null ? Guid.NewGuid().ToString("N")
            : "private-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourcePath));
        var storedPath = sourcePath;
        var library = privatePeer is null ? LibraryDirectory : PrivateResourceDirectory;
        if (mode == PublishMode.Copy)
        {
            if (StorageLocation.IsWithin(library, sourcePath) ||
                sourcePath.Equals(library, StringComparison.OrdinalIgnoreCase))
                throw new IOException("不能把包含程序发布目录的文件夹复制到自身内部。");
            var copyBytes = kind == ResourceKind.File ? new FileInfo(sourcePath).Length : MeasureCopyDirectory(sourcePath, cancellationToken);
            StorageLocation.EnsureSpace(DataDirectory, copyBytes);
            var root = Path.Combine(library, id);
            storedPath = Path.Combine(root, name);
            Directory.CreateDirectory(root);
            try
            {
                long copied = 0;
                if (kind == ResourceKind.File) CopyResourceFile(sourcePath, storedPath, cancellationToken, progress, ref copied);
                else CopyDirectory(sourcePath, storedPath, cancellationToken, progress, ref copied);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch { Directory.Delete(root, true); throw; }
        }
        var resource = new LocalResource(id, name, kind, mode, storedPath, DateTimeOffset.UtcNow, GroupId: groupId);
        lock (gate)
        {
            if (privatePeer is null && !GetResourceGroups().Any(g => g.Id == groupId)) groupId = DefaultResourceGroupId;
            resource = resource with { GroupId = groupId };
            using var db = Open();
            var insert = privatePeer is null
                ? "INSERT INTO resources(id,name,kind,mode,source_path,published_utc,group_id) VALUES($id,$name,$kind,$mode,$path,$time,$group)"
                : "INSERT INTO private_resources(id,name,kind,mode,source_path,published_utc,private_peer) VALUES($id,$name,$kind,$mode,$path,$time,$peer)";
            using var command = Cmd(db, insert, "$id", id, "$name", name, "$kind", kind.ToString(), "$mode", mode.ToString(), "$path", storedPath, "$time", resource.PublishedUtc.ToString("O"), "$peer", privatePeer, "$group", groupId);
            command.ExecuteNonQuery();
        }
        return resource;
    }

    private static long MeasureCopyDirectory(string source, CancellationToken cancellationToken)
    {
        long bytes = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            bytes = checked(bytes + ((attributes & FileAttributes.Directory) != 0
                ? MeasureCopyDirectory(entry, cancellationToken) : new FileInfo(entry).Length));
        }
        return bytes;
    }

    private static void CopyDirectory(string source, string target, CancellationToken cancellationToken, IProgress<long>? progress, ref long copied)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            var destination = Path.Combine(target, Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0) CopyDirectory(entry, destination, cancellationToken, progress, ref copied);
            else CopyResourceFile(entry, destination, cancellationToken, progress, ref copied);
        }
    }

    private static void CopyResourceFile(string source, string target, CancellationToken token, IProgress<long>? progress, ref long copied)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[1024 * 1024];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            output.Write(buffer, 0, count);
            copied += count;
            progress?.Report(copied);
        }
    }

    public IReadOnlyList<LocalResource> GetResources(string? privatePeer = null) => ReadResources(privatePeer, null);
    private IReadOnlyList<LocalResource> ReadResources(string? privatePeer, string? id)
    {
        lock (gate)
        {
            using var db = Open();
            var table = privatePeer is null ? "resources" : "private_resources WHERE private_peer=$peer";
            var groupColumn = privatePeer is null ? "group_id" : "'default'";
            var sql = $"SELECT id,name,kind,mode,source_path,published_utc,note,{groupColumn} FROM {table}";
            using var command = id is null ? Cmd(db, sql + " ORDER BY published_utc DESC", "$peer", privatePeer)
                : Cmd(db, sql + (privatePeer is null ? " WHERE" : " AND") + " id=$id", "$peer", privatePeer, "$id", id);
            using var reader = command.ExecuteReader();
            var result = new List<LocalResource>();
            while (reader.Read()) result.Add(new LocalResource(reader.GetString(0), reader.GetString(1), Enum.Parse<ResourceKind>(reader.GetString(2)), Enum.Parse<PublishMode>(reader.GetString(3)), reader.GetString(4), DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture), reader.IsDBNull(6) ? "" : reader.GetString(6), reader.GetString(7)));
            return result;
        }
    }

    public LocalResource? GetResource(string id) => id is null ? null : ReadResources(null, id).FirstOrDefault();

    public void SetResourceNote(string id, string note)
    {
        note = NormalizeNote(note, 200, "资源备注");
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "UPDATE resources SET note=$note WHERE id=$id", "$note", note, "$id", id);
            if (command.ExecuteNonQuery() == 0) throw new InvalidOperationException("资源已撤销。");
        }
    }

    public void RemoveResource(string id, string? privatePeer = null)
    {
        LocalResource? resource;
        lock (gate)
        {
            resource = id is null ? null : ReadResources(privatePeer, id).FirstOrDefault();
            if (resource is null) return;
            using var db = Open();
            using var command = Cmd(db, $"DELETE FROM {(privatePeer is null ? "resources" : "private_resources")} WHERE id=$id", "$id", id);
            command.ExecuteNonQuery();
        }
        TryDeleteManagedCopy(resource, privatePeer is not null);
    }

    public IReadOnlyList<Favorite> GetFavorites()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "SELECT peer_id,resource_id,name,kind FROM favorites ORDER BY name COLLATE NOCASE");
            using var reader = command.ExecuteReader();
            var result = new List<Favorite>();
            while (reader.Read()) result.Add(new Favorite(reader.GetString(0), reader.GetString(1), reader.GetString(2), Enum.Parse<ResourceKind>(reader.GetString(3))));
            return result;
        }
    }

    public void SaveFavorite(Favorite favorite)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "INSERT INTO favorites(peer_id,resource_id,name,kind) VALUES($peer,$id,$name,$kind) ON CONFLICT(peer_id,resource_id) DO UPDATE SET name=excluded.name,kind=excluded.kind", "$peer", favorite.PeerId, "$id", favorite.ResourceId, "$name", favorite.Name, "$kind", favorite.Kind.ToString());
            command.ExecuteNonQuery();
        }
    }

    public void RemoveFavorite(string peerId, string resourceId)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, "DELETE FROM favorites WHERE peer_id=$peer AND resource_id=$id", "$peer", peerId, "$id", resourceId);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<DownloadJob> GetDownloads() => ReadDownloads(null);
    private IReadOnlyList<DownloadJob> ReadDownloads(string? id)
    {
        lock (gate)
        {
            using var db = Open();
            const string sql = "SELECT id,peer_id,resource_id,resource_name,kind,target_path,status,downloaded_bytes,total_bytes,error,library FROM downloads ";
            using var command = id is null ? Cmd(db, sql + "ORDER BY rowid DESC") : Cmd(db, sql + "WHERE id=$id", "$id", id);
            using var reader = command.ExecuteReader();
            var result = new List<DownloadJob>();
            while (reader.Read()) result.Add(new DownloadJob(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), Enum.Parse<ResourceKind>(reader.GetString(4)), reader.GetString(5), reader.GetString(6),
                reader.GetInt64(7), reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : JsonSerializer.Deserialize<LibraryDownload>(reader.GetString(10))));
            return result;
        }
    }

    public DownloadJob? GetDownload(string id) => id is null ? null : ReadDownloads(id).FirstOrDefault();

    public void SaveDownload(DownloadJob job)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = Cmd(db, """
                INSERT INTO downloads(id,peer_id,resource_id,resource_name,kind,target_path,status,downloaded_bytes,total_bytes,error,library)
                VALUES($id,$peer,$resource,$name,$kind,$target,$status,$done,$total,$error,$library)
                ON CONFLICT(id) DO UPDATE SET status=excluded.status,downloaded_bytes=excluded.downloaded_bytes,
                    total_bytes=excluded.total_bytes,error=excluded.error,
                    target_path=CASE WHEN downloads.library IS NOT NULL AND excluded.status='已完成' THEN excluded.target_path ELSE downloads.target_path END
                """, "$id", job.Id, "$peer", job.PeerId, "$resource", job.ResourceId, "$name", job.ResourceName,
                "$kind", job.Kind.ToString(), "$target", job.TargetPath, "$status", job.Status, "$done", job.DownloadedBytes,
                "$total", job.TotalBytes, "$error", job.Error, "$library", job.Library == null ? null : JsonSerializer.Serialize(job.Library));
            command.ExecuteNonQuery();
            using var receipt = Cmd(db, """
                INSERT INTO chat_download_progress(peer_id,message_id,state,done,total)
                SELECT peer_id,message_id,$status,$done,$total FROM chat_messages
                WHERE peer_id=$peer AND resource_id=$resource AND outgoing=0
                ON CONFLICT(peer_id,message_id) DO UPDATE SET state=excluded.state,done=excluded.done,total=excluded.total
                """, "$peer", job.PeerId, "$resource", job.ResourceId, "$status", job.Status,
                "$done", job.DownloadedBytes, "$total", job.TotalBytes);
            if (job.Library == null) receipt.ExecuteNonQuery();
            if (job.Status == "已完成")
            {
                using var clear = Cmd(db, "DELETE FROM download_files WHERE job=$job", "$job", job.Id);
                clear.ExecuteNonQuery();
            }
        }
    }

    public void RemoveDownload(string id)
    {
        lock (gate)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var command = Cmd(db, """
                DELETE FROM download_files WHERE job=$id;
                DELETE FROM server_downloads WHERE job=$id;
                DELETE FROM downloads WHERE id=$id;
                """, "$id", id);
            command.Transaction = transaction;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }
}
