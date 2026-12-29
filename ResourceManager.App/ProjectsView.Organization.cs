using System.Windows;
using ResourceManager.Core;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace ResourceManager.App;

public partial class ProjectsView
{
    internal sealed record DirectoryChoice(string? Path, string Caption, bool IsNew = false);
    private Dictionary<string, PersonalProjectInfo> personal = [];
    private string? directoryScope;
    private GitProject? organizing;
    internal event Action<string[], string?>? DirectoriesChanged;
    internal static string Caption(string? path) => path switch
    {
        null => "全部项目",
        "" => "未分类",
        _ => path.Replace("/", " / ")
    };

    private ProjectPresentation Present(GitProject p) => new(p, personal.GetValueOrDefault(p.Id) ?? new());

    internal void SelectDirectory(string? directory)
    {
        if (Locked) return;
        directoryScope = directory;
        Display(null);
        Report("");
    }

    private void IndexDirectories(GitProject? moved = null)
    {
        personal = server == null ? [] : store.PersonalProjects(server.Binding.ServerId);
        var locations = projects.Select(p => Present(p).Directory).ToArray();
        var paths = ProjectOrganization.Paths(locations);
        if (locations.Contains("")) paths = [.. paths, ""];
        if (moved != null && directoryScope != null && !Present(moved).InDirectory(directoryScope))
            directoryScope = Present(moved).Directory;
        // A removed last item also removes its implicit directory. Fall back to a visible ancestor.
        while (directoryScope != null)
        {
            var match = paths.FirstOrDefault(p => directoryScope.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (match != null) { directoryScope = match; break; }
            var at = directoryScope.LastIndexOf('/');
            directoryScope = at >= 0 ? directoryScope[..at] : null;
        }
        DirectoriesChanged?.Invoke(paths, directoryScope);
    }

    private void UpdateTitle(GitProject p)
    {
        var item = Present(p);
        Title.Text = item.DisplayName;
        Title.ToolTip = item.DisplayName == p.Name ? p.Name : $"{item.DisplayName}\n仓库名  {p.Name}";
        var labels = new List<string>();
        if (item.DisplayName != p.Name) labels.Add("仓库名  " + p.Name);
        if (item.Directory != "") labels.Add(Caption(item.Directory));
        if (!string.IsNullOrWhiteSpace(p.Description)) labels.Add(p.Description);
        Description.Text = string.Join("   ·   ", labels);
        DescriptionLine.Visibility = Show(Description.Text.Length > 0 || FolderName(p).Length != 0);
    }

    private void OrganizeClick(object sender, RoutedEventArgs e)
    {
        var p = sender is Button { DataContext: Card card } ? card.Project : selected;
        if (Locked || p == null || p.Archived) return;
        Edit("organize", "整理项目", "保存");
        SetupOrganization(p);
    }

    private void SetupOrganization(GitProject? project)
    {
        organizing = project;
        var mine = project == null ? new PersonalProjectInfo("", directoryScope) : Present(project).Personal;
        var canShare = server!.SupportsProjectOrganization && (project == null || project.CanManage(device));
        PersonalAlias.Text = mine.Alias;
        TeamAlias.Text = project?.TeamAlias ?? "";
        TeamEdit.Visibility = Show(canShare);
        TeamReadOnly.Visibility = Show(!canShare);
        TeamReadOnly.Text = !server.SupportsProjectOrganization ? "此服务器只支持个人整理。共享备注和目录需要服务端 0.13.3 或更高版本。" :
            "团队设置由项目所有者或管理员维护。";
        OriginalName.Visibility = Show(project != null);
        OriginalName.Text = project == null ? "" : "仓库名  " + project.Name;
        PersonalPath.Clear();
        TeamPath.Clear();
        // Shared suggestions must never contain a private local path.
        var shared = ProjectOrganization.Paths(projects.Select(p => p.TeamDirectory));
        var local = ProjectOrganization.Paths(shared.Concat(projects.Select(p => Present(p).Directory)));
        FillDirectories(PersonalDirectory, local, mine.Directory, true);
        FillDirectories(TeamDirectory, shared, project?.TeamDirectory ?? "", false);
        UpdateDefaults();
    }

    private static void FillDirectories(ComboBox picker, string[] paths, string? current, bool local)
    {
        var options = new List<DirectoryChoice>();
        if (local) options.Add(new(null, "跟随团队目录"));
        options.Add(new("", "未分类"));
        options.Add(new(null, "＋ 新建目录…", true));
        options.AddRange(paths.Select(path => new DirectoryChoice(path, Caption(path))));
        picker.ItemsSource = options;
        picker.SelectedItem = options.FirstOrDefault(o => !o.IsNew && string.Equals(o.Path, current, StringComparison.OrdinalIgnoreCase))
            ?? options[0];
    }

    private static string? ReadDirectory(ComboBox picker, TextBox custom)
    {
        var option = picker.SelectedItem as DirectoryChoice ?? throw new ArgumentException("请选择项目目录。");
        if (!option.IsNew) return option.Path;
        var path = ProjectOrganization.Directory(custom.Text);
        return path.Length > 0 ? path : throw new ArgumentException("请填写新目录路径。");
    }

    private void DirectoryChoiceChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PersonalPathField == null || TeamPathField == null) return;
        PersonalPathField.Visibility = Show(PersonalDirectory.SelectedItem is DirectoryChoice { IsNew: true });
        TeamPathField.Visibility = Show(TeamDirectory.SelectedItem is DirectoryChoice { IsNew: true });
        UpdateDefaults();
    }

    private void PreviewChanged(object sender, RoutedEventArgs e)
    {
        if (TeamSummary == null || editor is not ("create" or "organize")) return;
        UpdateDefaults();
    }

    private void UpdateDefaults()
    {
        var original = organizing?.Name ?? ProjectName.Text.Trim();
        var shared = TeamAlias.Text.Trim();
        var mine = PersonalAlias.Text.Trim();
        var team = TeamDirectory.SelectedItem is DirectoryChoice { IsNew: true } ? TeamPath.Text.Trim()
            : (TeamDirectory.SelectedItem as DirectoryChoice)?.Path ?? "";
        var local = PersonalDirectory.SelectedItem is DirectoryChoice { IsNew: true } ? PersonalPath.Text.Trim()
            : (PersonalDirectory.SelectedItem as DirectoryChoice)?.Path;
        var effective = local ?? team;
        PreviewName.Text = mine != "" ? mine : shared != "" ? shared : original;
        PreviewDirectory.Text = Caption(effective);
        TeamSummary.Text = $"团队   {(shared == "" ? original : shared)}   ·   {Caption(team)}";
        TeamSummary.Visibility = Show(TeamEdit.Visibility != Visibility.Visible && server?.SupportsProjectOrganization == true);
    }

    private (PersonalProjectInfo Mine, string Alias, string Directory) ReadOrganization()
    {
        var mine = new PersonalProjectInfo(ProjectOrganization.Alias(PersonalAlias.Text),
            ReadDirectory(PersonalDirectory, PersonalPath));
        return TeamEdit.Visibility == Visibility.Visible
            ? (mine, ProjectOrganization.Alias(TeamAlias.Text), ReadDirectory(TeamDirectory, TeamPath) ?? "")
            : (mine, organizing?.TeamAlias ?? "", organizing?.TeamDirectory ?? "");
    }

    private async Task SaveOrganization(CancellationToken ct)
    {
        var p = organizing ?? throw new InvalidOperationException("请重新选择项目。");
        var (mine, alias, directory) = ReadOrganization();
        if (alias != p.TeamAlias || directory != p.TeamDirectory)
        {
            if (server?.SupportsProjectOrganization != true || !p.CanManage(device))
                throw new InvalidOperationException("当前无法修改团队设置。");
            p = await client.OrganizeProjectAsync(server.Binding, Session, p.Id,
                new(alias, directory, p.OrganizationRevision), ct);
            organizing = p;
            projects = projects.Select(previous => previous.Id == p.Id ? p : previous).ToArray();
        }
        if (mine != Present(p).Personal)
            store.SavePersonalProject(server!.Binding.ServerId, p.Id, mine);
        IndexDirectories(p);
        if (selected == null) Display(null);
        else
        {
            selected = p;
            UpdateTitle(p);
            editor = null;
            Form.Visibility = Visibility.Collapsed;
            Detail.Visibility = Visibility.Visible;
            changed?.Invoke();
        }
        Report("项目备注和目录已保存。");
    }
}
