using System.Text;

namespace ResourceManager.Core;

public sealed record ProjectFile(string Path, string Code)
{
    public bool Conflict => Code.Contains('U') || Code is "AA" or "DD";
    public string State => Conflict ? "冲突" : Code == "??" ? "新增" : Code.Contains('D') ? "删除" :
        Code.Contains('A') ? "新增" : "修改";
}

public sealed record ProjectStatus(ProjectCheckout Checkout, string Branch, string? Head, string? RemoteHead,
    int Ahead, int Behind, ProjectFile[] Files, bool InProgress)
{
    public bool Diverged => Ahead > 0 && Behind > 0;
    public bool Clean => Files.Length == 0 && !InProgress;
    public string Summary => InProgress ? "有未完成的合并或变基" : Branch.Length == 0 ? "分离的 HEAD" :
        Diverged ? $"已分叉，领先 {Ahead}，落后 {Behind}" :
        (Files.Length > 0 ? $"{Files.Length} 项改动 · " : "") +
        (RemoteHead == null ? Head == null ? "暂无提交" : "尚无远程记录" :
            Behind > 0 ? $"落后 {Behind} 次提交" : Ahead > 0 ? $"领先 {Ahead} 次提交" : "提交一致");
}

// All operations are scoped to an explicitly selected worktree and server identity.
// Serialize mutations across both the WPF and MCP callers, including worktrees sharing a common .git.
public sealed partial class GitWorkspace(NodeStore store, WorkspaceClient client, ServerBinding server, WorkspaceSession session)
{
    private static readonly SemaphoreSlim Operations = new(1, 1);
    private static async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (!await Operations.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("另一个项目操作正在进行，请稍后重试。");
        try { return await action().ConfigureAwait(false); }
        finally { Operations.Release(); }
    }

    private static string FullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArgumentException("请选择本机绝对路径。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(root) == null) throw new ArgumentException("请选择工程目录，不能选择磁盘根目录。");
        return root;
    }

    private static async Task<GitResult> Exec(string path, CancellationToken ct, params string[] args)
    {
        await GitTools.Initialization.WaitAsync(ct).ConfigureAwait(false);
        return await GitTools.RunAsync(GitTools.Command(path, args), ct).ConfigureAwait(false);
    }
    private static async Task<string> Git(string path, CancellationToken ct, params string[] args) =>
        (await Exec(path, ct, args).ConfigureAwait(false)).Require();
    private string CurrentDevice => store.DeviceId;

    private async Task<GitProject> Accessible(string id, CancellationToken ct, bool push = false)
    {
        var list = await client.ProjectsAsync(server, session, ct).ConfigureAwait(false);
        var p = list.FirstOrDefault(p => p.Id == id && !p.Archived);
        if (p == null || push && !p.CanPush(CurrentDevice)) throw new InvalidOperationException("没有相应项目权限或项目已归档。");
        return p;
    }

    private ProjectCheckout Checkout(string id, string directory)
    {
        var path = FullPath(directory);
        return store.ProjectCheckouts(server.ServerId, id).SingleOrDefault(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("请先将此工作目录关联到指定的服务器项目。");
    }

    public Task<bool> UnlinkAsync(string id, string directory, CancellationToken ct) => Locked(() =>
    {
        store.ForgetCheckout(Checkout(id, directory));
        return Task.FromResult(true);
    }, ct);

    public static async Task<string> CurrentBranchAsync(string path, CancellationToken ct)
    {
        var branch = await Exec(FullPath(path), ct, "symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false);
        return branch.ExitCode == 1 ? "" : branch.Require();
    }

    private static async Task RequireGitAsync(CancellationToken ct)
    {
        await GitTools.Initialization.WaitAsync(ct).ConfigureAwait(false);
        if (!GitTools.Available) throw new InvalidOperationException("内置 Git 未就绪，请重启客户端并检查运行日志。");
        if (!GitTools.HasLfs) throw new InvalidOperationException("内置 Git LFS 未就绪，为避免大文件缺失，请重启客户端并检查运行日志。");
    }

    private static async Task RequireRoot(string path, CancellationToken ct)
    {
        if (!Directory.Exists(path) || !Path.Exists(Path.Combine(path, ".git")))
            throw new ArgumentException("未找到本地工程或 .git，请选择 Git 仓库根目录。");
        var top = await Git(path, ct, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (!FullPath(top).Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("工作目录与 Git 仓库不一致，请重新关联实际路径。");
    }

    private async Task CheckRemote(ProjectCheckout item, CancellationToken ct)
    {
        var expected = GitProject.Remote(server, item.Project);
        var fetch = await Git(item.Path, ct, "remote", "get-url", "--all", item.Remote).ConfigureAwait(false);
        var push = await Git(item.Path, ct, "remote", "get-url", "--push", "--all", item.Remote).ConfigureAwait(false);
        if (fetch != expected || push != expected)
            throw new InvalidOperationException("本地远程地址与目标项目不一致，已停止传输。请检查 Git 配置或重新关联。");
    }

    public Task<ProjectStatus> AttachAsync(string id, string directory, bool initialize, CancellationToken ct) =>
        Locked(async () =>
        {
            await RequireGitAsync(ct).ConfigureAwait(false);
            var p = await Accessible(id, ct);
            var path = FullPath(directory);
            if (store.IsCheckout(path)) throw new InvalidOperationException("该路径已关联项目。");
            if (initialize)
            {
                if (Path.Exists(Path.Combine(path, ".git"))) throw new InvalidOperationException("此处已有仓库，请选择关联已有仓库。");
                Directory.CreateDirectory(path);
                if ((await Exec(path, ct, "rev-parse", "--git-dir")).ExitCode == 0)
                    throw new ArgumentException("目录位于其他 Git 仓库内，请选择独立工程。");
                await Git(path, ct, "init", "--initial-branch=" + p.DefaultBranch);
                await Git(path, ct, "lfs", "install", "--local", "--skip-repo");
                await Templates(path, ct);
            }
            await RequireRoot(path, ct);
            var names = (await Git(path, ct, "remote")).Split('\n');
            var url = GitProject.Remote(server, id);
            var name = "rm-" + id[..10];
            for (var n = 2; names.Contains(name); n++)
            {
                if ((await Git(path, ct, "remote", "get-url", "--all", name)) == url &&
                    (await Git(path, ct, "remote", "get-url", "--push", "--all", name)) == url) break;
                name = "rm-" + id[..10] + "-" + n;
            }
            if (!names.Contains(name)) await Git(path, ct, "remote", "add", name, url);
            var item = new ProjectCheckout(server.ServerId, id, path, name);
            await CheckRemote(item, ct);
            store.RegisterCheckout(item);
            return await ReadStatus(item, ct);
        }, ct);

    public Task<ProjectStatus> CloneAsync(string id, string directory, CancellationToken ct) => Locked(async () =>
    {
        await RequireGitAsync(ct).ConfigureAwait(false);
        var project = await Accessible(id, ct);
        var path = FullPath(directory);
        if (store.IsCheckout(path) || File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new ArgumentException("克隆目标必须为未关联的空目录或新目录。");
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
        var connection = await client.GitConnectionAsync(server, session, id, ct);
        var name = "rm-" + id[..10];
        // Stage new destinations. Let git handle a user-selected empty folder in place to keep its ACLs.
        var existing = Directory.Exists(path);
        var stage = existing ? path : Path.Combine(parent, ".rm-clone-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Smart HTTP v0 does not advertise an unborn HEAD. Scope this fallback to this clone
            // so the user's global init.defaultBranch cannot strand the first commit on another branch.
            (await connection.RunAsync(parent, ct, "-c", "init.defaultBranch=" + project.DefaultBranch,
                "clone", "--origin", name, "--", connection.Url, stage)).Require();
            await Git(stage, ct, "lfs", "install", "--local", "--skip-repo");
            await RequireRoot(stage, ct);
            if (!existing) Directory.Move(stage, path);
        }
        catch
        {
            if (!existing) CleanStage(stage);
            throw;
        }
        var item = new ProjectCheckout(server.ServerId, id, path, name);
        store.RegisterCheckout(item);
        return await ReadStatus(item, ct);
    }, ct);

    private static void CleanStage(string stage)
    {
        // Only a newly created sibling with a random name. Do not recurse into worktree links.
        try
        {
            if (!Directory.Exists(stage) || File.GetAttributes(stage).HasFlag(FileAttributes.ReparsePoint)) return;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in new DirectoryInfo(stage).EnumerateFiles("*", opts))
                if (f.IsReadOnly) f.IsReadOnly = false;
            Directory.Delete(stage, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task Templates(string path, CancellationToken ct)
    {
        var unity = Directory.Exists(Path.Combine(path, "Assets")) && Directory.Exists(Path.Combine(path, "ProjectSettings"));
        var dotnet = Directory.EnumerateFiles(path, "*.csproj").Any() || Directory.EnumerateFiles(path, "*.sln*").Any();
        var web = File.Exists(Path.Combine(path, "package.json"));
        const string common = ".vs/\n.idea/\n*.user\n*.suo\n*.log\n.env\n.env.*\n!.env.example\n*.pfx\n*.keystore\n";
        var ignore = common + (unity ? "/[Ll]ibrary/\n/[Tt]emp/\n/[Oo]bj/\n/[Bb]uilds/\n/[Bb]uild/\n/[Ll]ogs/\n/[Uu]ser[Ss]ettings/\n/[Mm]emoryCaptures/\n/*.csproj\n/*.sln\n" : "") +
            (dotnet ? "[Bb]in/\n[Oo]bj/\n" : "") + (web ? "node_modules/\ndist/\n.next/\n" : "");
        async Task NewFile(string file, string text)
        {
            var selected = Path.Combine(path, file);
            if (Path.Exists(selected)) return;
            await using var output = new FileStream(selected, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await output.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        }
        await NewFile(".gitignore", ignore);
        var extensions = new[] { "fbx", "psd", "psb", "blend", "glb", "tif", "tiff", "tga", "exr", "wav", "mp4", "mov", "unitypackage" };
        await NewFile(".gitattributes", string.Concat(extensions.Select(ext =>
            "*." + string.Concat(ext.Select(c => $"[{c}{char.ToUpperInvariant(c)}]")) + " filter=lfs diff=lfs merge=lfs -text\n")));
    }

    private static async Task<string?> Ref(string path, string name, CancellationToken ct)
    {
        var git = await Exec(path, ct, "rev-parse", "--verify", "--quiet", name);
        return git.ExitCode == 1 ? null : git.Require();
    }

    public Task<ProjectStatus> StatusAsync(string id, string path, CancellationToken ct) =>
        ReadStatus(Checkout(id, path), ct);

    public async Task<ProjectCommit[]> LocalHistoryAsync(string id, string path, int limit, CancellationToken ct)
    {
        var item = Checkout(id, path);
        await RequireRoot(item.Path, ct);
        return await GitTools.HistoryAsync(item.Path, limit, ct);
    }

    private static async Task<ProjectStatus> ReadStatus(ProjectCheckout item, CancellationToken ct)
    {
        var path = item.Path;
        await RequireRoot(path, ct);
        var branch = await CurrentBranchAsync(path, ct);
        var head = await Ref(path, "HEAD", ct);
        var remote = branch == "" ? null : await Ref(path, $"refs/remotes/{item.Remote}/{branch}", ct);
        int ahead = 0, behind = 0;
        if (head != null && remote != null && remote != head)
        {
            var counts = (await Git(path, ct, "rev-list", "--count", "--left-right", head + "..." + remote)).Split('\t');
            ahead = int.Parse(counts[0]);
            behind = int.Parse(counts[1]);
        }
        else if (head == null && remote != null) behind = int.Parse(await Git(path, ct, "rev-list", "--count", remote));
        var output = await Git(path, ct, "status", "--porcelain=v1", "--no-renames", "--untracked-files=all", "-z");
        var files = output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(row => new ProjectFile(row[3..], row[..2])).ToArray();
        var gitDir = await Git(path, ct, "rev-parse", "--absolute-git-dir");
        var busy = files.Any(x => x.Conflict) || new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply",
            "rebase-merge", "sequencer", "BISECT_LOG", "index.lock" }.Any(file => Path.Exists(Path.Combine(gitDir, file)));
        return new(item, branch, head, remote, ahead, behind, files, busy);
    }

    private static void CheckState(ProjectStatus status, string? expectedHead, string? expectedBranch)
    {
        if (status.InProgress) throw new InvalidOperationException("仓库有未完成的操作或冲突，请先在 Git 中处理。");
        if (status.Branch.Length == 0) throw new InvalidOperationException("当前处于分离的 HEAD，请先切回分支。");
        if (expectedHead != null && expectedHead != (status.Head ?? "") || expectedBranch != null && expectedBranch != status.Branch)
            throw new InvalidOperationException("分支或提交已变化，请刷新后再试。");
    }

    public Task<ProjectStatus> CommitAsync(string id, string path, string[] files, string message,
        string expectedHead, string expectedBranch, CancellationToken ct) => Locked(async () =>
    {
        await RequireGitAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(message) || message.Length > 2000 || message.Contains('\0'))
            throw new ArgumentException("请填写不超过 2000 字的提交说明。");
        if (files is not { Length: > 0 }) throw new ArgumentException("请选择要提交的文件。");
        var item = Checkout(id, path);
        var status = await ReadStatus(item, ct);
        CheckState(status, expectedHead, expectedBranch);
        var changes = status.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var selected = files.Distinct(StringComparer.Ordinal).Select(file =>
        {
            if (string.IsNullOrEmpty(file) || !changes.TryGetValue(file, out var change) || file.EndsWith('/') ||
                !StoredPaths.Valid(file) || Directory.Exists(Path.Combine(item.Path, file)))
                throw new ArgumentException("请从最新改动列表中逐项选择普通文件，不支持整目录、子模块或路径通配符。");
            if (change.Code != "??" && change.Code[0] != ' ' && change.Code[1] != ' ')
                throw new InvalidOperationException($"“{file}”已有部分暂存的改动，请先在 Git 中核对。");
            return change;
        }).ToArray();
        // A NUL-separated literal list handles Unicode, spaces and command-line length limits.
        // --only keeps other staged changes out of this commit without resetting the user's index.
        var spec = Path.Combine(store.DataDirectory, $"project-paths-{Guid.NewGuid():N}.tmp");
        var flags = new[] { "--pathspec-from-file=" + spec, "--pathspec-file-nul" };
        async Task Paths(IEnumerable<ProjectFile> subset)
        {
            await File.WriteAllTextAsync(spec, string.Concat(subset.Select(f => f.Path + "\0")), new UTF8Encoding(false), ct);
        }
        try
        {
            var untracked = selected.Where(f => f.Code == "??").ToArray();
            if (untracked.Length > 0)
            {
                await Paths(untracked);
                await Git(item.Path, ct, ["--literal-pathspecs", "add", "--intent-to-add", .. flags]);
            }
            await Paths(selected);
            var profile = store.GetSettings().Profile;
            var start = GitTools.Command(item.Path, ["--literal-pathspecs", "commit", "--only", "-m", message.Trim(), .. flags]);
            // Respect an existing Git identity. A fresh machine can commit without modifying global settings.
            if ((await Exec(item.Path, ct, "config", "--get", "user.name")).ExitCode == 1)
                start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = profile.Nickname;
            if ((await Exec(item.Path, ct, "config", "--get", "user.email")).ExitCode == 1)
                start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = profile.DeviceId + "@workspace.local";
            (await GitTools.RunAsync(start, ct)).Require();
        }
        finally { File.Delete(spec); }
        return await ReadStatus(item, ct);
    }, ct);

    public Task<ProjectStatus> FetchAsync(string id, string path, CancellationToken ct) =>
        Synchronize(id, path, "fetch", null, null, ct);
    public Task<ProjectStatus> PullAsync(string id, string path, string expectedHead, string expectedBranch, CancellationToken ct) =>
        Synchronize(id, path, "pull", expectedHead, expectedBranch, ct);
    public Task<ProjectStatus> PushAsync(string id, string path, string expectedHead, string expectedBranch, CancellationToken ct) =>
        Synchronize(id, path, "push", expectedHead, expectedBranch, ct);

    private Task<ProjectStatus> Synchronize(string id, string path, string action, string? expectedHead, string? branch,
        CancellationToken ct) => Locked(async () =>
    {
        await RequireGitAsync(ct).ConfigureAwait(false);
        var project = await Accessible(id, ct, action == "push");
        var item = Checkout(id, path);
        var before = await ReadStatus(item, ct);
        if (action != "fetch") CheckState(before, expectedHead, branch);
        if (action == "pull" && !before.Clean) throw new InvalidOperationException("本地有未提交修改，请先提交或自行暂存到 stash。");
        await CheckRemote(item, ct);
        var connection = await client.GitConnectionAsync(server, session, id, ct);
        async Task Run(params string[] args) => (await connection.RunAsync(item.Path, ct, args)).Require();
        await Run("fetch", "--no-tags", "--no-recurse-submodules", "--no-write-fetch-head", "--prune", item.Remote,
            $"+refs/heads/*:refs/remotes/{item.Remote}/*");
        var state = await ReadStatus(item, ct);
        if (action == "fetch") return state;
        CheckState(state, expectedHead, branch);
        if (state.Diverged) throw new InvalidOperationException("本地与服务器的提交已分叉，请先在 Git 中处理合并。未覆盖任一方的文件。");
        if (action == "pull")
        {
            if (state.RemoteHead == null) throw new InvalidOperationException("服务器没有当前分支，请检查分支或先推送。");
            if (!state.Clean) throw new InvalidOperationException("工作目录刚刚发生变化，请先检查本地修改。");
            if (state.Behind > 0)
            {
                await Run("lfs", "fetch", item.Remote, state.RemoteHead);
                var latest = await ReadStatus(item, ct);
                CheckState(latest, expectedHead, branch);
                if (!latest.Clean) throw new InvalidOperationException("本地有新改动，已停止更新。");
                await Run("-c", "submodule.recurse=false", "merge", "--ff-only", "--no-edit", "--no-overwrite-ignore", state.RemoteHead);
            }
        }
        else
        {
            if (state.Head == null) throw new InvalidOperationException("请先创建本地提交。");
            if (state.Behind > 0) throw new InvalidOperationException("远程分支已有新提交，请先拉取。");
            if (project.Tip == null && state.Branch != project.DefaultBranch)
                throw new InvalidOperationException($"空仓库首次推送须使用默认分支 {project.DefaultBranch}。请先在 Git 中切换分支。");
            if (state.Head != state.RemoteHead)
            {
                // Upload objects before publishing the commit, including history on the first push.
                if (state.RemoteHead == null) await Run("lfs", "push", "--all", item.Remote, state.Head);
                else await Run("lfs", "push", item.Remote, state.Head);
                await Run("push", "--porcelain", "--no-follow-tags", "--recurse-submodules=no",
                    item.Remote, $"{state.Head}:refs/heads/{state.Branch}");
            }
        }
        return await ReadStatus(item, ct);
    }, ct);
}
