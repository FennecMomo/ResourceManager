using System.IO;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    // Validate the actual single file through the same storage, permissions and updater used in the office.
    // Both devices and the signed server are isolated here. Never join the production workspace.
    private static async Task CheckOfficeRelease(string root, string exe, string server)
    {
        using var expires = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = expires.Token;
        var file = new FileInfo(Path.GetFullPath(exe));
        var version = typeof(MainWindow).Assembly.GetName().Version!;
        version = new(version.Major, version.Minor, version.Build);
        Require(file.Name == "ResourceManager.exe" && file.Length <= UpdateClient.MaxPackageBytes, "single-file client with update filename");
        MainWindow.ValidateServerUpdateFile(file.FullName, version);
        var hash = await SoftwareUpdate.FileDigestAsync(file.FullName, ct);
        await using var host = await WebsiteReleaseHost.Start(Path.Combine(root, "office"), Path.GetFullPath(server));
        Require(new Uri(host.Address).IsLoopback, "isolated workspace");
        var publisher = new NodeStore(Path.Combine(root, "sender"));
        var recipient = new NodeStore(Path.Combine(root, "receiver"));
        using var a = new WorkspaceClient(publisher, version.ToString());
        using var b = new WorkspaceClient(recipient, "1.18.2");
        var info = await a.InspectAsync(host.Address, ct);
        var binding = new ServerBinding(Guid.NewGuid().ToString("N"), info.Name, host.Address, info.ServerId, info.PublicKey, "测试", null, null);
        publisher.SaveServerBinding(binding);
        recipient.SaveServerBinding(binding);
        var sa = await a.JoinAsync(binding, ct);
        var sb = await b.JoinAsync(binding, ct);
        var sender = publisher.GetSettings().Profile.DeviceId;
        var uploads = new WorkspaceUploadManager(publisher, a);
        var job = uploads.Create(binding, file.FullName, GroupAccess.Private, []);
        await uploads.RunAsync(job.Id, binding, () => sa, null, ct);
        var stored = await a.GetStoredStateAsync(binding, sa, job.Id, ct);
        Require(stored.Spec.Update?.Version == version.ToString() && stored.Spec.Update.Size == file.Length &&
            hash.Equals(stored.Spec.Update.Sha256, StringComparison.OrdinalIgnoreCase), "stored version, length and digest match build");
        Require(!(await b.CatalogsAsync(binding, sb, ct)).Any(owner => owner.Updates.Any(p => p.ResourceId == job.Id)),
            "private staging package is invisible to other clients");
        Require(await a.StoredPermissionAsync(binding, sa, job.Id, new(GroupAccess.Public, []), ct), "publish verified package to workspace");
        await a.LeaveAsync(binding, sa, ct);
        var catalog = (await b.CatalogsAsync(binding, sb, ct)).Single(c => c.Owner == sender);
        var package = catalog.Updates.Single(p => p.ResourceId == job.Id);
        Require(!catalog.Online && catalog.Catalog.Resources.Single(r => r.Id == job.Id).ServerStored,
            "second device discovers the update after the publisher disconnects");
        using var client = new UpdateClient(recipient.DataDirectory);
        using var transport = new WorkspaceResourceClient(recipient, b, binding, () => sb, sender, serverStored: true);
        var copy = await client.DownloadAsync(package, new PeerInfo(sender, "", 0, "发布设备", null, null), transport, null, ct);
        MainWindow.ValidateServerUpdateFile(copy, version);
        Require(file.Length == new FileInfo(copy).Length && hash == await SoftwareUpdate.FileDigestAsync(copy, ct),
            $"recipient verified Windows x64 update v{version}, {file.Length} bytes, SHA-256 {hash}");
        await b.LeaveAsync(binding, sb, ct);
    }
}
