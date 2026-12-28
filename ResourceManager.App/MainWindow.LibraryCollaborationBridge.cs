using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private void RefreshAfterLibraryWrite(ServerTabRow row)
    {
        if (LibraryServer.SelectedItem == row && !libraryBusy && !libraryEditing && !libraryNaming && !libraryManaging && !choosingReference)
            ReloadLibrary();
    }

    private async Task<AiBridgeResponse> LibraryCollaborationActionAsync(ServerTabRow row, string command,
        JsonElement args, CancellationToken token)
    {
        if (!row.SupportsLibraryCollaboration) return new(false, "library_collaboration_requires_server_0.11.0");
        var client = workspaceClient!;
        var binding = row.Binding;
        var session = row.Session!;
        switch (command)
        {
            case "library_list_requests":
            {
                var filter = (Optional(args, "filter", 16) ?? "pending").ToLowerInvariant();
                if (filter is not ("pending" or "sent" or "handled")) return new(false, "invalid_request_filter");
                var start = Offset(args);
                var requests = await client.GetLibraryRequestsAsync(binding, session, token);
                var selected = requests.Where(r => MatchesLibraryRequest(r, filter)).ToArray();
                return new(true, Data: new { filter, total = selected.Length, requests = selected.Skip(start).Take(20).ToArray() });
            }
            case "library_propose_change":
            {
                var id = Required(args, "itemId", 64);
                var proposal = new LibraryProposal(RequiredBool(args, "requestEdit"), Optional(args, "message", 1000) ?? "");
                if (!proposal.RequestEdit && proposal.Message.Length == 0) return new(false, "请填写修改意见。");
                return new(true, Data: await client.ProposeLibraryChangeAsync(binding, session, id, proposal, token));
            }
            case "library_review_requests":
            {
                if (!args.TryGetProperty("requestIds", out var ids) || ids.ValueKind != JsonValueKind.Array ||
                    ids.GetArrayLength() is < 1 or > 200 || ids.EnumerateArray().Any(e =>
                        e.ValueKind != JsonValueKind.String || !Guid.TryParseExact(e.GetString(), "N", out _)))
                    return new(false, "请选择 1 到 200 条有效的请求。");
                var decision = new LibraryDecision(ids.EnumerateArray().Select(e => e.GetString()!).Distinct().ToArray(),
                    RequiredBool(args, "approve"));
                var reviewed = await client.ReviewLibraryRequestsAsync(binding, session, decision, token);
                RefreshAfterLibraryWrite(row);
                return new(true, Data: new { reviewed, decision.Approve, requestIds = decision.Ids });
            }
            case "library_set_project_member":
            {
                var project = Required(args, "projectId", 64);
                var grant = new LibraryProjectGrant(Required(args, "deviceId", 100), RequiredBool(args, "allow"));
                var saved = await client.SetLibraryProjectMemberAsync(binding, session, project, grant, token);
                RefreshAfterLibraryWrite(row);
                return new(true, Data: new { project = saved });
            }
            case "library_set_visibility":
            {
                var id = Required(args, "itemId", 64);
                var change = new LibraryVisibility(RequiredInt(args, "revision", 0, int.MaxValue), RequiredBool(args, "hidden"));
                var saved = await client.SetLibraryVisibilityAsync(binding, session, id, change, token);
                RefreshAfterLibraryWrite(row);
                return new(true, Data: new { item = saved });
            }
            default: return new(false, "unsupported_command");
        }
    }
}
