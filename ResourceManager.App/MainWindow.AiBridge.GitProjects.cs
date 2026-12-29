using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private async Task<AiBridgeResponse> ProjectActionAsync(string command, JsonElement args, CancellationToken token)
    {
        var row = RequiredServer(args);
        var binding = row.Binding;
        var serverId = binding.Id;
        var id = command is "project_list" or "project_create" ? "" : GitProject.Key(Required(args, "projectId", 32));
        var device = store.GetSettings().Profile.DeviceId;
        if (row.Status != "在线" || row.Session is not { } session || workspaceClient is not { } client)
            return new(false, "server_offline");
        if (!row.SupportsGitProjects) return new(false, "projects_require_server_0.13.0_and_git");
        var workspace = new GitWorkspace(store, client, binding, session);
        string PathArg() => Required(args, "path", 4096);
        string ExpectedHead() => Optional(args, "expectedHead", 64) ?? throw new ArgumentException("缺少 expectedHead。");
        string Branch() => Required(args, "expectedBranch", 1024);
        int Revision() => RequiredInt(args, "revision", 1, int.MaxValue);
        string? Nickname(string member) => row.Members.FirstOrDefault(m => m.DeviceId == member)?.Nickname;

        object Info(GitProject p, IEnumerable<ProjectCheckout> checkouts) => new
        {
            p.Id, p.Name, p.Description, p.DefaultBranch, p.FolderId, p.Owner, p.Archived, p.Revision, p.Updated, p.Tip,
            role = p.Role(device), canManage = !p.Archived && p.CanManage(device), canPush = p.CanPush(device),
            canArchive = p.Owner == device,
            members = p.Members.Prepend(new ProjectPerson(p.Owner, "owner")).Select(m =>
                new { m.DeviceId, nickname = Nickname(m.DeviceId), m.Role }).ToArray(),
            checkouts = checkouts.Select(c => new { c.Path, c.Remote }).ToArray()
        };
        AiBridgeResponse Result(GitProject p) => new(true, Data: new
        {
            serverId, project = Info(p, store.ProjectCheckouts(binding.ServerId, p.Id))
        });
        AiBridgeResponse Status(ProjectStatus status, int start = 0, int limit = 50) => new(true, Data: new
        {
            serverId, projectId = id, status.Checkout.Path, status.Checkout.Remote, status.Branch, head = status.Head ?? "",
            status.RemoteHead, status.Ahead, status.Behind, status.Diverged, status.Clean, status.InProgress, status.Summary,
            offset = start, total = status.Files.Length, files = status.Files.Skip(start).Take(limit).ToArray()
        });
        if (command == "project_list")
        {
            var query = Optional(args, "query", 200) ?? "";
            var start = Offset(args);
            var limit = Limit(args, 20);
            var all = await client.ProjectsAsync(binding, session, token);
            var local = store.ProjectCheckouts(binding.ServerId).ToLookup(c => c.Project);
            bool Matches(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            var matches = all.Where(p => Matches(p.Id) || Matches(p.Name) || Matches(p.DefaultBranch) ||
                Matches(p.Description) || Matches(p.Owner) || Matches(Nickname(p.Owner)) ||
                p.Members.Any(m => Matches(m.DeviceId) || Matches(Nickname(m.DeviceId)))).ToArray();
            return new(true, Data: new
            {
                serverId, hasGit = GitTools.Available, hasLfs = GitTools.HasLfs, gitRuntime = GitTools.Runtime,
                total = matches.Length,
                projects = matches.Skip(start).Take(limit).Select(p => Info(p, local[p.Id])).ToArray()
            });
        }
        if (command == "project_history")
        {
            var path = Optional(args, "path", 4096);
            var limit = Limit(args, 20);
            var commits = path == null
                ? await client.ProjectHistoryAsync(binding, session, id, limit, token)
                : await workspace.LocalHistoryAsync(id, path, limit, token);
            return new(true, Data: new { serverId, projectId = id, path, source = path == null ? "server" : "local", commits });
        }
        if (command == "project_status")
            return Status(await workspace.StatusAsync(id, PathArg(), token), Offset(args), Limit(args, 50));

        if (changingServer || editingServer || Projects.Locked) return new(false, "project_busy_or_unsaved");
        Projects.SetBridgeBusy(row);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, updateCancellation.Token,
            row.Cancellation?.Token ?? default);
        var ct = linked.Token;
        try
        {
            switch (command)
            {
                case "project_create":
                    var draft = new ProjectDraft(Required(args, "name", 80), Optional(args, "description", 500) ?? "",
                        Required(args, "defaultBranch", 200), Optional(args, "folderId", 32));
                    return Result(await client.CreateProjectAsync(binding, session, draft, ct));
                case "project_request_access":
                    var requested = await client.RequestProjectAsync(binding, session, id, ct);
                    return new(true, Data: new { serverId, projectId = id, requested });
                case "project_set_member":
                    var change = new ProjectMemberChange(Required(args, "deviceId", 100), Required(args, "role", 20), Revision());
                    return Result(await client.SetProjectMemberAsync(binding, session, id, change, ct));
                case "project_archive":
                    var archive = new ProjectArchive(RequiredBool(args, "archived"), Revision());
                    return Result(await client.ArchiveProjectAsync(binding, session, id, archive, ct));
                case "project_unlink":
                    var path = PathArg();
                    var unlinked = await workspace.UnlinkAsync(id, path, ct);
                    return new(true, Data: new { serverId, projectId = id, path, unlinked });
                case "project_attach":
                    return Status(await workspace.AttachAsync(id, PathArg(), OptionalBool(args, "initialize") ?? false, ct));
                case "project_clone":
                    return Status(await workspace.CloneAsync(id, PathArg(), ct));
                case "project_commit":
                    if (!args.TryGetProperty("files", out var selected) || selected.ValueKind != JsonValueKind.Array ||
                        selected.GetArrayLength() == 0 || selected.EnumerateArray().Any(f => f.ValueKind != JsonValueKind.String))
                        throw new ArgumentException("files 必须逐项列出 project_status 返回的待提交文件。");
                    var files = selected.EnumerateArray().Select(f => f.GetString()!).ToArray();
                    return Status(await workspace.CommitAsync(id, PathArg(), files, Required(args, "message", 2000),
                        ExpectedHead(), Branch(), ct));
                case "project_fetch":
                    return Status(await workspace.FetchAsync(id, PathArg(), ct));
                case "project_pull":
                    return Status(await workspace.PullAsync(id, PathArg(), ExpectedHead(), Branch(), ct));
                case "project_push":
                    return Status(await workspace.PushAsync(id, PathArg(), ExpectedHead(), Branch(), ct));
                default: return new(false, "unsupported_command");
            }
        }
        finally
        {
            try
            {
                if (!ct.IsCancellationRequested && gitProjects && LibraryServer.SelectedItem == row)
                    await Projects.RefreshFromBridgeAsync(row, libraryIndex.Catalog.Folders, ct);
            }
            finally { Projects.SetBridgeBusy(null); }
        }
    }
}
