using System.Text.Json.Serialization;

namespace ResourceManager.Core;

[JsonConverter(typeof(JsonStringEnumConverter<ResourceKind>))]
public enum ResourceKind { File, Folder }

[JsonConverter(typeof(JsonStringEnumConverter<PublishMode>))]
public enum PublishMode { Reference, Copy }

[JsonConverter(typeof(JsonStringEnumConverter<PeerEndpointKind>))]
public enum PeerEndpointKind { Direct, Gateway }

public sealed record NodeProfile(string DeviceId, string Nickname, byte[]? Avatar);
public sealed record PeerHello(string DeviceId, string Nickname, int Port, byte[]? Avatar, string[]? Capabilities = null);
public sealed record DiscoveredPeer(string DeviceId, string Ip, int Port, string Nickname);
public sealed record PeerInfo(string DeviceId, string Ip, int Port, string Nickname, byte[]? Avatar, DateTimeOffset? LastSeenUtc);
public sealed record PeerEndpoint(string DeviceId, string Ip, int Port, PeerEndpointKind Kind, string? GatewayId,
    string Source, DateTimeOffset? LastSuccessUtc);
public sealed record GatewayInfo(string Id, string Name, string WanIp, string? RouterUdn, int PortStart, int PortEnd,
    DateTimeOffset? LastRefreshUtc, string? LastStatus);
public sealed record LocalPortMapping(string RouterUdn, string RouterName, string LanIp, string WanIp, int ExternalPort,
    int InternalPort, uint LeaseSeconds, DateTimeOffset LastVerifiedUtc);
public sealed record RouterNetworkInfo(string RouterUdn, string RouterName, string AdapterName, string LanIp,
    string RouterLanIp, string WanIp, bool UpnpAvailable);
public sealed record RouterDeviceInfo(string DeviceId, string Nickname, bool SupportsRouterDiscovery, int? ExternalPort = null);
public sealed record RouterSnapshot(string SnapshotToken, RouterNetworkInfo? Router, IReadOnlyList<RouterDeviceInfo> Devices);
public sealed record RouterExposeRequest(string SnapshotToken, IReadOnlyList<string> DeviceIds);
public sealed record RouterMappingResult(string DeviceId, bool Success, int? ExternalPort, string? WanIp, string? Error);
public sealed record GatewayRefreshResult(int Found, int Connected, string Status, RouterNetworkInfo? Router);
[JsonConverter(typeof(JsonStringEnumConverter<GroupAccess>))]
public enum GroupAccess { Inherit, Public, Private, AllowList }
public sealed record GroupPermission(string GroupId, GroupAccess Access, IReadOnlyList<string> DeviceIds);
public sealed record EffectiveGroupPermission(string SourceGroupId, GroupAccess Access, IReadOnlyList<string> DeviceIds);
public sealed record ResourceGroup(string Id, string Name, string? ParentId, int SortOrder, DateTimeOffset CreatedUtc);
public sealed record ResourceTreeCatalog(IReadOnlyList<ResourceGroup> Groups, IReadOnlyList<RemoteResource> Resources);
public sealed record LocalResource(string Id, string Name, ResourceKind Kind, PublishMode Mode, string SourcePath, DateTimeOffset PublishedUtc, string Note = "", string GroupId = NodeStore.DefaultResourceGroupId);
public sealed record RemoteResource(string Id, string Name, ResourceKind Kind, PublishMode Mode, long Size, DateTimeOffset ModifiedUtc, bool Available, string Note = "", string GroupId = NodeStore.DefaultResourceGroupId, bool ServerStored = false, bool SizePending = false);
public sealed record RemoteFile(string RelativePath, long Size, DateTimeOffset ModifiedUtc, bool IsDirectory = false);
public sealed record Favorite(string PeerId, string ResourceId, string Name, ResourceKind Kind, string? ServerId = null, bool ServerStored = false);
public sealed record LibraryDownload(string BindingId, string ServerIdentity, string ServerName, string ItemId,
    string Name, int Version, string Note, bool CountDownloads = false, bool Software = false);
public sealed record DownloadJob(string Id, string PeerId, string ResourceId, string ResourceName, ResourceKind Kind,
    string TargetPath, string Status, long DownloadedBytes, long TotalBytes, string? Error, LibraryDownload? Library = null);
public sealed record SharedUpdatePackage(string ResourceId, string Version, long Size, string Sha256, DateTimeOffset ModifiedUtc);
public sealed record ResourceReminderRequest(string Protocol, string MessageId, string SenderDeviceId, string ResourceId,
    string ResourceName, ResourceKind Kind, string Note, DateTimeOffset SentUtc);
public sealed record ReminderReceipt(bool Accepted, string? Reason = null, int StatusCode = 200);
public sealed record ReminderDelivery(PeerInfo Sender, RemoteResource Resource, DateTimeOffset SentUtc, DateTimeOffset ReceivedUtc);
public sealed record ChatMessageRequest(string Protocol, string MessageId, string SenderDeviceId,
    string RecipientDeviceId, DateTimeOffset SentUtc, string Kind, string? Text = null, string? ResourceId = null);
public sealed record ChatReceipt(bool Accepted, string? Reason = null, int StatusCode = 200,
    bool Duplicate = false, DateTimeOffset? ReceivedUtc = null);
public sealed record ChatMessage(string MessageId, string PeerId, bool Outgoing, string Kind, string? Text,
    string? ResourceId, string? ResourceName, DateTimeOffset SentUtc, DateTimeOffset? ReceivedUtc,
    string State, DateTimeOffset? NextAttemptUtc, int Attempts, string? Error);
public sealed record ChatProgressReceipt(string MessageId, bool Read, string? DownloadState,
    long DownloadedBytes, long TotalBytes, DateTimeOffset ObservedUtc);
public sealed record ChatProgressQuery(string[] MessageIds);
public sealed record ChatConversation(string PeerId, string Nickname, long Unread, DateTimeOffset? MutedUntilUtc,
    bool Removed, DateTimeOffset? LastMessageUtc);
public sealed record AppSettings(NodeProfile Profile, int ListenPort, bool CloseToTray, bool AutoUpdate, bool AutoConnectServer = true);

public static class NodeDefaults
{
    public const int Port = 37642;
    public const int DiscoveryPort = 37643;
    public const int GatewayPortStart = 48001;
    public const int GatewayPortEnd = 48099;
    public const string RouterDiscoveryCapability = "router-discovery-v1";
    public const string UpnpMappingCapability = "upnp-mapping-v1";
    public const string ReminderCapability = "reminder-v1";
    public const string PrivateResourceCapability = "chat-private-resource-v1";
    public const string ChatCapability = "chat-v1";
    public const string ChatProgressCapability = "chat-progress-v1";
    public static string LegacyDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResourceManager");
    public static string DataDirectory { get; private set; } = LegacyDataDirectory;
    public static void UseDataDirectory(string path) => DataDirectory = Path.GetFullPath(path);
}
