namespace ResourceManager.Core;

public sealed record ProjectCheckout(string Server, string Project, string Path, string Remote);

public sealed partial class NodeStore
{
    public ProjectCheckout[] ProjectCheckouts(string serverId, string? id = null)
    {
        using var db = Open();
        using var read = Cmd(db, """
            SELECT project,path,remote FROM git_worktrees
            WHERE server=$server AND ($id IS NULL OR project=$id) ORDER BY path
            """, "$server", serverId, "$id", id);
        using var reader = read.ExecuteReader();
        var result = new List<ProjectCheckout>();
        while (reader.Read()) result.Add(new(serverId, reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return result.ToArray();
    }

    internal void RegisterCheckout(ProjectCheckout item)
    {
        using var db = Open();
        using var cmd = Cmd(db, """
            INSERT OR IGNORE INTO git_worktrees(path,server,project,remote) VALUES($path,$server,$id,$remote)
            """, "$server", item.Server, "$id", item.Project, "$path", item.Path, "$remote", item.Remote);
        if (cmd.ExecuteNonQuery() == 0) throw new InvalidOperationException("该路径已关联项目，请先检查本机关联。");
    }

    internal void ForgetCheckout(ProjectCheckout item)
    {
        using var db = Open();
        using var cmd = Cmd(db, "DELETE FROM git_worktrees WHERE path=$path AND server=$server AND project=$id",
            "$path", item.Path, "$server", item.Server, "$id", item.Project);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("本机关联已变化，请刷新。");
    }

    internal bool IsCheckout(string path)
    {
        using var db = Open();
        using var cmd = Cmd(db, "SELECT 1 FROM git_worktrees WHERE path=$path", "$path", path);
        return cmd.ExecuteScalar() != null;
    }
}
