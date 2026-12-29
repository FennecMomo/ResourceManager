using System.Diagnostics;
using System.IO.Compression;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    // Takes a trusted BidDesk test build implementing --rm-register and --rm-update.
    private static async Task CheckSoftwareInterop(string root, MainWindow window, MainWindow.ServerTabRow row,
        WorkspaceClient client, NodeStore store, string oldInstall, string signedZip, SoftwareClock clock)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        var source = Path.GetFullPath(oldInstall);
        if (File.Exists(source)) source = Path.GetDirectoryName(source)!;
        var input = Path.Combine(source, "BidDesk.exe");
        var zip = Path.GetFullPath(signedZip);
        var version = SoftwareUpdate.ReadVersion(input);
        var beforeHash = await SoftwareUpdate.FileDigestAsync(input, ct);
        var zipHash = await SoftwareUpdate.FileDigestAsync(zip, ct);
        var length = new FileInfo(zip).Length;
        var customLog = Environment.GetEnvironmentVariable("RM_SOFTWARE_INTEROP_LOG");
        var log = string.IsNullOrEmpty(customLog) ? Path.Combine(Output, "software-interop.log") : Path.GetFullPath(customLog);
        using var evidence = new StreamWriter(new FileStream(log, string.IsNullOrEmpty(customLog) ? FileMode.Create : FileMode.CreateNew,
            FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
            { AutoFlush = true };
        void Note(string s)
        {
            evidence.WriteLine($"{DateTimeOffset.Now:O} {s}");
            Console.WriteLine(s);
        }
        Require(new Uri(row.Address).IsLoopback && !window.IsVisible && store.DataDirectory.StartsWith(root + Path.DirectorySeparatorChar),
            "only temporary client and loopback resource library");
        Note($"source {version} sha256 {beforeHash}, zip {length} bytes sha256 {zipHash}");
        Require(Directory.Exists(Path.Combine(source, "Web")) && File.Exists(Path.Combine(source, "Agent", "BidDesk.Mcp.exe")),
            "old application folder contains its companion files");
        static void CopyTree(DirectoryInfo input, string destination)
        {
            if (input.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("linked source directory");
            Directory.CreateDirectory(destination);
            foreach (var f in input.EnumerateFiles())
            {
                if (f.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("linked source file");
                f.CopyTo(Path.Combine(destination, f.Name));
            }
            foreach (var child in input.EnumerateDirectories()) CopyTree(child, Path.Combine(destination, child.Name));
        }
        var instance = Path.Combine(root, "标书 工作目录");
        var sibling = Path.Combine(root, "另一份标书");
        CopyTree(new DirectoryInfo(source), instance);
        CopyTree(new DirectoryInfo(source), sibling);
        var exe = Path.Combine(instance, "BidDesk.exe");
        var otherExe = Path.Combine(sibling, "BidDesk.exe");
        var cache = Directory.CreateDirectory(Path.Combine(root, "app-cache")).FullName;
        Environment.SetEnvironmentVariable("RESOURCEMANAGER_CLIENT_PID", Environment.ProcessId.ToString());
        Environment.SetEnvironmentVariable("BIDDESK_UPDATE_ROOT", cache);
        Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", Path.Combine(root, "extracted"));
        const string name = "标书填报客户端";
        const string notes = "隔离验证签名版本与无窗口更新";
        // A metadata-only baseline is never installed. Publish the actual signed candidate
        // only after the registration process exits and RM has finished its first check.
        var baseline = Path.Combine(root, $"BidDesk-{version}-win-x64.zip");
        using (var first = ZipFile.Open(baseline, ZipArchiveMode.Create))
        using (var output = new StreamWriter(first.CreateEntry("installed-version.txt").Open())) output.Write(version);
        var item = await client.PublishLibraryAsync(row.Binding, () => row.Session, null, name, "其他", "基线", baseline, null, ct);
        var id = SoftwareUpdate.IdFor("BidDesk", exe);
        var initial = new SoftwareUpdate(id, "BidDesk", exe, name, row.Binding.ServerId, item.Id, name, version, "automatic", beforeHash);
        Require(initial.Select(item).Version == Version.Parse(version) && !SoftwareInstall.Running(initial),
            "server baseline matches old installation and application is closed");
        var manager = window.Software;
        var bytes = new HashSet<long>();
        var jobs = new HashSet<string>();
        var phases = new List<string>();
        var checkpoint = -1;
        var installs = 0;
        var previous = manager.Changed;
        manager.Changed = () =>
        {
            previous?.Invoke();
            var entry = manager.All.SingleOrDefault(r => r.InstanceId == id);
            if (entry == null) return;
            if (entry.JobId != null) jobs.Add(entry.JobId);
            if (entry.State == "downloading") bytes.Add(entry.DownloadedBytes);
            var progress = (int)(entry.DownloadedBytes * 4 / Math.Max(1, entry.TotalBytes));
            if (phases.LastOrDefault() != entry.State || checkpoint != progress)
            {
                if (entry.State == "installing" && phases.LastOrDefault() != entry.State) installs++;
                checkpoint = progress;
                phases.Add(entry.State);
                Note($"{entry.State} {entry.DownloadedBytes}/{entry.TotalBytes} {entry.Message}");
            }
        };

        window.StartSoftwareCenter();
        var registration = Path.Combine(root, "registration.json");
        var result = Path.Combine(root, "registered.json");
        await File.WriteAllTextAsync(registration, JsonSerializer.Serialize(new
        {
            protocol = 1, command = "register", appId = "BidDesk", exePath = exe, displayName = name,
            resourceName = name, serverIdentity = row.Binding.ServerId, itemId = item.Id, resultPath = result
        }), ct);
        using (var process = Process.Start(new ProcessStartInfo(exe)
               {
                   UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = instance,
                   ArgumentList = { "--rm-register", registration }
               })!)
        {
            await process.WaitForExitAsync(ct);
            var ack = ReadMcp(await File.ReadAllTextAsync(result, ct));
            if (process.ExitCode != 0 || !ack.GetProperty("success").GetBoolean())
                throw new InvalidOperationException("BidDesk registration failed: " + ack.GetProperty("error").GetString());
            Require(ack.GetProperty("data").GetProperty("instanceId").GetString() == id,
                "registration acknowledged by isolated manager with directory-specific ID");
        }
        await Until(() => !manager.Busy(id));
        Require(manager.All.Single().State == "current" && !SoftwareInstall.Running(initial) && jobs.Count == 0,
            "registration process exited before a newer package exists");
        Note("registration process exited, initial check current, no application running or download pending");
        item = await client.PublishLibraryAsync(row.Binding, () => row.Session, item, name, "其他", notes, zip, null, ct);
        var target = initial.Select(item).Version;
        Require(target > Version.Parse(version) && !SoftwareInstall.Running(initial), "released candidate while BidDesk is closed");
        Note("signed candidate published, advancing only test clock by 16 minutes for scheduled check");
        clock.Now = clock.Now.AddMinutes(16);
        // Wait for the real dispatcher timer. No check, prepare or install command is sent.
        SoftwareUpdate final;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            final = manager.All.Single(r => r.InstanceId == id);
            if (final.State is "installed" or "failed" or "rolledBack" or "offline") break;
            await Task.Delay(100, ct);
        }
        Require(final.State == "installed" && final.InstalledVersion == target.ToString(4) &&
            SoftwareUpdate.ReadVersion(exe) == final.InstalledVersion, "signed installation reported and file version re-read");
        Require(bytes.Any(value => value > 0 && value < length) && final.DownloadedBytes == length &&
            final.TotalBytes == length && final.ReleaseNotes == notes && installs == 1 && jobs.Count == 1,
            "real intermediate progress, release notes, single download and single installation");
        Require(!final.RestartAfterInstall && !SoftwareInstall.Running(final) && !window.IsVisible,
            "background update leaves the application closed");
        Require(SoftwareUpdate.ReadVersion(otherExe) == version && await SoftwareUpdate.FileDigestAsync(otherExe, ct) == beforeHash &&
            await SoftwareUpdate.FileDigestAsync(input, ct) == beforeHash && await SoftwareUpdate.FileDigestAsync(zip, ct) == zipHash,
            "sibling and original test inputs unchanged");
        var persisted = new NodeStore(store.DataDirectory).SoftwareUpdates().Single();
        Require(persisted.InstanceId == id && persisted.InstalledVersion == target.ToString(4) && persisted.State == "installed",
            "verified result persisted");
        await manager.RequestAsync(new(1, "check", id), null, ct);
        await Until(() => !manager.Busy(id));
        Require(manager.All.Single().State == "current" && installs == 1 && jobs.Count == 1, "manual recheck current, no reinstallation");
        Note($"PASS {version} -> {target.ToString(4)}, progress samples {bytes.Count}, downloads {jobs.Count}, installs {installs}, sibling {version}, closed");
    }
}
