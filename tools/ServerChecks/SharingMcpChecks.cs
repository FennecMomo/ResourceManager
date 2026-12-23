using System.IO;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;
using System.Net;
using System.Net.Sockets;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

internal static partial class Program
{
    private static async Task CheckSharingMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string source)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        static int AvailablePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var root = Path.GetDirectoryName(source)!;
        var remote = new NodeStore(Path.Combine(root, "picture-sender"));
        remote.SaveSettings("甲", null, AvailablePort(), false);
        using var outgoing = new PeerClient(remote, supportsChat: true);
        using var upnp = new UpnpGatewayClient();
        await using var discovery = new LanDiscoveryService(remote);
        var senderChat = new ChatService(remote, outgoing);
        await using var senderNode = new PeerNode(remote, discovery, new UpnpPortMappingManager(remote, upnp), chat: senderChat);
        await senderNode.StartAsync(remote.GetSettings().ListenPort, "127.0.0.1");
        var client = (PeerClient)typeof(MainWindow).GetField("client", Private)!.GetValue(window)!;
        await using var receiverNode = (PeerNode)typeof(MainWindow).GetField("node", Private)!.GetValue(window)!;
        store.SaveSettings("乙", null, AvailablePort(), false);
        await receiverNode.StartAsync(store.GetSettings().ListenPort, "127.0.0.1");
        var peer = await client.ConnectAsync("127.0.0.1", senderNode.Port);
        var receiver = await outgoing.ConnectAsync("127.0.0.1", receiverNode.Port);
        var png = Path.Combine(root, "sample.png");
        File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        var sent = senderChat.QueuePrivateResource(receiver.DeviceId, png, PublishMode.Copy);
        await senderChat.PumpAsync();
        Require(store.GetChatMessage(peer.DeviceId, sent.MessageId, false)?.Kind == "PrivateResource" &&
            remote.GetResources().Count == 0, "isolated private file delivered without public publication");
        var detail = ReadMcp(await GetMessageResource(peer.DeviceId, sent.MessageId, false));
        Require(detail.GetProperty("resource").GetProperty("id").GetString() == sent.ResourceId &&
            (await GetMessageImage(peer.DeviceId, sent.MessageId, false)).Content.Single() is ImageContentBlock { MimeType: "image/png" } &&
            store.GetDownloads().Count == 0, "authenticated image preview creates no download job");
        var jobId = McpId(await DownloadMessageResource(peer.DeviceId, sent.MessageId, root, "received.png"), "jobId");
        await Until(() => store.GetDownload(jobId)?.Status == "已完成");
        var bytes = File.ReadAllBytes(png);
        Require(File.ReadAllBytes(Path.Combine(root, "received.png")).SequenceEqual(bytes), "received private bytes match");
        senderChat.Cancel(receiver.DeviceId, sent.MessageId);
        await RejectMcp(GetMessageResource(peer.DeviceId, sent.MessageId, false), "unavailable");
        try { await GetMessageImage(peer.DeviceId, sent.MessageId, false, true); throw new Exception("revoked image accepted"); }
        catch (McpException ex) { Require(ex.Message.Contains("撤销"), "revoked private image not served from cache"); }
        var published = store.AddResource(png, PublishMode.Reference);
        var reminder = await SendResourceReminder(peer.DeviceId, published.Id);
        var id = McpId(reminder, "messageId");
        Require(McpId(reminder, "state") == "Queued", "modern reminder queues a persistent card");
        await Until(() => remote.GetChatMessage(receiver.DeviceId, id, false) != null);
        Require((await GetMessageImage(peer.DeviceId, id, true, true)).Content.Single() is ImageContentBlock,
            "sender can inspect own authorized card");
        var path = McpId(await SaveSentImage(peer.DeviceId, id, root), "path");
        Require(path != png && File.ReadAllBytes(path).SequenceEqual(bytes) && File.ReadAllBytes(png).SequenceEqual(bytes),
            "avoid overwrite on save-as");
        await RejectMcp(SaveSentImage(peer.DeviceId, id, root, "../escape.png"), "文件名");
        var item = new ResourceCatalog(remote).Describe(remote.AddResource(source, PublishMode.Reference));
        var delivery = new ReminderDelivery(peer, item, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        void Receive() => typeof(MainWindow).GetMethod("ShowReminder", Private)!.Invoke(window, [delivery]);
        Receive();
        Require(ReadMcp(await ListResourceReminders()).GetProperty("reminders").GetArrayLength() == 1, "legacy popup inventory");
        await DismissResourceReminder(peer.DeviceId, item.Id);
        Require(ReadMcp(await ListResourceReminders()).GetProperty("reminders").GetArrayLength() == 0, "legacy popup dismissal");
        Receive();
        jobId = McpId(await DownloadReminderResource(peer.DeviceId, item.Id, root), "jobId");
        await Until(() => store.GetDownload(jobId)?.Status == "已完成");
        Require(File.ReadAllText(store.GetDownload(jobId)!.TargetPath) == File.ReadAllText(source), "legacy download through signed peer");
        Require(ReadMcp(await MuteResourceReminders(peer.DeviceId, true)).GetProperty("muted").GetBoolean() &&
            !ReadMcp(await MuteResourceReminders(peer.DeviceId, false)).GetProperty("muted").GetBoolean(), "mute and unmute legacy reminders");
    }
}
