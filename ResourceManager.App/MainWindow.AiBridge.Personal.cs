using System.IO;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private static bool RequiredBool(JsonElement args, string name) =>
        OptionalBool(args, name) ?? throw new ArgumentException($"缺少 {name}。");

    private async Task<AiBridgeResponse> PersonalActionAsync(string command, JsonElement args, CancellationToken token)
    {
        switch (command)
        {
            case "set_device_note":
            case "remove_device":
            {
                var deviceId = Required(args, "deviceId", 100);
                if (store.GetPeer(deviceId) is null) return new(false, "device_not_found");
                if (command == "remove_device")
                {
                    var deleteChatHistory = RequiredBool(args, "deleteChatHistory");
                    RemoveRegisteredPeer(deviceId, deleteChatHistory);
                    return new(true, Data: new { deviceId, removed = true, deleteChatHistory });
                }
                var note = Optional(args, "note", 100) ?? throw new ArgumentException("缺少 note。");
                store.SavePeerNote(deviceId, note);
                RefreshPeersView();
                return new(true, Data: new { deviceId, note });
            }
            case "refresh_publications":
                RefreshLocalView();
                return new(true, Data: new { refreshed = true, count = store.GetResources().Count });
            case "get_publication_permissions":
            {
                var kind = Required(args, "kind", 20).ToLowerInvariant();
                var id = Required(args, "id", 100);
                var groupId = kind switch
                {
                    "resource" => store.GetResource(id)?.GroupId,
                    "group" => id,
                    _ => throw new ArgumentException("kind 必须是 group 或 resource。")
                };
                if (groupId is null || !store.GetResourceGroups().Any(g => g.Id == groupId))
                    return new(false, "publication_not_found");
                var configured = store.GetGroupPermission(groupId);
                var effective = store.GetEffectiveGroupPermission(groupId);
                var groupIds = store.GetResourceGroupSubtree(groupId);
                return new(true, Data: new
                {
                    kind, id, groupId,
                    access = configured.Access.ToString(), allowedDeviceIds = configured.DeviceIds,
                    effectiveAccess = effective.Access.ToString(), effectiveAllowedDeviceIds = effective.DeviceIds,
                    effective.SourceGroupId,
                    servers = Servers.Select(row => new { serverId = row.Binding.Id, row.Name,
                        enabled = store.IsServerPublished(row.Binding.Id, kind, id) }).ToArray(),
                    subtree = kind != "group" ? null : new { groupIds, resources = store.GetResources()
                        .Where(r => groupIds.Contains(r.GroupId)).Select(r => new { r.Id, r.Name, mode = r.Mode.ToString() }).ToArray() }
                });
            }
            case "create_group":
            case "rename_group":
            case "move_group":
            case "delete_group":
            {
                if (publishing) return new(false, "publishing_resources");
                var current = command == "create_group" ? null : store.GetResourceGroups()
                    .FirstOrDefault(g => g.Id == Required(args, "groupId", 100))
                        ?? throw new ArgumentException("分组不存在。");
                if (command == "delete_group")
                {
                    var revokePublications = RequiredBool(args, "revokePublications");
                    try { await Task.Run(() => store.DeleteResourceGroup(current!.Id, revokePublications), token); }
                    finally { RefreshLocalView(); }
                    return new(true, Data: new { groupId = current!.Id, deleted = true, revokePublications });
                }
                var name = command == "move_group" ? current!.Name : Required(args, "name", 100);
                var parentId = command == "rename_group" ? current!.ParentId : Optional(args, "parentId", 100);
                var group = store.SaveResourceGroup(name, parentId, current?.Id);
                RefreshLocalView();
                return new(true, Data: new { groupId = group.Id, group.Name, group.ParentId });
            }
            case "remove_download":
            {
                var jobId = Required(args, "jobId", 100);
                if (store.GetDownload(jobId) is not { } job) return new(false, "download_not_found");
                await RemoveDownloadTaskAsync(job);
                return new(true, Data: new { jobId, removed = true, job.TargetPath });
            }
            case "remove_upload":
            {
                var row = RequiredOnlineServer(args);
                var jobId = Required(args, "jobId", 100);
                if (!store.GetUploads().Any(j => j.Id == jobId && j.Server == row.Binding.Id))
                    return new(false, "upload_not_found");
                await RemoveUploadTaskAsync(row, jobId, token);
                return new(true, Data: new { jobId, removed = true });
            }
            case "mark_conversation_read":
            case "clear_conversation":
            case "cancel_message":
            {
                var deviceId = Required(args, "deviceId", 100);
                if (!store.GetChatConversations().Any(c => c.PeerId == deviceId)) return new(false, "conversation_not_found");
                if (command == "mark_conversation_read") store.MarkChatRead(deviceId);
                else if (command == "clear_conversation")
                {
                    store.ClearChatConversation(deviceId);
                    ClearChatImageCache(deviceId);
                }
                else
                {
                    var messageId = Required(args, "messageId", 100);
                    await Task.Run(() => chat.Cancel(deviceId, messageId), token);
                }
                RefreshChatConversations();
                if (SelectedChatPeerId == deviceId) { RefreshChatTimeline(); RefreshChatHeader(); }
                return new(true, Data: new { deviceId, operation = command, completed = true });
            }
            case "clean_private_copies":
                if (preparingChatResource || preparingChatClipboardImage) return new(false, "private_resource_busy");
                return new(true, Data: new { removed = await Task.Run(store.CleanOrphanPrivateCopies, token) });
            case "cancel_private_resource_operation":
            {
                var id = Required(args, "operationId", 100);
                if (!aiPrivateResourceOperations.TryGetValue(id, out var op) ||
                    op.State != "Running" || chatResourceCancellation is null) return new(false, "private_resource_not_running");
                chatResourceCancellation.Cancel();
                return new(true, Data: new { operationId = id, cancellationRequested = true });
            }
            case "get_message_resource":
            case "download_message_resource":
            {
                var deviceId = Required(args, "deviceId", 100);
                var messageId = Required(args, "messageId", 100);
                var outgoing = command == "get_message_resource" && RequiredBool(args, "outgoing");
                var message = store.GetChatMessage(deviceId, messageId, outgoing);
                if (message is not { Kind: "Resource" or "PrivateResource", ResourceId: { } id })
                    return new(false, "message_resource_not_found");
                if (outgoing)
                    return new(true, Data: new { deviceId, messageId, resourceId = id, path = ResolveOutgoingChatResourcePath(store, message) });
                if (store.GetPeer(deviceId) is not { } peer) return new(false, "device_not_found");
                var resource = await client.GetResourceAsync(peer, id, token);
                if (resource is null || !resource.Available || resource.Id != id) return new(false, "resource_unavailable");
                if (command == "get_message_resource")
                    return new(true, Data: new { deviceId, messageId, resource = ResourceInfo(resource) });
                var destination = Required(args, "targetDirectory", 2048);
                if (!Path.IsPathFullyQualified(destination) || !Directory.Exists(destination))
                    return new(false, "existing_absolute_target_directory_required");
                var job = downloader.CreateJob(peer, resource, destination, Optional(args, "fileName", 255));
                QueueDownload(job.Id, animate: false);
                return new(true, Data: DownloadInfo(job.Id));
            }
            default:
                return new(false, "unsupported_command");
        }
    }
}
