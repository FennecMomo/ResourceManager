using System.IO;
using System.Text.Json;
using ResourceManager.Core;

internal static partial class Program
{
    // Private fixture only. No desktop integration, UDP listener or production binding.
    private static async Task<int> RustPeer(string root, int port, int remotePort, string expected)
    {
        if (!Path.IsPathFullyQualified(root) || Directory.Exists(root) || !Guid.TryParseExact(expected, "N", out _))
            throw new InvalidOperationException("A new isolated root and a test device ID are required.");
        Directory.CreateDirectory(root);
        NodeDefaults.UseDataDirectory(root);
        var store = new NodeStore();
        store.SaveSettings("原版 + 对端", null, port, false, false, false);
        var sample = Path.Combine(root, "示例图纸.txt");
        await File.WriteAllTextAsync(sample, "跨版本传输 + 1.19.5");
        var resource = store.AddResource(sample, PublishMode.Reference);
        await using var lan = new LanDiscoveryService(store);
        using var upnp = new UpnpGatewayClient();
        using var client = new PeerClient(store, supportsReminders: true, supportsChat: true);
        var chat = new ChatService(store, client);
        var reminders = new ReminderService(store, client);
        await using var node = new PeerNode(store, lan, new UpnpPortMappingManager(store, upnp), reminders, chat);
        await node.StartAsync(port, "127.0.0.1");
        Console.WriteLine("FIXTURE " + JsonSerializer.Serialize(new { store.DeviceId, resource.Id }));
        while (await Console.In.ReadLineAsync() is { } line && line != "exit")
        {
            try
            {
                if (line == "connect")
                {
                    var peer = await client.ConnectAsync("127.0.0.1", remotePort, expected);
                    var (_, resources, _) = await client.GetCatalogAsync(peer);
                    Console.WriteLine("FIXTURE " + JsonSerializer.Serialize(resources));
                }
                if (line == "chat")
                {
                    var sent = chat.QueueText(expected, "来自 C# 的消息");
                    await chat.PumpAsync();
                    Console.WriteLine("FIXTURE " + JsonSerializer.Serialize(store.GetChatMessage(expected, sent.MessageId, true)));
                }
            }
            catch (Exception ex) { Console.WriteLine("FIXTURE " + JsonSerializer.Serialize(new { error = ex.Message })); }
        }
        return 0;
    }
}
