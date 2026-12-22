using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using ResourceManager.Core;
using ResourceManager.Server;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ResourceManager.Tests;

public sealed class PeerIntegrationTests
{
    [Fact]
    public async Task PublishedResourceManagerExecutable_BecomesVerifiedLocalUpdateSource()
    {
        using var space = new TestSpace();
        var receiver = new NodeStore(space.PathFor("receiver"));
        var publisher = new NodeStore(space.PathFor("publisher"));
        var publishedPath = space.PathFor("published", "ResourceManager.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(publishedPath)!);
        File.Copy(Environment.ProcessPath!, publishedPath);
        var published = publisher.AddResource(publishedPath, PublishMode.Reference);
        publisher.AddResource(space.Write("ResourceManager-not-an-update.txt", "ignore"), PublishMode.Reference);
        var port = FreePort();
        publisher.SaveSettings("发布更新的电脑", null, port, true);
        await using var node = new PeerNode(publisher);
        await node.StartAsync(port, "127.0.0.1");
        using var client = new PeerClient(receiver);
        var peer = await client.ConnectAsync("127.0.0.1", port);

        var update = await client.GetSharedUpdateAsync(peer);

        Assert.NotNull(update);
        Assert.Equal(published.Id, update.ResourceId);
        var fileVersion = FileVersionInfo.GetVersionInfo(publishedPath);
        Assert.StartsWith(update.Version, fileVersion.ProductVersion!, StringComparison.Ordinal);
        Assert.Equal(new FileInfo(publishedPath).Length, update.Size);
        await using (var source = File.OpenRead(publishedPath))
            Assert.Equal(Convert.ToHexString(await SHA256.HashDataAsync(source)).ToLowerInvariant(), update.Sha256);

        using var updateClient = new UpdateClient(receiver.DataDirectory);
        var downloaded = await updateClient.DownloadAsync(update, peer, client);
        Assert.Equal(File.ReadAllBytes(publishedPath), File.ReadAllBytes(downloaded));
        var group = publisher.SaveResourceGroup("受限更新源"); publisher.MoveResourceToGroup(published.Id, group.Id);
        publisher.SetGroupPermission(group.Id, GroupAccess.Private, []);
        Assert.Null(await client.GetSharedUpdateAsync(peer));
        publisher.SetGroupPermission(group.Id, GroupAccess.AllowList, [receiver.GetSettings().Profile.DeviceId]);
        Assert.NotNull(await client.GetSharedUpdateAsync(peer));
        using var legacy = new HttpClient();
        Assert.Equal(HttpStatusCode.NotFound, (await legacy.GetAsync($"http://127.0.0.1:{port}/api/v1/updates/latest")).StatusCode);
    }

    [Fact]
    public async Task LanDiscovery_FindsAnotherRunningDevice()
    {
        using var space = new TestSpace();
        var scannerStore = new NodeStore(space.PathFor("scanner"));
        var responderStore = new NodeStore(space.PathFor("responder"));
        responderStore.SaveSettings("设计部电脑", null, 40123, true);
        var discoveryPort = FreeUdpPort();
        await using var responder = new LanDiscoveryService(responderStore, discoveryPort);
        await using var scanner = new LanDiscoveryService(scannerStore, discoveryPort);
        await responder.StartAsync();

        var peers = await scanner.DiscoverAsync(TimeSpan.FromSeconds(2),
            broadcastAddresses: [IPAddress.Loopback]);

        var peer = Assert.Single(peers);
        Assert.Equal(responderStore.GetSettings().Profile.DeviceId, peer.DeviceId);
        Assert.Equal("设计部电脑", peer.Nickname);
        Assert.Equal("127.0.0.1", peer.Ip);
        Assert.Equal(40123, peer.Port);
    }

    [Fact]
    public async Task LanServerUpdateDiscoveryDoesNotAddPeersOrExposeOrdinaryFiles()
    {
        using var space = new TestSpace();
        var store = new NodeStore(space.PathFor("publisher"));
        var port = FreePort();
        store.SaveSettings("发布电脑", null, port, true);
        var ordinary = store.AddResource(space.Write("archive.zip", "not an update"), PublishMode.Reference);
        var invalid = store.AddResource(space.Write("ResourceManager.Server-99.0.0-win-x64.zip", "not signed"), PublishMode.Reference);
        var discoveryPort = FreeUdpPort();
        await using var responder = new LanDiscoveryService(store, discoveryPort);
        await using var node = new PeerNode(store);
        await node.StartAsync(port, "127.0.0.1");
        await responder.StartAsync();
        var peer = Assert.Single(await LanDiscoveryService.DiscoverUpdatePublishersAsync(
            "server", "办公室", 37644, default, discoveryPort, [IPAddress.Loopback]));
        Assert.Equal(store.GetSettings().Profile.DeviceId, peer.DeviceId);
        Assert.Equal(port, peer.Port);
        Assert.Null(await LanServerRelease.ProbeAsync(peer, default));
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        foreach (var id in new[] { ordinary.Id, invalid.Id, "../updates" })
        {
            using var result = await client.GetAsync(ServerUpdatePublisher.Endpoint + "?id=" + id);
            Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        }
        using var catalog = await client.GetAsync("/api/v1/resources");
        Assert.Equal(HttpStatusCode.Forbidden, catalog.StatusCode);
        Assert.Empty(store.GetPeers());
    }

    // Pass an actual signed Windows ZIP when verifying a release. No signing credential is used by the tests.
    public sealed class SignedServerPackageFactAttribute : FactAttribute
    {
        public SignedServerPackageFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RM_TEST_SERVER_PACKAGE")))
                Skip = "Set RM_TEST_SERVER_PACKAGE to a signed Windows x64 server ZIP.";
        }
    }

    [SignedServerPackageFact]
    public async Task LanServerUpdateUsesSignedVersionAndRechecksGroupBeforeDownload()
    {
        using var space = new TestSpace();
        var store = new NodeStore(space.PathFor("publisher"));
        var port = FreePort();
        store.SaveSettings("发布电脑", null, port, true);
        var source = Environment.GetEnvironmentVariable("RM_TEST_SERVER_PACKAGE")!;
        var file = space.PathFor("ResourceManager.Server-99.0.0-win-x64.zip");
        File.Copy(source, file);
        var published = store.AddResource(file, PublishMode.Reference);
        store.AddResource(space.Write("ResourceManager.Server-100.0.0-win-x64.zip", "invalid"), PublishMode.Reference);
        var peer = new DiscoveredPeer(store.GetSettings().Profile.DeviceId, "127.0.0.1", port, "发布电脑");
        await using var node = new PeerNode(store);
        await node.StartAsync(port, "127.0.0.1");
        var release = Assert.IsType<LanServerRelease>(await LanServerRelease.ProbeAsync(peer, default));
        using (var archive = System.IO.Compression.ZipFile.OpenRead(source))
            Assert.Equal(ServerPackage.Inspect(archive).Version, release.Version.ToString());
        Assert.Equal(published.Id, release.Package.ResourceId);
        var copy = space.PathFor("download.zip");
        await release.DownloadAsync(copy, default);
        using (var original = File.OpenRead(source))
        using (var downloaded = File.OpenRead(copy))
            Assert.Equal(await SHA256.HashDataAsync(original), await SHA256.HashDataAsync(downloaded));
        Assert.Throws<InvalidDataException>(() => ServerPackage.Extract(copy, space.PathFor("staged"), "0.0.1", [0]));
        var group = store.SaveResourceGroup("内部");
        store.MoveResourceToGroup(published.Id, group.Id);
        store.SetGroupPermission(group.Id, GroupAccess.Private, []);
        Assert.Null(await LanServerRelease.ProbeAsync(peer, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => release.DownloadAsync(space.PathFor("forbidden.zip"), default));
        store.SetGroupPermission(group.Id, GroupAccess.Public, []);
        Assert.NotNull(await LanServerRelease.ProbeAsync(peer, default));
        store.RemoveResource(published.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => release.DownloadAsync(space.PathFor("removed.zip"), default));
        Assert.Empty(store.GetPeers());
    }

    [Fact]
    public void RemovingDownload_DeletesPartialData_ButKeepsCompletedFile()
    {
        using var space = new TestSpace();
        var store = new NodeStore(space.PathFor("store"));
        using var client = new PeerClient(store);
        var downloads = new DownloadManager(store, client);

        var partialTarget = space.PathFor("output", "partial.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(partialTarget)!);
        File.WriteAllText(partialTarget + ".rm-part", "partial");
        File.WriteAllText(partialTarget + ".rm-etag", "tag");
        var partial = new DownloadJob("partial", "peer", "resource", "partial.zip", ResourceKind.File,
            partialTarget, "已暂停", 7, 100, null);
        store.SaveDownload(partial);
        store.SaveDownloadFile(partial.Id, "", new(null, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("partial"u8)), "tag"));
        downloads.RemoveJob(partial.Id, true);
        Assert.Null(store.GetDownload(partial.Id));
        Assert.False(File.Exists(partialTarget + ".rm-part"));
        Assert.False(File.Exists(partialTarget + ".rm-etag"));

        var completedTarget = space.Write("completed.zip", "complete");
        var completed = new DownloadJob("completed", "peer", "resource", "completed.zip", ResourceKind.File,
            completedTarget, "已完成", 8, 8, null);
        store.SaveDownload(completed);
        downloads.RemoveJob(completed.Id, false);
        Assert.Null(store.GetDownload(completed.Id));
        Assert.True(File.Exists(completedTarget));

        var folderTarget = space.PathFor("folder-download");
        Directory.CreateDirectory(folderTarget);
        File.WriteAllText(Path.Combine(folderTarget, "received.txt"), "partial folder");
        var folder = new DownloadJob("folder", "peer", "resource", "folder-download", ResourceKind.Folder,
            folderTarget, "已中断", 14, 100, null);
        store.SaveDownload(folder);
        downloads.RemoveJob(folder.Id, true);
        Assert.Null(store.GetDownload(folder.Id));
        Assert.Equal("partial folder", File.ReadAllText(Path.Combine(folderTarget, "received.txt")));
    }

    [Fact]
    public async Task Peers_ExchangeCatalog_AndDownloadFileAndFolder()
    {
        using var space = new TestSpace();
        var a = new NodeStore(space.PathFor("a"));
        var b = new NodeStore(space.PathFor("b"));
        var aFile = space.Write("a-public.txt", "来自 A");
        var bFile = space.Write("b-public.txt", "来自 B");
        var folder = space.PathFor("source-folder");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        Directory.CreateDirectory(Path.Combine(folder, "empty"));
        File.WriteAllText(Path.Combine(folder, "nested", "readme.txt"), "文件夹内容");
        a.AddResource(aFile, PublishMode.Reference);
        var sharedFile = b.AddResource(bFile, PublishMode.Reference);
        var sharedFolder = b.AddResource(folder, PublishMode.Copy);
        var portA = FreePort();
        var portB = FreePort();
        a.SaveSettings("甲", null, portA, true);
        b.SaveSettings("乙", null, portB, true);
        await using var nodeA = new PeerNode(a);
        await using var nodeB = new PeerNode(b);
        await nodeA.StartAsync(portA, "127.0.0.1");
        await nodeB.StartAsync(portB, "127.0.0.1");
        using var clientA = new PeerClient(a);
        using var clientB = new PeerClient(b);
        var peerB = await clientA.ConnectAsync("127.0.0.1", portB);
        Assert.Equal("乙", peerB.Nickname);
        Assert.Equal("甲", b.GetPeers().Single().Nickname);
        var bCatalog = await clientA.GetResourcesAsync(peerB);
        Assert.Equal(2, bCatalog.Count);
        Assert.Contains(bCatalog, r => r.Id == sharedFile.Id && r.Available);
        Assert.Contains(bCatalog, r => r.Id == sharedFolder.Id && r.Kind == ResourceKind.Folder && r.Available);
        Assert.Single(await clientB.GetResourcesAsync(b.GetPeers().Single()));

        var downloads = new DownloadManager(a, clientA);
        var output = space.PathFor("output");
        var fileJob = downloads.CreateJob(peerB, bCatalog.Single(r => r.Id == sharedFile.Id), output);
        await downloads.RunAsync(fileJob.Id);
        Assert.Equal("来自 B", File.ReadAllText(fileJob.TargetPath));
        var folderJob = downloads.CreateJob(peerB, bCatalog.Single(r => r.Id == sharedFolder.Id), output);
        await downloads.RunAsync(folderJob.Id);
        Assert.Equal("文件夹内容", File.ReadAllText(Path.Combine(folderJob.TargetPath, "nested", "readme.txt")));
        Assert.True(Directory.Exists(Path.Combine(folderJob.TargetPath, "empty")));
    }

    [Fact]
    public async Task ResourceNotes_TravelWithCatalog_AndEditingKeepsIdentity()
    {
        using var space = new TestSpace();
        var a = new NodeStore(space.PathFor("a"));
        var b = new NodeStore(space.PathFor("b"));
        var source = space.Write("manual.pdf", "内容");
        var published = b.AddResource(source, PublishMode.Reference);
        var portA = FreePort();
        var portB = FreePort();
        a.SaveSettings("甲", null, portA, true);
        b.SaveSettings("乙", null, portB, true);
        await using var nodeA = new PeerNode(a);
        await using var nodeB = new PeerNode(b);
        await nodeA.StartAsync(portA, "127.0.0.1");
        await nodeB.StartAsync(portB, "127.0.0.1");
        using var clientA = new PeerClient(a);
        var peerB = await clientA.ConnectAsync("127.0.0.1", portB);

        b.SetResourceNote(published.Id, "发给甲组的版本");
        var received = (await clientA.GetResourcesAsync(peerB)).Single(r => r.Id == published.Id);
        Assert.Equal("发给甲组的版本", received.Note);

        a.SaveFavorite(new Favorite(peerB.DeviceId, published.Id, published.Name, published.Kind));
        var updated = b.GetResource(published.Id)!;
        Assert.Equal(published.Id, updated.Id);
        Assert.Equal(published.PublishedUtc, updated.PublishedUtc);
        Assert.Equal(published.SourcePath, updated.SourcePath);

        b.SetResourceNote(published.Id, "");
        var cleared = (await clientA.GetResourcesAsync(peerB)).Single(r => r.Id == published.Id);
        Assert.Equal("", cleared.Note);
        var favorite = Assert.Single(a.GetFavorites());
        Assert.Equal(published.Id, favorite.ResourceId);
    }

    [Fact]
    public async Task Favorites_RemainOffline_AndWithdrawnResourceIsDistinct()
    {
        using var space = new TestSpace();
        var a = new NodeStore(space.PathFor("a"));
        var b = new NodeStore(space.PathFor("b"));
        var source = space.Write("source.txt", "初始内容");
        var reference = b.AddResource(source, PublishMode.Reference);
        var copy = b.AddResource(source, PublishMode.Copy);
        File.WriteAllText(source, "修改后的内容更长");
        var catalog = new ResourceCatalog(b).List();
        Assert.True(catalog.Single(r => r.Id == reference.Id).Size > catalog.Single(r => r.Id == copy.Id).Size);
        File.Delete(source);
        catalog = new ResourceCatalog(b).List();
        Assert.False(catalog.Single(r => r.Id == reference.Id).Available);
        Assert.True(catalog.Single(r => r.Id == copy.Id).Available);
        var portA = FreePort();
        var portB = FreePort();
        a.SaveSettings("甲", null, portA, true);
        b.SaveSettings("乙", null, portB, true);
        await using var nodeA = new PeerNode(a);
        await using var nodeB = new PeerNode(b);
        await nodeA.StartAsync(portA, "127.0.0.1");
        await nodeB.StartAsync(portB, "127.0.0.1");
        using var clientA = new PeerClient(a);
        var peerB = await clientA.ConnectAsync("127.0.0.1", portB);
        a.SaveFavorite(new Favorite(peerB.DeviceId, reference.Id, reference.Name, ResourceKind.File));
        await nodeB.StopAsync();
        Assert.Single(a.GetFavorites());
        await Assert.ThrowsAnyAsync<Exception>(() => clientA.GetResourcesAsync(peerB));
        await nodeB.StartAsync(portB, "127.0.0.1");
        b.RemoveResource(reference.Id);
        Assert.DoesNotContain(await clientA.GetResourcesAsync(peerB), r => r.Id == reference.Id);
        Assert.Single(a.GetFavorites());
        Assert.NotNull(b.GetResource(copy.Id));
    }

    [Fact]
    public async Task PartialFile_ResumesWithRange_AndTraversalIsRejected()
    {
        using var space = new TestSpace();
        var a = new NodeStore(space.PathFor("a"));
        var b = new NodeStore(space.PathFor("b"));
        var source = space.PathFor("large.bin");
        var bytes = new byte[1024 * 1024];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        var shared = b.AddResource(source, PublishMode.Reference);
        var folder = space.PathFor("folder");
        Directory.CreateDirectory(folder);
        var publishedFolder = b.AddResource(folder, PublishMode.Reference);
        Assert.Throws<ArgumentException>(() => new ResourceCatalog(b).ResolveFile(publishedFolder.Id, "../large.bin"));
        var portA = FreePort();
        var portB = FreePort();
        a.SaveSettings("甲", null, portA, true);
        b.SaveSettings("乙", null, portB, true);
        await using var nodeA = new PeerNode(a);
        await using var nodeB = new PeerNode(b);
        await nodeA.StartAsync(portA, "127.0.0.1");
        await nodeB.StartAsync(portB, "127.0.0.1");
        using var clientA = new PeerClient(a);
        var peerB = await clientA.ConnectAsync("127.0.0.1", portB);
        var resource = (await clientA.GetResourcesAsync(peerB)).Single(r => r.Id == shared.Id);
        var downloads = new DownloadManager(a, clientA);
        var job = downloads.CreateJob(peerB, resource, space.PathFor("output"));
        using (var response = await clientA.OpenFileAsync(peerB, resource.Id, "", 0, null))
        {
            response.EnsureSuccessStatusCode();
            var tag = response.Headers.ETag?.ToString();
            Assert.False(string.IsNullOrWhiteSpace(tag));
            await File.WriteAllTextAsync(job.TargetPath + ".rm-etag", tag);
            await using var input = await response.Content.ReadAsStreamAsync();
            await using var output = File.Create(job.TargetPath + ".rm-part");
            var prefix = new byte[128 * 1024];
            await input.ReadExactlyAsync(prefix);
            await output.WriteAsync(prefix);
        }
        await downloads.RunAsync(job.Id);
        Assert.Equal(bytes, File.ReadAllBytes(job.TargetPath));
        Assert.False(File.Exists(job.TargetPath + ".rm-part"));
        Assert.Equal("已完成", a.GetDownload(job.Id)?.Status);
    }

    [Fact]
    public async Task DirectoryDownload_ResumesAfterSlowPublisherEnumeratesFiles()
    {
        using var space = new TestSpace();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var receiver = new NodeStore(space.PathFor("receiver"));
        var bytes = "directory file contents"u8.ToArray();
        var modified = DateTimeOffset.UtcNow;
        var folder = new RemoteResource("folder", "shared", ResourceKind.Folder, PublishMode.Reference,
            bytes.Length, modified, true);
        var etag = new EntityTagHeaderValue("\"file-v1\"");
        string? requestedRange = null;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var publisher = builder.Build();
        publisher.MapGet("/api/v1/health", () => Results.Ok(new PeerHello("publisher", "Publisher", 1, null, ["resource-access-v1"])));
        publisher.MapGet("/api/v1/resources/folder", () => Results.Ok(folder));
        publisher.MapGet("/api/v1/resources/folder/tree", async (CancellationToken token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(9), token);
            return Results.Ok(new[] { new RemoteFile("nested/file.txt", bytes.Length, modified) });
        });
        publisher.MapGet("/api/v1/resources/folder/content", (HttpContext context) =>
        {
            requestedRange = context.Request.Headers.Range.ToString();
            return Results.File(bytes, lastModified: modified, entityTag: etag, enableRangeProcessing: true);
        });
        await publisher.StartAsync(deadline.Token);

        var peer = new PeerInfo("publisher", "127.0.0.1", new Uri(publisher.Urls.Single()).Port, "Publisher", null, null);
        receiver.UpsertPeer(peer);
        using var client = new PeerClient(receiver);
        var downloads = new DownloadManager(receiver, client);
        var job = downloads.CreateJob(peer, folder, space.PathFor("output"));
        var target = Path.Combine(job.TargetPath, "nested", "file.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllBytesAsync(target + ".rm-part", bytes[..4], deadline.Token);
        await File.WriteAllTextAsync(target + ".rm-etag", etag.ToString(), deadline.Token);

        var completed = await downloads.RunAsync(job.Id, cancellationToken: deadline.Token);

        Assert.Equal("bytes=4-", requestedRange);
        Assert.Equal("已完成", completed.Status);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, deadline.Token));
        Assert.False(File.Exists(target + ".rm-part"));
    }

    [Fact]
    public async Task Download_DoesNotCaptureCallingSynchronizationContext()
    {
        using var space = new TestSpace();
        var receiver = new NodeStore(space.PathFor("receiver"));
        var publisher = new NodeStore(space.PathFor("publisher"));
        var source = space.PathFor("background.bin");
        var bytes = new byte[2 * 1024 * 1024];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        publisher.AddResource(source, PublishMode.Reference);
        var port = FreePort();
        publisher.SaveSettings("发布者", null, port, true);
        await using var node = new PeerNode(publisher);
        await node.StartAsync(port, "127.0.0.1");
        using var client = new PeerClient(receiver);
        var peer = await client.ConnectAsync("127.0.0.1", port);
        var resource = Assert.Single(await client.GetResourcesAsync(peer));
        var downloads = new DownloadManager(receiver, client);
        var job = downloads.CreateJob(peer, resource, space.PathFor("output"));

        var previous = SynchronizationContext.Current;
        var context = new RecordingSynchronizationContext();
        Task<DownloadJob> run;
        SynchronizationContext.SetSynchronizationContext(context);
        try { run = downloads.RunAsync(job.Id); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        await run;
        Assert.Equal(0, context.PostCount);
        Assert.Equal(bytes, File.ReadAllBytes(job.TargetPath));
    }

    [Fact]
    public async Task PortConflict_ReportsFailure_WithoutStartingSecondNode()
    {
        using var space = new TestSpace();
        var port = FreePort();
        await using var first = new PeerNode(new NodeStore(space.PathFor("a")));
        await using var second = new PeerNode(new NodeStore(space.PathFor("b")));
        await first.StartAsync(port, "127.0.0.1");
        await Assert.ThrowsAnyAsync<Exception>(() => second.StartAsync(port, "127.0.0.1"));
        Assert.True(first.IsRunning);
        Assert.False(second.IsRunning);
    }

    private sealed class PauseFirst(CancellationTokenSource stop) : IProgress<DownloadJob>
    {
        public void Report(DownloadJob job)
        {
            if (job.DownloadedBytes > 0) stop.Cancel();
        }
    }

    [Fact]
    public async Task ResumeVerifiesContentAndPreservesUnrelatedAndEditedFiles()
    {
        using var space = new TestSpace();
        var publisher = new NodeStore(space.PathFor("publisher"));
        var receiver = new NodeStore(space.PathFor("receiver"));
        var port = FreePort();
        publisher.SaveSettings("sender", null, port, true);
        await using var node = new PeerNode(publisher);
        await node.StartAsync(port, "127.0.0.1");
        using var client = new PeerClient(receiver);
        var peer = await client.ConnectAsync("127.0.0.1", port);
        var folder = Directory.CreateDirectory(space.PathFor("source")).FullName;
        foreach (var name in new[] { "1.txt", "2.txt" }) File.WriteAllText(Path.Combine(folder, name), "AAAA");
        var resource = publisher.AddResource(folder, PublishMode.Reference);
        var summary = await client.GetCatalogAfterProbeAsync(peer, await client.ProbeAsync(peer), summary: true);
        Assert.True(Assert.Single(summary.Resources).SizePending);
        var remote = (await client.GetResourceAsync(peer, resource.Id))!;
        var manager = new DownloadManager(receiver, client);
        async Task<DownloadJob> Pause()
        {
            var job = manager.CreateJob(peer, remote, space.PathFor("downloads"));
            using var stop = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                manager.RunAsync(job.Id, new PauseFirst(stop), stop.Token));
            return job;
        }

        var a = await Pause();
        var received = Assert.Single(Directory.GetFiles(a.TargetPath));
        var source = Path.Combine(folder, Path.GetFileName(received));
        var stamp = File.GetLastWriteTimeUtc(source);
        File.WriteAllText(source, "BBBB");
        File.SetLastWriteTimeUtc(source, stamp);
        var reopened = new DownloadManager(new NodeStore(receiver.DataDirectory), client);
        Assert.Equal("已完成", (await reopened.RunAsync(a.Id)).Status);
        Assert.Equal("BBBB", File.ReadAllText(received));

        var b = await Pause();
        var edited = Assert.Single(Directory.GetFiles(b.TargetPath));
        File.WriteAllText(edited, "edit");
        await Assert.ThrowsAsync<IOException>(() => manager.RunAsync(b.Id));
        Assert.Equal("edit", File.ReadAllText(edited));
        var extra = Path.Combine(b.TargetPath, "notes.txt");
        File.WriteAllText(extra, "keep");
        manager.RemoveJob(b.Id, true);
        Assert.Equal("keep", File.ReadAllText(extra));
        Assert.Equal("edit", File.ReadAllText(edited));

        var c = await Pause();
        var collision = Directory.GetFiles(folder).Select(p => Path.Combine(c.TargetPath, Path.GetFileName(p)))
            .Single(p => !File.Exists(p));
        File.WriteAllText(collision, "mine");
        await Assert.ThrowsAsync<IOException>(() => manager.RunAsync(c.Id));
        Assert.Equal("mine", File.ReadAllText(collision));
        File.Move(collision, collision + ".mine");
        Assert.Equal("已完成", (await manager.RunAsync(c.Id)).Status);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int FreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    private sealed class RecordingSynchronizationContext : SynchronizationContext
    {
        private int postCount;
        public int PostCount => Volatile.Read(ref postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref postCount);
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }
    }

    private sealed class TestSpace : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "ResourceManagerTests", Guid.NewGuid().ToString("N"));
        public string PathFor(params string[] names) => Path.Combine([root, .. names]);
        public string Write(string name, string text)
        {
            Directory.CreateDirectory(root);
            var path = PathFor(name);
            File.WriteAllText(path, text);
            return path;
        }
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
