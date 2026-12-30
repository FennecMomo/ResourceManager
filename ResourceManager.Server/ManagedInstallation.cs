using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using ResourceManager.Core;
using Microsoft.Data.Sqlite;

namespace ResourceManager.Server;

// The same marker and command line identify the installation for updates and recovery.
// Do not infer an installation from an EXE name or from an open TCP port.
internal sealed record ManagedInstallation(string Root, string Config, ServerRuntimeOptions Options)
{
    public string Folder => Path.Combine(Root, "recovery");
    public string Current => Path.Combine(Root, "current");
    public string Program => Path.Combine(Current, ServerUpdateArchive.ProgramName);
    public string Guardian => Path.Combine(Folder, $"ResourceManager.Guard-{Options.Version}.exe");
    public string PauseFile => Path.Combine(Folder, "paused");
    public string StateFile => Path.Combine(Folder, "status.json");
    public string RestartFile => Path.Combine(Folder, "restarts.json");
    public string Updates => Path.Combine(Root, "updates");
    public bool Paused => File.Exists(PauseFile);
    public string Stamp => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Options)));

    internal static bool Matches(ServerRuntimeOptions options, string[] args)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        if (!OperatingSystem.IsWindows() || current.Name != "current" || current.Parent is null ||
            Path.GetFileName(Environment.ProcessPath) != ServerUpdateArchive.ProgramName ||
            args is not ["--config", _] || !Path.IsPathFullyQualified(args[1])) return false;
        var marker = Path.Combine(current.Parent.FullName, "managed-v1");
        return File.Exists(marker) && File.ReadAllText(marker).Equals(args[1], StringComparison.OrdinalIgnoreCase) &&
               !Path.GetFullPath(options.DataDirectory).StartsWith(current.FullName.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public static ManagedInstallation? Resolve(ServerRuntimeOptions options, string[] args) =>
        Matches(options, args) ? new(ServerConfiguration.InstallRoot, args[1], options) : null;

    private FileStream? Lease(string name)
    {
        var folder = Directory.CreateDirectory(Folder);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("守护目录不可使用重解析点。");
        try { return new FileStream(Path.Combine(Folder, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    public FileStream? AcquireServer() => Lease("server.lock");
    public FileStream? AcquireGuard() => Lease("watchdog.lock");

    public bool Switching()
    {
        var record = Path.Combine(Updates, "status.json");
        if (!File.Exists(record)) return false;
        return ServerUpdates.ReadStatus(Updates)?.State is null or "restarting";
    }

    public bool SameConfiguration() =>
        File.ReadAllText(Path.Combine(Root, "managed-v1")).Equals(Config, StringComparison.OrdinalIgnoreCase) &&
        ServerConfiguration.Load(["--config", Config], Options.Version, Root) == Options;

    // New installations may have no uploads directory until their first upload.
    public bool StorageAvailable(string id)
    {
        var workspace = Path.Combine(Options.DataDirectory, "workspace.db");
        if (!File.Exists(workspace) || ServerStore.ReadInstallationIdentity(Options.DataDirectory).Id != id) return false;
        if (Directory.Exists(Options.UploadDirectory)) return true;
        if (Options.UploadDirectory is not { } path || !Directory.Exists(Path.GetPathRoot(path))) return false;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = workspace, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT EXISTS(SELECT 1 FROM stored_resources) OR EXISTS(SELECT 1 FROM git_projects) OR EXISTS(SELECT 1 FROM websites WHERE json_extract(json,'$.release') IS NOT NULL)";
        return Convert.ToInt32(query.ExecuteScalar()) == 0;
    }

    // Verify actual persisted identity before launch. Creating an empty store is never a recovery.
    public string? BlockedReason(string id)
    {
        if (Paused) return "maintenance";
        if (Switching()) return "updating";
        if (!SameConfiguration()) return "configuration-changed";
        if (!File.Exists(Path.Combine(Options.DataDirectory, "workspace.db")) ||
            ServerStore.ReadInstallationIdentity(Options.DataDirectory).Id != id) return "identity-mismatch";
        if (!StorageAvailable(id)) return "storage-unavailable";
        using var lease = AcquireServer();
        if (lease == null) return "other-instance";
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(p => p.Port == Options.ApiPort || p.Port == Options.AdminPort)) return "port-in-use";
        if (ServerPackage.VerifyDirectory(Current, true).Version != Options.Version) return "version-changed";
        return null;
    }

    public static bool MatchesProcess(Process process, string path, long started) =>
        !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started &&
        string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase);

    public void EnsureWorker()
    {
        var signed = ServerUpdateArchive.Confirm(File.ReadAllBytes(Path.Combine(Current, "update.json")),
            File.ReadAllBytes(Path.Combine(Current, "update.sig")));
        if (signed.Version != Options.Version) throw new InvalidDataException("服务端清单版本不符。");
        var entry = signed.Files.Single(x => x.Path == ServerUpdateArchive.ProgramName);
        bool Matches(string path)
        {
            if (!File.Exists(path) || new FileInfo(path).Length != entry.Size ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
            using var file = File.OpenRead(path);
            return string.Equals(Convert.ToHexString(SHA256.HashData(file)), entry.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        if (Matches(Guardian)) return;
        var tmp = Guardian + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(Program, tmp);
            if (!Matches(tmp)) throw new InvalidDataException("守护程序与发布清单不符。");
            File.Move(tmp, Guardian, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public static void Write<T>(string path, T record)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(record, WorkspaceProtocol.Json));
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    public static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 65536) throw new InvalidDataException("监测记录超出限制。");
        return JsonSerializer.Deserialize<T>(file, WorkspaceProtocol.Json) ?? throw new InvalidDataException("监测记录为空。");
    }
}
