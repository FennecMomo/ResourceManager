namespace ResourceManager.Core;

// A personal null directory inherits the team path. An empty path explicitly means unfiled.
// These are virtual display paths. No part of one ever becomes a filesystem path or Git ref.
public sealed record PersonalProjectInfo(string Alias = "", string? Directory = null);
public sealed record ProjectTeamEdit(string Alias, string Directory, int Revision);

public sealed record ProjectPresentation(GitProject Project, PersonalProjectInfo Personal)
{
    public string DisplayName => Personal.Alias.Length > 0 ? Personal.Alias :
        Project.TeamAlias.Length > 0 ? Project.TeamAlias : Project.Name;
    public string Directory => Personal.Directory ?? Project.TeamDirectory;
    public bool InDirectory(string? scope) => scope == null ||
        Directory.Equals(scope, StringComparison.OrdinalIgnoreCase) ||
        scope.Length > 0 && Directory.StartsWith(scope + "/", StringComparison.OrdinalIgnoreCase);
    public bool Matches(string query, Func<string, bool>? alternate = null) => new[] { Project.Id, Project.Name, Project.TeamAlias, Personal.Alias,
            Project.TeamDirectory, Directory, Project.DefaultBranch, Project.Description }
        .Any(value => value.Contains(query, StringComparison.OrdinalIgnoreCase) || alternate?.Invoke(value) == true);
}

public static class ProjectOrganization
{
    public const string Feature = "git-project-organization-v1";
    public const int MaxDepth = 8;
    public const int MaxPath = 320;

    public static string Alias(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length > 80 || value.Any(char.IsControl))
            throw new ArgumentException("备注名不能超过 80 个字符或包含换行。");
        return value;
    }

    public static string Directory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var parts = raw.Trim().Replace('\\', '/').Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length > MaxDepth || parts.Any(part => part is "" or "." or ".." || part.Length > 64 ||
                part.Any(char.IsControl)) || parts[0] == "未分类")
            throw new ArgumentException("目录最多 8 层，每层 1 到 64 个字符，不能使用空段、点路径或顶层“未分类”。");
        var value = string.Join('/', parts);
        if (value.Length > MaxPath) throw new ArgumentException("完整的项目目录路径不能超过 320 个字符。");
        return value;
    }

    public static IEnumerable<string> Parents(string path)
    {
        if (path == "") yield break;
        for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            yield return path[..i];
        yield return path;
    }

    public static string[] Paths(IEnumerable<string> paths) =>
        paths.SelectMany(Parents).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
}

public sealed partial class NodeStore
{
    public Dictionary<string, PersonalProjectInfo> PersonalProjects(string server)
    {
        using var db = Open();
        using var cmd = Cmd(db, "SELECT project,alias,directory FROM git_project_personal WHERE server=$server", "$server", server);
        using var reader = cmd.ExecuteReader();
        var map = new Dictionary<string, PersonalProjectInfo>();
        while (reader.Read()) map[reader.GetString(0)] = new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        return map;
    }

    public PersonalProjectInfo SavePersonalProject(string server, string id, PersonalProjectInfo info)
    {
        if (string.IsNullOrWhiteSpace(server)) throw new ArgumentException("未选择服务器。");
        var key = GitProject.Key(id);
        var value = new PersonalProjectInfo(ProjectOrganization.Alias(info.Alias),
            info.Directory == null ? null : ProjectOrganization.Directory(info.Directory));
        using var db = Open();
        using var cmd = value.Alias.Length == 0 && value.Directory == null
            ? Cmd(db, "DELETE FROM git_project_personal WHERE server=$server AND project=$id", "$server", server, "$id", key)
            : Cmd(db, """
                INSERT INTO git_project_personal(server,project,alias,directory) VALUES($server,$id,$alias,$directory)
                ON CONFLICT(server,project) DO UPDATE SET alias=excluded.alias,directory=excluded.directory
                """, "$server", server, "$id", key, "$alias", value.Alias, "$directory", value.Directory);
        cmd.ExecuteNonQuery();
        return value;
    }
}

public sealed partial class WorkspaceClient
{
    public Task<GitProject> OrganizeProjectAsync(ServerBinding b, WorkspaceSession s, string id,
        ProjectTeamEdit edit, CancellationToken ct) =>
        SendJsonAsync<GitProject>(b, s, HttpMethod.Put, $"projects/{GitProject.Key(id)}/organization", edit, ct);
}
