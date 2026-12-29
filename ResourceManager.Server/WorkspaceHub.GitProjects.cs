using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ResourceManager.Core;

namespace ResourceManager.Server;

public sealed partial class WorkspaceHub
{
    private readonly SemaphoreSlim projectCreation = new(1, 1);
    private sealed record GitAccess(string Device, string Project, string SessionHash, int Revision, DateTimeOffset Expires);
    private readonly Dictionary<string, GitAccess> projectAccess = [];

    private static WorkspaceException GitDenied() => new("无权访问此项目，或项目已归档。", HttpStatusCode.Forbidden);
    private static WorkspaceException GitConflict() => new("项目已变更。请刷新后再操作。", HttpStatusCode.Conflict);
    private string Repository(string id) => StoredPaths.Resolve(UploadRoot, $"git/repositories/{GitProject.Key(id)}.git");
    private static GitProject DecodeProject(string json) => JsonSerializer.Deserialize<GitProject>(json, WorkspaceProtocol.Json)!;

    private static GitProject Project(SqliteConnection db, string id)
    {
        using var read = Command(db, "SELECT json FROM git_projects WHERE id=$id", "$id", GitProject.Key(id));
        return read.ExecuteScalar() is string json ? DecodeProject(json) : throw GitDenied();
    }

    private static void SaveProject(SqliteConnection db, GitProject project)
    {
        using var cmd = Command(db, """
            INSERT INTO git_projects(id, name, json) VALUES($id, $name, $json)
            ON CONFLICT(id) DO UPDATE SET json=excluded.json
            """, "$id", project.Id, "$name", project.Name, "$json", JsonSerializer.Serialize(project, WorkspaceProtocol.Json));
        cmd.ExecuteNonQuery();
    }

    private static GitProject VisibleProject(GitProject project, string device) => project.CanManage(device)
        ? project : project with { Members = project.Members.Where(m => m.Role != "pending").ToArray() };

    internal GitProject[] ListProjects(string token, string device)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            using var cmd = Command(db, "SELECT json FROM git_projects");
            using var reader = cmd.ExecuteReader();
            var projects = new List<GitProject>();
            while (reader.Read())
            {
                var p = DecodeProject(reader.GetString(0));
                if (p.CanRead(device) && (!p.Archived || p.Owner == device)) projects.Add(VisibleProject(p, device));
            }
            return projects.OrderBy(p => p.Archived).ThenByDescending(p => p.Updated).ToArray();
        }
    }

    internal async Task<GitProject> CreateProjectAsync(string token, string device, ProjectDraft draft, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(draft.Name) || draft.Name.Length > 80 || draft.Name.Any(char.IsControl) ||
            draft.Description == null || draft.Description.Length > 500 || string.IsNullOrWhiteSpace(draft.DefaultBranch) ||
            draft.DefaultBranch.Length > 200 || draft.DefaultBranch.StartsWith('-') || draft.DefaultBranch.StartsWith('@') ||
            draft.DefaultBranch.Any(char.IsControl) || draft.DefaultBranch == "HEAD")
            throw new ArgumentException("请核对项目名称、说明和默认分支。");
        var next = new GitProject(Guid.NewGuid().ToString("N"), draft.Name.Trim(), draft.Description.Trim(),
            draft.DefaultBranch, draft.FolderId, device, [], 1, false, DateTimeOffset.UtcNow,
            TeamAlias: ProjectOrganization.Alias(draft.TeamAlias), TeamDirectory: ProjectOrganization.Directory(draft.TeamDirectory));
        void Validate(SqliteConnection db)
        {
            Authenticate(token, device, false);
            using var existing = Command(db, "SELECT 1 FROM git_projects WHERE name=$name", "$name", next.Name);
            if (existing.ExecuteScalar() != null) throw new WorkspaceException("此项目名称已使用。", HttpStatusCode.Conflict);
            if (draft.FolderId != null && !ReadLibraryFolders(db).Any(f => f.Id == draft.FolderId && f.ParentId.Length == 0))
                throw new ArgumentException("请选择已有的资源库顶层项目。");
        }

        // The first repository and an online upload migration must not race each other.
        await projectCreation.WaitAsync(ct);
        try
        {
            lock (gate) { using var db = Open(); Validate(db); }
            var root = Repository(next.Id);
            var parent = Directory.CreateDirectory(Path.GetDirectoryName(root)!).FullName;
            var check = await GitTools.RunAsync(GitTools.Command(parent,
                ["check-ref-format", "refs/heads/" + next.DefaultBranch], server: true), ct);
            if (check.ExitCode != 0) throw new ArgumentException("默认分支名不是有效的 Git 分支。");
            if (Path.Exists(root)) throw GitConflict();
            try
            {
                var init = await GitTools.RunAsync(GitTools.Command(parent,
                    ["init", "--bare", "--template=", "--initial-branch=" + next.DefaultBranch, "--", root], server: true), ct);
                if (init.ExitCode != 0) throw new IOException("无法初始化 Git 仓库。");
                lock (gate)
                {
                    using var db = Open();
                    Validate(db);
                    SaveProject(db, next);
                }
            }
            catch
            {
                if (Directory.Exists(root)) Directory.Delete(root, true); // Unpublished, generated ID, just created above.
                throw;
            }
            Audit("project.create", device, next.Id, "OK");
            return next;
        }
        finally { projectCreation.Release(); }
    }

    private GitProject ModifyProject(string token, string device, string id, int? revision,
        string operation, Func<GitProject, GitProject> transform)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var current = Project(db, id);
            if (revision.HasValue && !current.CanManage(device)) throw GitDenied();
            if (revision.HasValue && current.Revision != revision) throw GitConflict();
            var next = transform(current);
            if (ReferenceEquals(current, next)) return current;
            next = next with { Revision = current.Revision + 1, Updated = DateTimeOffset.UtcNow };
            SaveProject(db, next);
            Audit(operation, device, id, "OK");
            return VisibleProject(next, device);
        }
    }

    // Organizing a repository must not invalidate active pack/LFS grants or change its remote.
    internal GitProject OrganizeProject(string token, string device, string id, ProjectTeamEdit edit)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var current = Project(db, id);
            if (current.Archived || !current.CanManage(device)) throw GitDenied();
            if (edit.Revision != current.OrganizationRevision)
                throw new WorkspaceException("团队备注或目录已更新，请刷新项目后再修改。", HttpStatusCode.Conflict);
            var alias = ProjectOrganization.Alias(edit.Alias);
            var directory = ProjectOrganization.Directory(edit.Directory);
            if (current.TeamAlias == alias && current.TeamDirectory == directory) return current;
            var changed = current with
            {
                TeamAlias = alias, TeamDirectory = directory,
                OrganizationRevision = current.OrganizationRevision + 1, Updated = DateTimeOffset.UtcNow
            };
            SaveProject(db, changed);
            Audit("project.organize", device, id, "OK");
            return VisibleProject(changed, device);
        }
    }

    internal bool RequestProject(string token, string device, string id)
    {
        ModifyProject(token, device, id, null, "project.request", p =>
        {
            if (p.Archived) throw GitDenied();
            if (p.Role(device) != "none") return p;
            return p with { Members = [.. p.Members, new(device, "pending")] };
        });
        return true;
    }

    internal GitProject ChangeProjectMember(string token, string device, string id, ProjectMemberChange change) =>
        ModifyProject(token, device, id, change.Revision, "project.member", p =>
        {
            var target = change.DeviceId;
            if (change.Role is not ("read" or "write" or "admin" or "none" or "owner") || !Guid.TryParse(target, out _))
                throw new ArgumentException("请选择目标设备和有效权限。");
            if (p.Archived || p.Owner == target || (p.Owner != device &&
                (change.Role is "admin" or "owner" || p.Role(target) == "admin"))) throw GitDenied();
            if (change.Role != "none" && !Snapshot().Members.Any(m => m.Profile.DeviceId == target))
                throw new ArgumentException("设备不存在或已停用。");
            if (p.Role(target) == change.Role) return p;
            var rest = p.Members.Where(m => m.DeviceId != target).ToArray();
            if (change.Role == "owner")
            {
                if (!p.CanRead(target)) throw new ArgumentException("请先授予成员访问权限，再转交项目。");
                return p with { Owner = target, Members = [.. rest, new(p.Owner, "admin")] };
            }
            return p with { Members = change.Role == "none" ? rest : [.. rest, new(target, change.Role)] };
        });

    internal GitProject ArchiveProject(string token, string device, string id, ProjectArchive change) =>
        ModifyProject(token, device, id, change.Revision, change.Archived ? "project.archive" : "project.restore",
            p => p.Owner == device ? p with { Archived = change.Archived } : throw GitDenied());

    internal Task<ProjectCommit[]> ProjectHistoryAsync(string token, string device, string id, int limit, CancellationToken ct)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var p = Project(db, id);
            if (p.Archived || !p.CanRead(device)) throw GitDenied();
        }
        return GitTools.HistoryAsync(Repository(id), limit, ct, server: true);
    }

    // Git subprocesses get only a project-scoped credential, never a reusable workspace session.
    internal ProjectGrant ProjectAccess(string token, string device, string id)
    {
        lock (gate)
        {
            Authenticate(token, device, false);
            using var db = Open();
            var p = Project(db, id);
            if (p.Archived || !p.CanRead(device)) throw GitDenied();
            var now = DateTimeOffset.UtcNow;
            foreach (var key in projectAccess.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
                projectAccess.Remove(key);
            if (projectAccess.Count >= 4096) throw new WorkspaceException("当前 Git 任务较多，请稍后重试。", HttpStatusCode.TooManyRequests);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            projectAccess[Hash(password)] = new(device, p.Id, Hash(token), p.Revision, now.AddMinutes(60));
            return new(password);
        }
    }

    internal string AuthorizeGit(HttpContext c, string id, bool write)
    {
        static WorkspaceException Login() => new("请从资源管理器重新连接项目。", HttpStatusCode.Unauthorized);
        var header = c.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || header.Length > 256) throw Login();
        string[] pair;
        try { pair = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..])).Split(':', 2); }
        catch (FormatException) { throw Login(); }
        if (pair.Length != 2 || pair[1].Length != 64) throw Login();
        lock (gate)
        {
            if (!projectAccess.TryGetValue(Hash(pair[1]), out var ticket) || ticket.Device != pair[0] ||
                ticket.Project != id || ticket.Expires <= DateTimeOffset.UtcNow) throw Login();
            using var db = Open();
            using var member = Command(db, """
                SELECT 1 FROM members WHERE id=$device AND token_hash=$session AND blocked=0 AND expires >= $now
                """, "$device", ticket.Device, "$session", ticket.SessionHash, "$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (member.ExecuteScalar() == null) throw Login();
            var p = Project(db, id);
            if (p.Archived || p.Revision != ticket.Revision || !p.CanRead(ticket.Device) ||
                write && !p.CanPush(ticket.Device)) throw GitDenied();
            return ticket.Device;
        }
    }
}

public static partial class WorkspaceEndpoints
{
    private static void MapGitProjects(this WebApplication app)
    {
        const string path = GitProject.Route;
        app.MapGet(path, (HttpContext c, WorkspaceHub h) => GitJson(() => Task.FromResult(h.ListProjects(Token(c), Device(c)))));
        app.MapPost(path, (HttpContext c, WorkspaceHub h, ProjectDraft draft, CancellationToken ct) =>
            GitJson(() => h.CreateProjectAsync(Token(c), Device(c), draft, ct)));
        app.MapPut(path + "/{id}/organization", (HttpContext c, WorkspaceHub h, string id, ProjectTeamEdit edit) =>
            GitJson(() => Task.FromResult(h.OrganizeProject(Token(c), Device(c), id, edit))));
        app.MapPut(path + "/{id}/members", (HttpContext c, WorkspaceHub h, string id, ProjectMemberChange change) =>
            GitJson(() => Task.FromResult(h.ChangeProjectMember(Token(c), Device(c), id, change))));
        app.MapPut(path + "/{id}/archive", (HttpContext c, WorkspaceHub h, string id, ProjectArchive change) =>
            GitJson(() => Task.FromResult(h.ArchiveProject(Token(c), Device(c), id, change))));
        app.MapPost(path + "/{id}/requests", (HttpContext c, WorkspaceHub h, string id) =>
            GitJson(() => Task.FromResult(h.RequestProject(Token(c), Device(c), id))));
        app.MapPost(path + "/{id}/access", (HttpContext c, WorkspaceHub h, string id) =>
            GitJson(() => Task.FromResult(h.ProjectAccess(Token(c), Device(c), id))));
        app.MapGet(path + "/{id}/history", (HttpContext c, WorkspaceHub h, string id, int? limit, CancellationToken ct) =>
            GitJson(() => h.ProjectHistoryAsync(Token(c), Device(c), id, limit ?? 30, ct)));
        MapGitTransport(app);
    }

    private static async Task<IResult> GitJson<T>(Func<Task<T>> action)
    {
        if (!GitTools.Available) return Results.Json(new { error = "服务器 Git 工具未就绪，请检查服务端运行日志。" }, statusCode: 503);
        try { return Results.Ok(await action()); }
        catch (WorkspaceException ex) { return Results.Json(new { error = ex.Message }, statusCode: (int)ex.Code); }
        catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return Results.Json(new { error = "服务器 Git 仓库操作失败，请检查安装、存储路径及磁盘空间。" }, statusCode: 409); }
    }
}
