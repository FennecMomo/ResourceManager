using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ResourceManager.Core;

// Local registrations are independent of the resource item's revision and the RM client updater.
public sealed record SoftwareRequest(int Protocol, string Command, string? InstanceId = null, string? AppId = null,
    string? ExePath = null, string? DisplayName = null, string? ResourceName = null, string? ServerIdentity = null,
    string? ItemId = null, string? Policy = null, bool RestartAfterInstall = false);

public sealed record SoftwareUpdate(string InstanceId, string AppId, string ExePath, string DisplayName,
    string ServerIdentity, string ItemId, string ResourceName, string InstalledVersion, string Policy,
    string ExeHash)
{
    public string State { get; init; } = "idle";
    public string? LatestVersion { get; init; }
    public string ReleaseNotes { get; init; } = "";
    public long DownloadedBytes { get; init; }
    public long TotalBytes { get; init; }
    public string? JobId { get; init; }
    public string? UpdateId { get; init; }
    public string? Storage { get; init; }
    public int ResourceVersion { get; init; }
    public string? PackageName { get; init; }
    public string? PackageHash { get; init; }
    public string? AttemptId { get; init; }
    public string Message { get; init; } = "";
    public DateTimeOffset? LastCheckedUtc { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public bool RestartAfterInstall { get; init; }
    public string Intent { get; init; } = "auto";
    public bool AutoInstall => Policy == "automatic";
    public bool AutoDownload => Policy is "automatic" or "download";
    public bool WantsInstall => Intent == "install" || Intent == "auto" && AutoInstall;
    public bool WantsDownload => WantsInstall || Intent == "prepare" || Intent == "auto" && AutoDownload;
    public string InstallRoot => Path.GetDirectoryName(ExePath)!;

    public object Snapshot(bool managed = true) => new
    {
        InstanceId, AppId, ExePath, DisplayName, ServerIdentity, ItemId, ResourceName, managed,
        Policy, AutoDownload, AutoInstall, RestartAfterInstall, State, InstalledVersion, LatestVersion, ReleaseNotes,
        DownloadedBytes, TotalBytes, JobId, UpdateId, Message, LastCheckedUtc
    };

    public static string ValidPolicy(string? policy) => policy is "automatic" or "download" or "notify" or "paused"
        ? policy : throw new ArgumentException("invalid_policy");

    public static string CanonicalExe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl) ||
            path.StartsWith(@"\\") || path.StartsWith("//") || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("invalid_executable");
        var exe = Path.GetFullPath(path);
        if (exe.StartsWith(@"\\") || exe[2..].Contains(':')) throw new ArgumentException("invalid_executable");
        return exe;
    }

    public static string IdFor(string? appId, string? exePath)
    {
        var exe = CanonicalExe(exePath);
        if (appId is not { Length: >= 1 and <= 80 } || !Regex.IsMatch(appId, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]*\z") ||
            !Path.GetFileNameWithoutExtension(exe).Equals(appId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("invalid_app_id");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            (appId + "\n" + Path.GetDirectoryName(exe)).ToUpperInvariant())));
    }

    public static void RequirePhysicalFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("文件缺失或为链接，请核对安装位置。");
        for (var dir = file.Directory; dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("更新目录不能经过链接。");
    }

    public static string ReadVersion(string exe)
    {
        RequirePhysicalFile(exe);
        var info = FileVersionInfo.GetVersionInfo(exe);
        if (info.FileVersion == null) throw new InvalidDataException("无法读取已安装的软件版本。");
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart).ToString(4);
    }

    public static async Task<string> FileDigestAsync(string file, CancellationToken ct)
    {
        RequirePhysicalFile(file);
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
    }

    public static async Task<SoftwareUpdate> RegisterAsync(SoftwareRequest r, string callerExe, CancellationToken ct)
    {
        var exe = CanonicalExe(r.ExePath ?? callerExe);
        if (!exe.Equals(CanonicalExe(callerExe), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("caller_mismatch");
        var id = IdFor(r.AppId, exe);
        if (r.ResourceName is not { Length: > 0 and <= 160 } || r.ResourceName.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(r.ResourceName) || r.DisplayName?.Length > 160 || r.DisplayName?.Any(char.IsControl) == true ||
            !Guid.TryParseExact(r.ServerIdentity, "N", out var server) || !Guid.TryParseExact(r.ItemId, "N", out var item))
            throw new ArgumentException("invalid_software_registration");
        var installed = ReadVersion(exe);
        var hash = await FileDigestAsync(exe, ct).ConfigureAwait(false);
        return new(id, r.AppId!, exe, string.IsNullOrWhiteSpace(r.DisplayName) ? r.ResourceName : r.DisplayName,
            server.ToString("N"), item.ToString("N"), r.ResourceName, installed, ValidPolicy(r.Policy ?? "automatic"), hash);
    }

    public SoftwareOffer Select(LibraryItem item)
    {
        if (item.Id != ItemId || item.Name != ResourceName) throw new InvalidOperationException("更新资源的编号或名称不匹配。");
        var prefix = AppId + "-";
        const string suffix = "-win-x64.zip";
        var candidates = new List<SoftwareOffer>();
        foreach (var file in item.Versions)
        {
            if (file.Kind != ResourceKind.File || file.FileName.Length <= prefix.Length + suffix.Length ||
                !file.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !file.FileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var value = file.FileName[prefix.Length..^suffix.Length];
            if (!Version.TryParse(value, out var version) || version.Revision < 0 || version.ToString(4) != value) continue;
            candidates.Add(new(version, file));
        }
        var best = candidates.OrderByDescending(x => x.Version).ThenByDescending(x => x.File.Number).FirstOrDefault()
            ?? throw new InvalidDataException("资源中没有适用于这个软件的 Windows x64 更新包。");
        if (best.File.Bytes <= 0 || best.File.Bytes > UpdateClient.MaxPackageBytes)
            throw new InvalidDataException("软件更新包大小无效。");
        return best;
    }
}

public sealed record SoftwareOffer(Version Version, LibraryVersion File);

public sealed partial class NodeStore
{
    public SoftwareUpdate[] SoftwareUpdates()
    {
        using var db = Open();
        using var command = Cmd(db, "SELECT json FROM software_updates ORDER BY rowid");
        using var reader = command.ExecuteReader();
        var rows = new List<SoftwareUpdate>();
        while (reader.Read())
        {
            var item = JsonSerializer.Deserialize<SoftwareUpdate>(reader.GetString(0));
            if (item is not null && SoftwareUpdate.IdFor(item.AppId, item.ExePath) == item.InstanceId) rows.Add(item);
        }
        return rows.ToArray();
    }

    public void SaveSoftwareUpdate(SoftwareUpdate row)
    {
        if (row.InstanceId != SoftwareUpdate.IdFor(row.AppId, row.ExePath)) throw new InvalidDataException("无效的软件安装标识。");
        using var db = Open();
        using var cmd = Cmd(db, """
            INSERT INTO software_updates(id,path,json) VALUES($id,$path,$data)
            ON CONFLICT(id) DO UPDATE SET json=excluded.json
            """, "$id", row.InstanceId, "$path", row.ExePath, "$data", JsonSerializer.Serialize(row));
        cmd.ExecuteNonQuery();
    }

    public void ForgetSoftwareUpdate(string id)
    {
        using var db = Open();
        using var cmd = Cmd(db, "DELETE FROM software_updates WHERE id=$id", "$id", id);
        cmd.ExecuteNonQuery();
    }
}
