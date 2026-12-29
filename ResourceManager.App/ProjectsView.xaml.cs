using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ResourceManager.Core;
using Button = System.Windows.Controls.Button;
using ServerRow = ResourceManager.App.MainWindow.ServerTabRow;

namespace ResourceManager.App;

public partial class ProjectsView : System.Windows.Controls.UserControl
{
    internal sealed record Card(GitProject Project, string Role, string Info, string Summary)
    {
        public string DisplayName { get; init; } = Project.Name;
        public string Location { get; init; } = "";
        public Visibility LocationVisible => Show(Location.Length > 0);
        public Visibility OrganizeVisible => Show(!Project.Archived);
    }
    internal sealed record FileChoice(ProjectFile File)
    {
        public bool Selected { get; set; }
    }
    private sealed record HistoryRow(string Id, string Message, string Attribution)
    {
        public string ShortId => Id[..Math.Min(8, Id.Length)];
    }
    private sealed record LocalFolder(ProjectCheckout Checkout)
    {
        public string Name => Path.GetFileName(Checkout.Path);
        public string Full => Checkout.Path;
    }
    private sealed record Choice(string Id, string Name, string? Role = null);

    private WorkspaceClient client = null!;
    private NodeStore store = null!;
    private string device = "";
    private ServerRow? server;
    private Action? changed;
    private Action<string>? openResources;
    private CancellationToken lifetime;
    private CancellationTokenSource? work;
    private LibraryFolder[] folders = [];
    private GitProject[] projects = [];
    private GitProject? selected;
    private ProjectStatus? status;
    private string query = "";
    private string? editor;
    private string? transferTarget;
    private bool refreshing;
    private ServerRow? bridgeWriter;
    private FileChoice[] choices = [];

    internal bool Busy => work != null || bridgeWriter != null;
    internal bool Locked => Busy || editor != null || CommitText.Text.Length > 0 || choices.Any(x => x.Selected);
    internal bool Editing(ServerRow row) => bridgeWriter == row || server == row && Locked;
    internal bool Available => server is { Status: "在线", Session: not null, SupportsGitProjects: true };
    internal bool InDetails => selected != null;
    private string ProjectIdValue => selected!.Id;
    private ProjectCheckout? Local => (Paths.SelectedItem as LocalFolder)?.Checkout;
    private WorkspaceSession Session => server?.Session ?? throw new IOException("服务器已断开，请恢复连接后刷新。");
    private GitWorkspace Workspace => new(store, client, server!.Binding, Session);
    private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public ProjectsView() => InitializeComponent();

    internal void Initialize(NodeStore data, WorkspaceClient workspace, Action onChange, Action<string> navigate, CancellationToken token)
    {
        store = data;
        device = store.GetSettings().Profile.DeviceId;
        client = workspace;
        changed = onChange;
        openResources = navigate;
        lifetime = token;
    }

    internal void Open(ServerRow row, LibraryFolder[] catalogFolders, string? initialDirectory = null)
    {
        if (Locked) return;
        if (server != row) { Close(); directoryScope = initialDirectory; }
        server = row;
        folders = catalogFolders.Where(f => string.IsNullOrEmpty(f.ParentId)).ToArray();
        if (!Available)
        {
            projects = [];
            IndexDirectories();
            Display(null);
            Report(row.Status != "在线" ? "请连接服务器后刷新项目。" :
                "服务器未启用 Git 项目。请升级到自带 Git 的 Windows 服务端 0.13.1 或更高版本，或检查服务器日志。", true);
            return;
        }
        Run("正在读取项目…", ct => Reload(selected?.Id, Local?.Path, ct));
    }

    internal void Close()
    {
        work?.Cancel();
        server = null;
        directoryScope = null;
        personal.Clear();
        organizing = null;
        projects = [];
        folders = [];
        query = "";
        editor = null;
        Display(null);
        Report("");
    }

    internal void SetBridgeBusy(ServerRow? row)
    {
        bridgeWriter = row;
        Body.IsEnabled = !Busy;
        changed?.Invoke();
    }

    internal async Task RefreshFromBridgeAsync(ServerRow row, LibraryFolder[] catalogFolders, CancellationToken ct)
    {
        if (Visibility != Visibility.Visible) return;
        if (server != row)
        {
            Close();
            server = row;
            folders = catalogFolders.Where(f => string.IsNullOrEmpty(f.ParentId)).ToArray();
        }
        try
        {
            Report("");
            await Reload(selected?.Id, Local?.Path, ct);
        }
        catch (Exception ex)
        {
            // A display refresh cannot change the outcome of the caller's completed Git operation.
            Report("项目视图刷新失败，请稍后刷新。" + ex.Message, true);
        }
    }

    private async void Run(string label, Func<CancellationToken, Task> action)
    {
        if (Busy) return;
        if (!Available) { Report("服务器当前未连接或未启用 Git 项目，请连接后刷新。", true); return; }
        var row = server!;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime, row.Cancellation?.Token ?? default);
        work = cancel;
        Body.IsEnabled = false;
        CancelWork.Visibility = Visibility.Visible;
        changed?.Invoke();
        Report(label);
        try { await action(cancel.Token); if (Message.Text == label) Report(""); }
        catch (OperationCanceledException) { Report("操作已中断，请刷新核对本地和服务器的最新状态。", true); }
        catch (Exception ex) { Report(ex.Message, true); }
        finally
        {
            work = null;
            Body.IsEnabled = !Busy;
            CancelWork.Visibility = Visibility.Collapsed;
            changed?.Invoke();
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => work?.Cancel();
    private void Report(string text, bool error = false)
    {
        Message.Text = text;
        Message.Foreground = new System.Windows.Media.SolidColorBrush(error
            ? System.Windows.Media.Color.FromRgb(167, 50, 50) : System.Windows.Media.Color.FromRgb(37, 83, 141));
        Notice.Visibility = Show(text.Length > 0);
    }

    private static string Role(string role) => role switch
    {
        "owner" => "所有者", "admin" => "管理员", "write" => "开发成员", "read" => "只读成员",
        "pending" => "待审批", _ => "未授权"
    };
    private string MemberName(string id) => server?.Members.FirstOrDefault(m => m.DeviceId == id)?.Nickname ?? id;
    private string FolderName(GitProject p) => folders.FirstOrDefault(f => f.Id == p.FolderId)?.Name ?? "";
    private static string When(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    internal void Filter(string value)
    {
        query = value.Trim();
        if (server == null) return;
        if (selected != null && query.Length > 0 && !Locked) Display(null);
        var local = store.ProjectCheckouts(server.Binding.ServerId).ToLookup(x => x.Project);
        var rows = projects.Select(Present).Where(item => item.InDirectory(directoryScope) &&
            (item.Matches(query) || FolderName(item.Project).Contains(query, StringComparison.OrdinalIgnoreCase) ||
             MemberName(item.Project.Owner).Contains(query, StringComparison.OrdinalIgnoreCase) ||
             item.Project.Members.Any(m => MemberName(m.DeviceId).Contains(query, StringComparison.OrdinalIgnoreCase))))
            .Select(item =>
            {
                var p = item.Project;
                var bound = local[p.Id].Count();
                var link = bound == 0 ? "未关联本机" : $"{bound} 个本地目录";
                var folder = FolderName(p);
                var pending = p.Members.Count(m => m.Role == "pending");
                var info = p.DefaultBranch + "   ·   " + link + (folder == "" ? "" : "   ·   " + folder)
                    + (pending == 0 ? "" : $"   ·   {pending} 个申请");
                var detail = p.Tip is { } tip ? $"{When(tip.Time)}   {tip.Author}   {tip.Message}" :
                    p.Description.Length != 0 ? p.Description : "暂无提交";
                var path = item.Directory == "" ? "" : Caption(item.Directory);
                if (item.DisplayName != p.Name)
                    path = "仓库名  " + p.Name + (path == "" ? "" : "   ·   " + path);
                return new Card(p, p.Archived ? "已归档" : Role(p.Role(device)), info, detail)
                    { DisplayName = item.DisplayName, Location = path };
            }).ToArray();
        Catalog.ItemsSource = rows;
        Count.Text = $"{Caption(directoryScope)}  ·  {rows.Length}";
        Empty.Visibility = Show(rows.Length == 0 && Available);
        Empty.Text = query.Length == 0 ? "暂无项目，可以新建项目或申请加入。" : "没有匹配的项目";
    }

    private async Task Reload(string? id, string? path, CancellationToken ct)
    {
        projects = await client.ProjectsAsync(server!.Binding, Session, ct);
        ct.ThrowIfCancellationRequested();
        IndexDirectories();
        var target = projects.FirstOrDefault(p => p.Id == id);
        if (target == null || target.Archived)
        {
            Display(null);
            if (id != null && target == null) Report("该项目已归档或你的访问权限已变更。");
            return;
        }
        await Details(target, path, ct);
    }

    private void Display(GitProject? project)
    {
        selected = project;
        editor = null;
        Form.Visibility = Visibility.Collapsed;
        Detail.Visibility = Show(project != null);
        Overview.Visibility = Show(project == null);
        status = null;
        choices = [];
        Files.ItemsSource = History.ItemsSource = null;
        CommitText.Clear();
        if (project == null)
        {
            Paths.ItemsSource = null;
            if (server != null) Filter(query);
            else Catalog.ItemsSource = null;
        }
        changed?.Invoke();
    }

    private void OpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Card item }) return;
        if (item.Project.Archived)
        {
            selected = item.Project;
            Edit("restore", "恢复项目", "恢复", $"恢复“{item.DisplayName}”并重新开放原成员的访问权限？");
        }
        else Run("正在打开项目…", ct => Details(item.Project, null, ct));
    }

    private async Task Details(GitProject p, string? path, CancellationToken ct)
    {
        Display(p);
        UpdateTitle(p);
        var folder = FolderName(p);
        Related.Content = "资源 · " + folder;
        Related.Visibility = Show(folder != "");
        Members.Content = p.Members.Any(m => m.Role == "pending") ? "成员 · 待审批" : "成员";
        var paths = store.ProjectCheckouts(server!.Binding.ServerId, p.Id).Select(b => new LocalFolder(b)).ToArray();
        refreshing = true;
        Paths.ItemsSource = paths;
        Paths.SelectedItem = paths.FirstOrDefault(b => b.Full == path) ?? paths.FirstOrDefault();
        refreshing = false;
        Paths.Visibility = Unlink.Visibility = Show(Local != null);
        NoPath.Visibility = Show(Local == null);
        await LocalView(ct);
    }

    private async Task LocalView(CancellationToken ct)
    {
        status = null;
        var item = Local;
        SyncBar.Visibility = Show(item != null);
        Fetch.IsEnabled = Push.IsEnabled = Pull.IsEnabled = false;
        Branch.Text = "正在检查工作目录…";
        Files.ItemsSource = choices = [];
        History.ItemsSource = null;
        if (item != null)
        {
            try { status = await Workspace.StatusAsync(item.Project, item.Path, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Branch.Text = "本机目录不可用";
                Report(ex.Message, true);
            }
        }
        if (status != null)
        {
            Branch.Text = $"{status.Branch}   ·   {status.Summary}";
            Fetch.IsEnabled = true;
            Pull.IsEnabled = status.Clean && !status.Diverged && status.Branch != "";
            Push.IsEnabled = selected!.CanPush(device) && status.Head != null && !status.InProgress && status.Branch != "" && status.Behind == 0;
            choices = status.Files.Select(f => new FileChoice(f)).ToArray();
            Files.ItemsSource = choices;
        }
        refreshing = true;
        Page.ItemsSource = status == null ? new[] { "服务器历史" } : ["本地修改", "本机历史", "服务器历史"];
        Page.SelectedIndex = status is { Files.Length: > 0 } ? 0 : Page.Items.Count - 1;
        refreshing = false;
        await LoadPage(ct);
    }

    private async Task LoadPage(CancellationToken ct)
    {
        var changes = Page.SelectedItem as string == "本地修改";
        Changes.Visibility = Show(changes);
        History.Visibility = Show(!changes);
        NoHistory.Visibility = Visibility.Collapsed;
        ListTitle.Text = "";
        if (changes) { FileControls(); return; }
        History.ItemsSource = null;
        var local = Page.SelectedItem as string == "本机历史";
        var list = local ? await Workspace.LocalHistoryAsync(ProjectIdValue, Local!.Path, 50, ct) :
            await client.ProjectHistoryAsync(server!.Binding, Session, ProjectIdValue, 50, ct);
        History.ItemsSource = list.Select(x => new HistoryRow(x.Id, x.Message, $"{x.Author}   ·   {When(x.Time)}")).ToArray();
        ListTitle.Text = (local ? status!.Branch : selected!.DefaultBranch) + "   ·   " +
            (list.Length == 50 ? "最近 50 条" : $"{list.Length} 条提交");
        NoHistory.Visibility = Show(list.Length == 0);
    }

    private void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshing && selected != null && Page.SelectedItem != null) Run("正在读取记录…", LoadPage);
    }
    private void CheckoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshing && selected != null && Local != null) Run("正在切换工作目录…", LocalView);
    }
    private void BackClick(object sender, RoutedEventArgs e) { Display(null); Report(""); }
    private void RelatedClick(object sender, RoutedEventArgs e) { if (selected?.FolderId is { } folder) openResources?.Invoke(folder); }
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        try { System.Windows.Clipboard.SetText(ProjectIdValue); Report("已复制项目编号。"); }
        catch (Exception ex) { Report(ex.Message, true); }
    }

    private void FileControls()
    {
        var count = choices.Count(x => x.Selected);
        bool editing = count > 0 || CommitText.Text.Length > 0;
        Back.IsEnabled = Related.IsEnabled = Organize.IsEnabled = Members.IsEnabled = Clone.IsEnabled = Attach.IsEnabled = Unlink.IsEnabled =
            Paths.IsEnabled = Page.IsEnabled = !editing;
        Fetch.IsEnabled = !editing && status != null;
        Pull.IsEnabled = !editing && status is { Clean: true, Diverged: false, Branch.Length: > 0 };
        Push.IsEnabled = !editing && status is { InProgress: false, Head: not null, Behind: 0, Branch.Length: > 0 } && selected?.CanPush(device) == true;
        CommitHint.Visibility = Show(CommitText.Text.Length == 0);
        AllFiles.IsChecked = count > 0 && count == choices.Length;
        AllFiles.IsEnabled = choices.Length != 0;
        Clean.Visibility = Show(choices.Length == 0);
        Commit.IsEnabled = count > 0 && !string.IsNullOrWhiteSpace(CommitText.Text) && status is { InProgress: false, Branch.Length: > 0 };
        CommitPush.IsEnabled = Commit.IsEnabled && selected?.CanPush(device) == true && status?.Behind == 0;
        if (Page.SelectedItem as string == "本地修改") ListTitle.Text = $"已选 {count} / {choices.Length}";
        changed?.Invoke();
    }

    private void CommitTextChanged(object sender, TextChangedEventArgs e)
    {
        if (CommitHint != null) FileControls();
    }
    private void SelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in choices) item.Selected = AllFiles.IsChecked == true;
        Files.Items.Refresh();
        FileControls();
    }
    private void FileClick(object sender, RoutedEventArgs e) => FileControls();

    private void CommitClick(object sender, RoutedEventArgs e)
    {
        if (status is not { } before) return;
        var push = sender == CommitPush;
        var paths = choices.Where(x => x.Selected).Select(x => x.File.Path).ToArray();
        Run("正在提交选中的修改…", async ct =>
        {
            var workspace = Workspace;
            var result = await workspace.CommitAsync(ProjectIdValue, before.Checkout.Path, paths, CommitText.Text,
                before.Head ?? "", before.Branch, ct);
            choices = [];
            CommitText.Clear();
            FileControls();
            if (push)
            {
                Report("本地已提交，正在推送…");
                try { await workspace.PushAsync(ProjectIdValue, result.Checkout.Path, result.Head!, result.Branch, ct); }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested) await LocalView(ct);
                    Report("本地已提交。请检查服务器再重试推送。" + ex.Message, true);
                    return;
                }
            }
            await Reload(ProjectIdValue, result.Checkout.Path, ct);
            Report(push ? "已提交并推送。" : "已在本地提交。");
        });
    }

    private void FetchClick(object sender, RoutedEventArgs e) => Sync("检查更新");
    private void PullClick(object sender, RoutedEventArgs e) => Sync("拉取");
    private void PushClick(object sender, RoutedEventArgs e) => Sync("推送");
    private void Sync(string operation)
    {
        if (status is not { } before) return;
        Run($"正在{operation}…", async ct =>
        {
            var w = Workspace;
            var path = before.Checkout.Path;
            var id = ProjectIdValue;
            try
            {
                if (operation == "检查更新") await w.FetchAsync(id, path, ct);
                else if (operation == "拉取") await w.PullAsync(id, path, before.Head ?? "", before.Branch, ct);
                else await w.PushAsync(id, path, before.Head ?? "", before.Branch, ct);
            }
            catch (InvalidOperationException)
            {
                await LocalView(ct);
                throw;
            }
            await Reload(id, path, ct);
            Report(operation + "完成。");
        });
    }

    private const string RemoteOnly = "仅创建服务器仓库";
    private const string Existing = "关联已有 Git 仓库";
    private const string NewRepo = "在本机工程初始化 Git";

    private void Edit(string operation, string title, string confirm, string explanation = "")
    {
        editor = operation;
        Report("");
        Overview.Visibility = Detail.Visibility = Visibility.Collapsed;
        Form.Visibility = Visibility.Visible;
        FormTitle.Text = title;
        Confirm.Content = confirm;
        Confirm.IsEnabled = true;
        Confirm.Visibility = Visibility.Visible;
        Discard.Content = "取消";
        Explanation.Text = explanation;
        NewFields.Visibility = Show(operation == "create");
        OrganizationPreview.Visibility = OrganizationFields.Visibility = Show(operation is "create" or "organize");
        ModeFields.Visibility = Show(operation is "create" or "attach");
        PathFields.Visibility = Show(operation == "clone");
        RequestFields.Visibility = Show(operation == "request");
        MemberFields.Visibility = Show(operation == "members");
        Archive.Visibility = Show(operation == "members" && selected?.Owner == device);
        EditorScroll.ScrollToHome();
        changed?.Invoke();
    }

    internal void Create()
    {
        if (!Available || Locked) return;
        Edit("create", "新建 Git 项目", "创建");
        ProjectName.Clear();
        SetupOrganization(null);
        DefaultBranch.Text = "main";
        Notes.Clear();
        LocalPath.Clear();
        Folder.ItemsSource = new[] { new Choice("", "暂不关联") }.Concat(folders.Select(f => new Choice(f.Id, f.Name))).ToArray();
        Folder.SelectedIndex = 0;
        Mode.ItemsSource = new[] { RemoteOnly, Existing, NewRepo };
        Mode.SelectedIndex = 0;
    }

    internal void Request()
    {
        if (!Available || Locked) return;
        ProjectId.Clear();
        Edit("request", "申请加入项目", "发送申请", "请向项目成员取得项目编号。管理员批准后，刷新即可查看仓库。");
    }

    private void CloneClick(object sender, RoutedEventArgs e)
    {
        LocalPath.Clear();
        Edit("clone", "克隆到本机", "克隆", "选择新的工程目录或已有空目录。克隆会一并下载当前版本的 LFS 文件。");
        PathLabel.Text = "目标目录";
    }

    private void AttachClick(object sender, RoutedEventArgs e)
    {
        LocalPath.Clear();
        Edit("attach", "关联本地工程", "关联");
        Mode.ItemsSource = new[] { Existing, NewRepo };
        Mode.SelectedIndex = 0;
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PathFields == null || Mode.SelectedItem is not string value) return;
        PathFields.Visibility = Show(value != RemoteOnly);
        PathLabel.Text = "工程根目录";
        DefaultBranch.IsReadOnly = value == Existing;
        Explanation.Text = value switch
        {
            Existing => "保留已有历史和远程地址。仅添加本机关联和独立远程，推送需单独操作。",
            NewRepo => "在选定目录初始化 Git，补充缺失的忽略规则和 LFS 规则。请检查改动后再提交与推送。",
            _ => "新仓库仅所有者可见。关联资源目录不会自动授权源码访问。"
        };
    }

    private async void BrowseClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = PathLabel.Text };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
        {
            LocalPath.Text = picker.FolderName;
            await InferBranch();
        }
    }
    private async void PathFocusLost(object sender, KeyboardFocusChangedEventArgs e) => await InferBranch();
    private async Task InferBranch()
    {
        if (editor != "create" || Mode.SelectedItem as string != Existing || LocalPath.Text.Length == 0) return;
        var path = LocalPath.Text.Trim();
        try
        {
            var branch = await GitWorkspace.CurrentBranchAsync(path, lifetime);
            if (editor == "create" && Mode.SelectedItem as string == Existing && path == LocalPath.Text.Trim())
                DefaultBranch.Text = branch;
        }
        catch (Exception) { /* Final submission validates path and branch again. */ }
    }

    private void UnlinkClick(object sender, RoutedEventArgs e) =>
        Edit("unlink", "解除本机关联", "确认解除", $"仅从本机项目列表解除目录 {Local?.Path} 的关联。保留本地文件、未提交修改、Git 远程和服务器仓库。");

    private void ArchiveClick(object sender, RoutedEventArgs e) =>
        Edit("archive", "归档项目", "确认归档", $"归档“{selected?.Name}”后，其他成员无法再访问服务器仓库。已克隆的本地工程不受影响。所有者可以恢复。");

    private void MembersClick(object sender, RoutedEventArgs e)
    {
        if (selected is not { } p) return;
        var admin = p.CanManage(device);
        Edit("members", Present(p).DisplayName + " · 成员", "保存权限", admin ? "只读成员可克隆和拉取，开发成员可推送。管理员还可分配读写权限。" : "");
        var all = server!.Members.Select(m => m.DeviceId).Concat(p.Members.Select(m => m.DeviceId)).Append(p.Owner).Distinct()
            .Select(id => new Choice(id, $"{MemberName(id)}  ·  {id[..Math.Min(id.Length, 8)]}", Role(p.Role(id))))
            .OrderBy(m => m.Id != p.Owner).ThenBy(m => p.Role(m.Id) != "pending").ThenBy(m => m.Name).ToArray();
        Roster.ItemsSource = all.Where(m => p.Role(m.Id) != "none").ToList();
        GrantFields.Visibility = Confirm.Visibility = Show(admin);
        Discard.Content = "返回";
        var candidates = all.Where(m => m.Id != p.Owner && (p.Owner == device || p.Role(m.Id) != "admin")).ToArray();
        Member.ItemsSource = candidates;
        Member.SelectedIndex = candidates.Length == 0 ? -1 : 0;
        Confirm.IsEnabled = candidates.Length > 0;
    }

    private void MemberChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Member.SelectedItem is not Choice person || selected is not { } p) return;
        var roles = new List<Choice> { new("read", Role("read")), new("write", Role("write")) };
        if (p.Owner == device) roles.Add(new("admin", Role("admin")));
        if (p.Role(person.Id) != "none") roles.Add(new("none", p.Role(person.Id) == "pending" ? "拒绝申请" : "撤销权限"));
        if (p.Owner == device && p.CanRead(person.Id)) roles.Add(new("owner", "转交所有权"));
        Permission.ItemsSource = roles;
        Permission.SelectedItem = roles.FirstOrDefault(r => r.Id == p.Role(person.Id)) ?? roles.First();
    }

    private void DiscardClick(object sender, RoutedEventArgs e)
    {
        if (editor is "archive" or "transfer" or "revoke") { MembersClick(sender, e); return; }
        var details = selected is { Archived: false };
        editor = null;
        Form.Visibility = Visibility.Collapsed;
        Overview.Visibility = Show(!details);
        Detail.Visibility = Show(details);
        if (!details) selected = null;
        Report("");
        changed?.Invoke();
    }

    private void ConfirmClick(object sender, RoutedEventArgs e)
    {
        if (editor == "members" && Member.SelectedItem is Choice member && Permission.SelectedItem is Choice role &&
            role.Id is "owner" or "none")
        {
            transferTarget = member.Id;
            if (role.Id == "owner")
                Edit("transfer", "转交项目所有权", "确认转交", $"将“{selected!.Name}”转交给 {member.Name} 后，本机将成为管理员。");
            else Edit("revoke", role.Name, "确认", $"确认对 {member.Name} 执行“{role.Name}”？已有本地副本不会删除。");
            return;
        }
        Run("正在处理项目…", Save);
    }

    private async Task Save(CancellationToken ct)
    {
        var binding = server!.Binding;
        var session = Session;
        var operation = editor;
        var id = selected?.Id;
        var path = Local?.Path;
        string success = "项目已更新。";
        switch (operation)
        {
            case "organize":
                await SaveOrganization(ct);
                return;
            case "request":
                await client.RequestProjectAsync(binding, session, ProjectId.Text.Trim(), ct);
                success = "申请已提交，请等待项目管理员处理。";
                id = null;
                break;
            case "create":
            case "attach":
            case "clone":
                path = LocalPath.Text.Trim();
                var connect = operation != "create" || Mode.SelectedItem as string != RemoteOnly;
                var init = Mode.SelectedItem as string == NewRepo;
                var branch = DefaultBranch.Text.Trim();
                if (connect)
                {
                    if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("请选择本机工程的绝对路径。");
                    if (operation != "clone" && !init)
                    {
                        if (!Path.Exists(Path.Combine(path, ".git"))) throw new ArgumentException("请选择已有 Git 仓库根目录。");
                        branch = await GitWorkspace.CurrentBranchAsync(path, ct);
                        if (branch == "") throw new ArgumentException("请先在 Git 中切换到分支。");
                    }
                    if (operation != "clone" && init && Path.Exists(Path.Combine(path, ".git")))
                        throw new ArgumentException("此目录已包含仓库，请选择关联已有 Git 仓库。");
                }
                if (operation == "create")
                {
                    var folder = (Folder.SelectedItem as Choice)?.Id;
                    var (mine, alias, directory) = ReadOrganization();
                    if ((alias != "" || directory != "") && !server.SupportsProjectOrganization)
                        throw new InvalidOperationException("服务端尚不支持团队整理，请刷新后重试。");
                    var created = await client.CreateProjectAsync(binding, session,
                        new(ProjectName.Text, Notes.Text, branch, string.IsNullOrEmpty(folder) ? null : folder, alias, directory), ct);
                    id = created.Id;
                    if (mine != new PersonalProjectInfo()) store.SavePersonalProject(binding.ServerId, id, mine);
                    if (directoryScope != null) directoryScope = new ProjectPresentation(created, mine).Directory;
                    success = "已创建项目。";
                }
                if (connect)
                {
                    try
                    {
                        var result = operation == "clone" ? await Workspace.CloneAsync(id!, path, ct)
                            : await Workspace.AttachAsync(id!, path, init, ct);
                        path = result.Checkout.Path;
                        success = operation == "clone" ? "已克隆到本机。" : "目录已关联。推送前请核对分支和提交。";
                    }
                    catch (Exception ex) when (operation == "create")
                    {
                        Display(null);
                        if (!ct.IsCancellationRequested) await Reload(id, null, ct);
                        Report("服务器项目已创建，本机关联未完成。请刷新后继续。" + ex.Message, true);
                        return;
                    }
                }
                break;
            case "unlink":
                await Workspace.UnlinkAsync(id!, path!, ct);
                path = null;
                success = "本机已解除关联，原工程与仓库均已保留。";
                break;
            case "archive":
            case "restore":
                await client.ArchiveProjectAsync(binding, session, id!, new(operation == "archive", selected!.Revision), ct);
                success = operation == "archive" ? "项目已归档。" : "项目已恢复。";
                if (operation == "archive") id = null;
                break;
            case "members":
            case "transfer":
            case "revoke":
                var target = operation == "members" ? ((Choice)Member.SelectedItem).Id : transferTarget!;
                var role = operation switch { "revoke" => "none", "transfer" => "owner", _ => ((Choice)Permission.SelectedItem).Id };
                await client.SetProjectMemberAsync(binding, session, id!, new(target, role, selected!.Revision), ct);
                success = "已更新成员权限。";
                break;
        }
        Display(null);
        await Reload(id, path, ct);
        Report(success);
    }
}
