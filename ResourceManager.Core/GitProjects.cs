using System.Net;

namespace ResourceManager.Core;

public sealed record ProjectPerson(string DeviceId, string Role);
public sealed record ProjectCommit(string Id, string Author, DateTimeOffset Time, string Message);
public sealed record ProjectDraft(string Name, string Description = "", string DefaultBranch = "main", string? FolderId = null,
    string TeamAlias = "", string TeamDirectory = "");
public sealed record ProjectMemberChange(string DeviceId, string Role, int Revision);
public sealed record ProjectArchive(bool Archived, int Revision);
public sealed record ProjectGrant(string Password);

public sealed record GitProject(string Id, string Name, string Description, string DefaultBranch, string? FolderId,
    string Owner, ProjectPerson[] Members, int Revision, bool Archived, DateTimeOffset Updated, ProjectCommit? Tip = null,
    string TeamAlias = "", string TeamDirectory = "", int OrganizationRevision = 0)
{
    public const string Feature = "git-projects-v1";
    public const string Route = "/api/v1/workspace/projects";
    public string Role(string device) => device == Owner ? "owner" :
        Members.FirstOrDefault(m => m.DeviceId == device)?.Role ?? "none";
    public bool CanManage(string device) => Role(device) is "admin" or "owner";
    public bool CanRead(string device) => Role(device) is "read" or "write" or "admin" or "owner";
    public bool CanPush(string device) => !Archived && Role(device) is "write" or "admin" or "owner";
    public static string Key(string id) => Guid.TryParseExact(id, "N", out var key)
        ? key.ToString("N") : throw new ArgumentException("项目编号无效。");
    public static string Remote(ServerBinding server, string id) =>
        WorkspaceProtocol.NormalizeAddress(server.Address) + Route + "/" + Key(id) + ".git";
}

public sealed partial class WorkspaceClient
{
    public Task<GitProject[]> ProjectsAsync(ServerBinding b, WorkspaceSession s, CancellationToken ct) =>
        SendJsonAsync<GitProject[]>(b, s, HttpMethod.Get, "projects", null, ct);

    public Task<GitProject> CreateProjectAsync(ServerBinding b, WorkspaceSession s, ProjectDraft draft, CancellationToken ct) =>
        SendJsonAsync<GitProject>(b, s, HttpMethod.Post, "projects", draft, ct);

    public Task<GitProject> SetProjectMemberAsync(ServerBinding b, WorkspaceSession s, string id, ProjectMemberChange change, CancellationToken ct) =>
        SendJsonAsync<GitProject>(b, s, HttpMethod.Put, $"projects/{GitProject.Key(id)}/members", change, ct);

    public Task<bool> RequestProjectAsync(ServerBinding b, WorkspaceSession s, string id, CancellationToken ct) =>
        SendJsonAsync<bool>(b, s, HttpMethod.Post, $"projects/{GitProject.Key(id)}/requests", null, ct);

    public Task<GitProject> ArchiveProjectAsync(ServerBinding b, WorkspaceSession s, string id, ProjectArchive change, CancellationToken ct) =>
        SendJsonAsync<GitProject>(b, s, HttpMethod.Put, $"projects/{GitProject.Key(id)}/archive", change, ct);

    public Task<ProjectCommit[]> ProjectHistoryAsync(ServerBinding b, WorkspaceSession s, string id, int limit, CancellationToken ct) =>
        SendJsonAsync<ProjectCommit[]>(b, s, HttpMethod.Get, $"projects/{GitProject.Key(id)}/history?limit={limit}", null, ct);

    internal Task<ProjectGrant> GetProjectGrantAsync(ServerBinding b, WorkspaceSession s, string id, CancellationToken ct) =>
        SendJsonAsync<ProjectGrant>(b, s, HttpMethod.Post, $"projects/{GitProject.Key(id)}/access", null, ct);
}
