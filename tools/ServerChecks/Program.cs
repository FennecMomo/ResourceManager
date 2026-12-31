using System.Net.Http;
using System.Net.Http.Json;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ResourceManager.App;
using ResourceManager.Core;
using ResourceManager.Server;

internal static partial class Program
{
    private static readonly string Output = Path.GetFullPath("dist/server-checks");
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int checks;
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--rust-tool-help"])
        {
            var aliases = HelpWindow.CreateChapters().SelectMany(c => c.Tools ?? [])
                .ToDictionary(t => t.Name, t => new { t.Description, t.Keywords });
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(aliases, WorkspaceProtocol.Json));
            return 0;
        }
        if (args is ["--rust-help"])
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(HelpWindow.CreateChapters().Select(c => new
                { c.Number, c.Title, c.Subtitle, c.Intro, c.Tip, c.Steps, hasAiPrompt = c.AiSetupPrompt != null }),
                WorkspaceProtocol.Json));
            return 0;
        }
        if (args is ["--rust-observer", var observerId])
            return RustObserver(observerId);
        if (args is ["--rust-peer", var trialDirectory, var trialPort, var rustPort, var rustId])
            return RustPeer(trialDirectory, int.Parse(trialPort), int.Parse(rustPort), rustId).GetAwaiter().GetResult();
        if (args is ["--update-signal-fixture", var handoff])
        {
            using var signal = UpdateHandshake.Open(handoff);
            return signal?.Set() == true ? 0 : 1;
        }
        var libraryOnly = args.Contains("--library-only");
        var rootDir = Path.Combine(Output, (libraryOnly ? "library-" : "data-") + Guid.NewGuid().ToString("N"));
        var gitCheck = args.FirstOrDefault()?.StartsWith("--git-projects-", StringComparison.Ordinal) == true;
        var softwareCheck = args.FirstOrDefault()?.StartsWith("--software-", StringComparison.Ordinal) == true;
        if (softwareCheck && args is not (["--software-interop", _, _] or ["--software-checks"] or ["--software-ui"]))
        {
            Console.Error.WriteLine("Expected --software-checks, --software-ui or --software-interop <old directory> <signed ZIP>");
            return 2;
        }
        var profileCheck = args is ["--performance-only"] or ["--gallery-snapshot", _] or ["--gallery-reference", _, _];
        var releaseCheck = args is ["--office-release-only", _, _] or ["--server-recovery-only", _] or ["--server-recovery-only", _, _];
        if (gitCheck || softwareCheck || releaseCheck || profileCheck)
        {
            Directory.CreateDirectory(Output);
            rootDir = Directory.CreateTempSubdirectory(profileCheck ? "rm-perf-check-" : releaseCheck ? "rm-release-check-" : gitCheck ? "rm-git-check-" : "rm-software-check-").FullName;
        }
        NodeDefaults.UseDataDirectory(Path.Combine(rootDir, "client"));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var result = 0;
        app.Dispatcher.BeginInvoke(async () =>
        {
            MainWindow? window = null; Host? one = null; Host? two = null;
            try
            {
                if (gitCheck && (args.Contains("--git-projects-bundled-only") ||
                    typeof(MainWindow).Assembly.GetManifestResourceNames().Contains("ResourceManager.Git.MinGit.zip")))
                {
                    await CheckEmbeddedGit(rootDir, args.Contains("--git-projects-bundled-only"));
                    if (args.Contains("--git-projects-bundled-only"))
                    {
                        Console.WriteLine($"PASS {checks} embedded Windows Git checks");
                        return;
                    }
                }
                if (profileCheck)
                {
                    window = args.Length > 1 ? await CheckGallery(args[1], args.ElementAtOrDefault(2)) : await CheckPerformance(rootDir);
                    return;
                }
                if (args is ["--server-recovery-only", var signedServer, ..] && args.Length <= 3)
                {
                    await CheckRecoveryAsync(rootDir, signedServer, args.ElementAtOrDefault(2));
                    Console.WriteLine($"PASS {checks} isolated recovery checks");
                    return;
                }
                if (args is ["--office-release-only", var desktopPackage, var serverPackage])
                {
                    await CheckOfficeRelease(rootDir, desktopPackage, serverPackage);
                    Console.WriteLine($"PASS {checks} isolated office release checks");
                    return;
                }
                if (args is ["--skill-sync-only", ..] && args.Length <= 2)
                {
                    CheckClientSkills(rootDir, args.ElementAtOrDefault(1));
                    Console.WriteLine($"PASS {checks} isolated skill sync checks");
                    return;
                }
                if (args is ["--git-projects-package-only", var gitArchive, var clientExe, ..] && args.Length <= 4)
                {
                    await CheckGitPackage(rootDir, gitArchive, clientExe, args.ElementAtOrDefault(3), w => window = w);
                    Console.WriteLine($"PASS {checks} isolated Git release checks");
                    return;
                }
                if (args is ["--website-package-only", var package, ..] && args.Length <= 3)
                {
                    await CheckWebsitePackage(rootDir, package, args.ElementAtOrDefault(2));
                    Console.WriteLine($"PASS {checks} isolated website package checks");
                    return;
                }
                if (args.Contains("--client-update-only"))
                {
                    await CheckClientUpdate(rootDir);
                    Console.WriteLine($"PASS {checks} isolated client update checks");
                    return;
                }
                if (args.Contains("--preferences-mcp-only"))
                {
                    await CheckPreferencesMcp(rootDir);
                    Console.WriteLine($"PASS {checks} isolated preferences MCP checks");
                    return;
                }
                if (args.Contains("--toolbox-only") || args.Contains("--toolbox-mcp-only"))
                {
                    var toolsSettings = new SettingsEditorServices(() => false,
                        _ => throw new InvalidOperationException("unexpected registry write"),
                        (_, _) => Task.FromResult(true), _ => SettingsLeaveChoice.KeepEditing,
                        (message, error) => throw new Exception(message, error));
                    window = new MainWindow(false, toolsSettings, desktopIntegration: false);
                    if (args.Contains("--toolbox-mcp-only"))
                    {
                        await CheckToolboxMcp(window, new NodeStore());
                        Console.WriteLine($"PASS {checks} isolated toolbox MCP checks");
                        return;
                    }
                    await CheckToolbox(window, new NodeStore());
                    Console.WriteLine($"PASS {checks} isolated toolbox checks");
                    return;
                }
                one = await Host.Start(Path.Combine(rootDir, "one"), simulateUpgrade: libraryOnly);
                two = await Host.Start(Path.Combine(rootDir, "two"));
                var store = new NodeStore(); using var client = new WorkspaceClient(store, "0.6.1");
                foreach (var host in new[] { one, two })
                {
                    var info = await client.InspectAsync(host.Address);
                    store.SaveServerBinding(new(Guid.NewGuid().ToString("N"), host == one ? "团队服务器" : "测试服务器", host.Address, info.ServerId, info.PublicKey, "待连接", null, null));
                }
                var services = new SettingsEditorServices(() => false,
                    _ => throw new InvalidOperationException("unexpected registry write"),
                    (_, _) => Task.FromResult(true), _ => SettingsLeaveChoice.KeepEditing,
                    (message, error) => throw new Exception(message, error));
                var updateClock = softwareCheck ? new SoftwareClock() : null;
                window = new MainWindow(false, services, desktopIntegration: false,
                    aiFinder: args.Contains("--delegation-mcp-only") ? new StubFinder() : null, softwareClock: updateClock);
                T Control<T>(string name) => (T)window.FindName(name);
                Task CallAsync(string name, params object[] args) => (Task)typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, args)!;
                typeof(MainWindow).GetMethod("StartServers", Private)!.Invoke(window, null);
                await Until(() => window.Servers.All(s => s.Status == "在线"));
                Require(window.Servers.Count == 2 && window.Servers.All(s => s.Members.Count == 1), "two persisted bindings connect independently");
                var otherStore = new NodeStore(Path.Combine(rootDir, "other")); using var other = new WorkspaceClient(otherStore, "0.6.1");
                otherStore.SaveSettings("另一台设备", null, 37642, true);
                var row = window.Servers.Single(s => s.Address == one.Address);
                var session = await other.JoinAsync(row.Binding);
                await Until(() => row.Members.Count == 2);
                Require(window.Servers.Single(s => s != row).Members.Count == 1, "pushed roster does not leak to second server");
                var otherBinding = row.Binding with { Cached = await other.WatchAsync(row.Binding, session, "", default) };
                otherStore.SaveServerBinding(otherBinding);
                if (args is ["--library-filters-only"])
                {
                    await CheckLibraryFilters(window, row, store, rootDir);
                    Console.WriteLine($"PASS {checks} isolated input and filter checks");
                    return;
                }
                if (args is ["--software-ui"])
                {
                    await CheckSoftwareUi(window, rootDir);
                    Console.WriteLine($"PASS {checks} software UI checks");
                    return;
                }
                if (args is ["--software-checks"])
                {
                    await CheckSoftwareStates(rootDir, row, store);
                    Console.WriteLine($"PASS {checks} software state checks");
                    return;
                }
                if (args is ["--software-interop", var oldInstall, var signedZip])
                {
                    await CheckSoftwareInterop(rootDir, window, row, client, store, oldInstall, signedZip, updateClock!);
                    Console.WriteLine($"PASS {checks} software interop checks");
                    return;
                }
                if (args.Contains("--git-projects-mcp-only"))
                {
                    await CheckGitMcp(window, row, store, other, session, rootDir);
                    Console.WriteLine($"PASS {checks} isolated Git project MCP checks");
                    return;
                }
                if (args.Contains("--git-projects-organization"))
                {
                    await CheckProjectOrganization(window, row, client, other, session, store);
                    Console.WriteLine($"PASS {checks} project organization checks");
                    return;
                }
                if (args.Contains("--git-projects-scroll"))
                {
                    await CheckLibraryScrolling(window, row);
                    Console.WriteLine($"PASS {checks} directory scrolling checks");
                    return;
                }
                if (args.Contains("--git-projects-only"))
                {
                    await CheckGitView(window, row, client, other, session, rootDir);
                    Console.WriteLine($"PASS {checks} isolated Git project UI checks");
                    return;
                }
                if (args.Contains("--websites-mcp-only"))
                {
                    await CheckWebsitesMcp(window, row, other, session, rootDir, args.ElementAtOrDefault(1));
                    Console.WriteLine($"PASS {checks} isolated website MCP checks");
                    return;
                }
                if (args.Contains("--websites-only"))
                {
                    await CheckWebsites(window, row, other, session, rootDir);
                    Console.WriteLine($"PASS {checks} isolated website UI checks");
                    return;
                }
                if (args.Contains("--diagnosis-only"))
                {
                    await CheckDiagnosis(window, row, store, client);
                    Console.WriteLine($"PASS {checks} isolated connection diagnosis checks");
                    return;
                }
                if (args.Contains("--notices-only"))
                {
                    await CheckScheduledReminders(window, row, store.GetSettings().Profile.DeviceId);
                    Console.WriteLine($"PASS {checks} isolated reminder checks");
                    return;
                }
                var sharedPath = Path.Combine(rootDir, "server-example.txt"); File.WriteAllText(sharedPath, "Shared through server");
                if (args.Contains("--library-collaboration-mcp-only"))
                {
                    await CheckLibraryCollaborationMcp(window, row, sharedPath, other, otherBinding, session,
                        otherStore.GetSettings().Profile.DeviceId);
                    Console.WriteLine($"PASS {checks} isolated library collaboration MCP checks");
                    return;
                }
                if (args.Contains("--personal-mcp-only"))
                {
                    await CheckPersonalMcp(window, row, store, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated personal MCP checks");
                    return;
                }
                if (args.Contains("--connections-mcp-only"))
                {
                    await CheckConnectionsMcp(window, row, store, client, otherStore.GetSettings().Profile.DeviceId);
                    Console.WriteLine($"PASS {checks} isolated connections-mcp checks");
                    return;
                }
                if (args.Contains("--feedback-mcp-only"))
                {
                    one.FeedbackIdentity = Guid.NewGuid().ToString("N");
                    var expected = window.Servers.Single(s => s.Address == two.Address).Binding.ServerId;
                    two.FeedbackIdentity = expected;
                    await CallAsync("RefreshFeedbackServerAsync");
                    var field = typeof(MainWindow).GetField("feedbackServerBinding", Private)!;
                    Require(field.GetValue(window) is FeedbackServerBinding chosen && chosen.ServerId == expected
                        && chosen.BaseUrl.TrimEnd('/') == two.Address, "feedback uses an online binding without UDP and rejects an unrelated server identity");
                    one.FeedbackIdentity = row.Binding.ServerId;
                    await CallAsync("RefreshFeedbackServerAsync");
                    Require((field.GetValue(window) as FeedbackServerBinding)?.ServerId == expected,
                        "feedback keeps the last verified server when two are online");
                    await CheckFeedbackMcp(window, row, store, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated feedback-mcp checks");
                    return;
                }
                if (args.Contains("--delegation-mcp-only"))
                {
                    await CheckDelegationMcp(window, row, store, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated delegation-mcp checks");
                    return;
                }
                if (args.Contains("--sharing-mcp-only"))
                {
                    await CheckSharingMcp(window, row, store, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated sharing-mcp checks");
                    return;
                }
                if (args.Contains("--client-mcp-only"))
                {
                    await CheckClientMcp(window, row, store, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated client-mcp checks");
                    return;
                }
                if (args.Contains("--library-trash-only"))
                {
                    await CheckLibraryTrash(rootDir, client, row, sharedPath, other, otherBinding, session, otherStore.GetSettings().Profile.DeviceId);
                    Console.WriteLine($"PASS {checks} isolated trash checks");
                    return;
                }
                if (args.Contains("--library-ui-only"))
                {
                    await CheckCollaborationUi(window, client, row, sharedPath, other, otherBinding, session);
                    Console.WriteLine($"PASS {checks} isolated collaboration UI checks");
                    return;
                }
                if (args.Contains("--library-collaboration-only"))
                {
                    await CheckLibraryCollaboration(rootDir, one.Hub, client, row, sharedPath, other, otherBinding, session, otherStore);
                    Console.WriteLine($"PASS {checks} isolated library collaboration checks");
                    return;
                }
                if (args.Contains("--skills-hub-only"))
                {
                    await CheckSkillsHub(window, row, rootDir, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated SkillsHub checks");
                    return;
                }
                if (args.Contains("--skill-storage-only"))
                {
                    await CheckSkillStorage(rootDir, store, client, row, other, otherBinding, session);
                    Console.WriteLine($"PASS {checks} isolated Skill storage checks");
                    return;
                }
                if (args.Contains("--library-stdio-only"))
                {
                    await CheckLibraryStdio(window, row, sharedPath);
                    Console.WriteLine($"PASS {checks} isolated stdio MCP checks");
                    return;
                }
                if (args.Contains("--download-queue-only"))
                {
                    await CheckDownloadQueue(window, one, row, store, rootDir, client);
                    Console.WriteLine($"PASS {checks} isolated queue checks");
                    return;
                }
                if (args.Contains("--library-mcp-only"))
                {
                    await CheckLibraryMcp(window, row, store, sharedPath, other, otherBinding, session, otherStore.GetSettings().Profile.DeviceId);
                    Console.WriteLine($"PASS {checks} isolated library MCP checks");
                    return;
                }
                var first = await client.PublishLibraryAsync(row.Binding, () => row.Session, null, "示例", "代码模块", "初版", sharedPath, null, default);
                if (args.Contains("--gallery-only"))
                {
                    await CheckGallery(window, row, client, first);
                    Console.WriteLine($"PASS {checks} isolated gallery checks");
                    return;
                }
                if (args.Contains("--library-updates-only"))
                {
                    await CheckLibraryUpdates(window, row, store, rootDir, client, other, otherBinding, session, first, sharedPath,
                        otherStore.GetSettings().Profile.DeviceId);
                    Console.WriteLine($"PASS {checks} isolated version update checks");
                    return;
                }
                if (args.Contains("--library-download-only"))
                {
                    var downloads = Directory.CreateDirectory(Path.Combine(rootDir, "指定目录")).FullName;
                    Task<string> Fetch(LibraryVersion version, CancellationToken token = default) =>
                        other.FetchLibraryAsync(otherBinding, () => session, version, downloads, token);
                    var revision = first.Versions[0];
                    var file = await Fetch(revision);
                    Require(file == Path.Combine(downloads, "server-example.txt") && File.ReadAllText(file) == "Shared through server" &&
                        Directory.GetFileSystemEntries(downloads).SequenceEqual([file]), "verified file saved directly, no version wrapper");
                    File.WriteAllText(file, "user edit");
                    var pair = await Task.WhenAll(Fetch(revision), Fetch(revision));
                    Require(pair.Order().Select(Path.GetFileName).SequenceEqual(["server-example (2).txt", "server-example (3).txt"]) &&
                        pair.All(p => File.ReadAllText(p) == "Shared through server") && File.ReadAllText(file) == "user edit",
                        "parallel downloads preserve user edits and extensions");
                    var sourceFolder = Path.Combine(rootDir, "演示.v2");
                    Directory.CreateDirectory(Path.Combine(sourceFolder, "empty"));
                    File.WriteAllText(Path.Combine(sourceFolder, "part.cs"), "class Part {}");
                    var snapshot = await client.PublishLibraryAsync(row.Binding, () => row.Session, first, "示例", "代码模块", "文件夹", sourceFolder, null, default);
                    var localFolder = await Fetch(snapshot.Versions[0]);
                    var localCopy = await Fetch(snapshot.Versions[0]);
                    Require(localFolder == Path.Combine(downloads, "演示.v2") && localCopy == localFolder + " (2)" &&
                        Directory.Exists(Path.Combine(localCopy, "empty")) && File.ReadAllText(Path.Combine(localCopy, "part.cs")) == "class Part {}",
                        "folders retain name, extensions and empty subdirectories without merging");
                    var baseline = Directory.GetFileSystemEntries(downloads).Order().ToArray();
                    try { await Fetch(snapshot.Versions[0] with { FileName = "../outside" }); throw new Exception("invalid name accepted"); }
                    catch (InvalidDataException) { Require(!File.Exists(Path.Combine(rootDir, "outside")), "path validation applied before staging"); }
                    using var cancelled = new CancellationTokenSource();
                    cancelled.Cancel();
                    try { await Fetch(revision, cancelled.Token); throw new Exception("cancellation ignored"); }
                    catch (OperationCanceledException) { Require(true, "cancellation observed"); }
                    var calls = 0;
                    try
                    {
                        await other.FetchLibraryAsync(otherBinding, () => ++calls == 1 ? session : null, revision, downloads, default);
                        throw new Exception("lost session ignored");
                    }
                    catch (IOException) { Require(calls > 1, "lost session after manifest"); }
                    Require(baseline.Length == 5 && Directory.GetFileSystemEntries(downloads).Order().SequenceEqual(baseline),
                        "no staging files or directories left on success, failure or cancellation");
                    using var reservedSource = new WorkspaceResourceClient(otherStore, other, otherBinding, () => session, revision.Author);
                    var pending = new DownloadManager(otherStore, reservedSource).CreateJob(new(revision.Author, "", 0, "", null, null),
                        new(revision.Storage, revision.FileName, ResourceKind.File, PublishMode.Reference, revision.Bytes, revision.Created, true), downloads);
                    Require(Path.GetFileName(pending.TargetPath) == "server-example (4).txt" &&
                        Path.GetFileName(await Fetch(revision)) == "server-example (5).txt" && !File.Exists(pending.TargetPath),
                        "library respects an ordinary download reservation");
                    var viaAi = await window.HandleAiBridgeAsync(new(1, "library_fetch", Environment.ProcessId,
                        System.Text.Json.JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, itemId = first.Id, version = 1 })), default);
                    var aiPath = System.Text.Json.JsonSerializer.SerializeToElement(viaAi.Data).GetProperty("path").GetString();
                    Require(viaAi.Success && aiPath == Path.Combine(store.DataDirectory, "library-downloads", revision.FileName) &&
                        File.ReadAllText(aiPath) == "Shared through server", "MCP returns the actual unwrapped path");
                    Console.WriteLine($"PASS {checks} isolated download checks");
                    return;
                }
                var editor = otherStore.GetSettings().Profile.DeviceId;
                async Task ExpectDenied(Func<Task> operation, System.Net.HttpStatusCode code, string label)
                {
                    try { await operation(); throw new Exception("expected rejection: " + label); }
                    catch (WorkspaceException ex) when (ex.Code == code) { Require(true, label); }
                }
                var forbidden = System.Net.HttpStatusCode.Forbidden;
                var conflict = System.Net.HttpStatusCode.Conflict;
                var folder = Path.Combine(rootDir, "module");
                Directory.CreateDirectory(Path.Combine(folder, "empty"));
                File.WriteAllText(Path.Combine(folder, "test.cs"), "class Demo {}");
                Task<LibraryItem> Submit(LibraryItem basis) => other.PublishLibraryAsync(otherBinding, () => session, basis, basis.Name, basis.Category, "第二版", folder, null, default);
                await ExpectDenied(() => Submit(first), forbidden, "readers cannot commit");
                await ExpectDenied(() => other.SetEditorAsync(otherBinding, session, first.Id, new(editor, true), default), forbidden, "readers cannot self-grant");
                var grant = await client.SetEditorAsync(row.Binding, row.Session!, first.Id, new(editor, true), default);
                Require(grant.Contacts![editor].Ip == "127.0.0.1", "online grant records endpoint");
                var lanId = Guid.NewGuid().ToString();
                await ExpectDenied(() => client.SetEditorAsync(row.Binding, row.Session!, first.Id, new(lanId, true), default), System.Net.HttpStatusCode.BadRequest, "unknown device requires a detected LAN address");
                var lanGrant = await client.SetEditorAsync(row.Binding, row.Session!, first.Id, new(lanId, true, new("模拟客户端", "192.168.10.8")), default);
                Require(lanGrant.Contacts![lanId].Ip == "192.168.10.8", "LAN selection persists IP");
                await client.SetEditorAsync(row.Binding, row.Session!, first.Id, new(lanId, false), default);
                var second = await Submit(first);
                Require(second.Versions.Length == 2 && second.Versions[0].Author == editor, "authorized editor commits folder");
                await ExpectDenied(() => Submit(first), conflict, "stale base cannot overwrite newer commit");
                await client.SetEditorAsync(row.Binding, row.Session!, first.Id, new(editor, false), default);
                await ExpectDenied(() => Submit(second), forbidden, "revoked editor cannot commit");
                await ExpectDenied(() => other.DeleteStoredAsync(otherBinding, session, second.Versions[0].Storage, default), conflict, "pinned storage protected");
                var oldFile = await other.FetchLibraryAsync(otherBinding, () => session, second.Versions[1], rootDir, default);
                Require(File.ReadAllText(oldFile) == "Shared through server", "historical file verified");
                var latest = await client.FetchLibraryAsync(row.Binding, () => row.Session, second.Versions[0], rootDir, default);
                Require(File.ReadAllText(Path.Combine(latest, "test.cs")) == "class Demo {}" && Directory.Exists(Path.Combine(latest, "empty")), "folder round trip with empty directory");
                var artwork = LibraryArtwork.Encode(Path.GetFullPath("ResourceManager.App/Assets/ResourceManager.png"));
                var edit = new LibraryEdit("示例", "代码模块", "资源简介", 0, artwork);
                await ExpectDenied(() => other.EditLibraryAsync(otherBinding, session, first.Id, edit, default), forbidden, "reader cannot edit metadata");
                var changedItem = await client.EditLibraryAsync(row.Binding, row.Session!, first.Id, edit, default);
                Require(changedItem.HasCover && changedItem.Versions.Length == 2 && changedItem.Revision == 1, "metadata edit preserves file versions");
                var cover = await other.LibraryCoverAsync(otherBinding, session, first.Id, default);
                Require(artwork.SequenceEqual(cover.Bytes!) && LibraryArtwork.Decode(cover.Bytes!).PixelWidth > 0, "server cover round trip");
                await ExpectDenied(() => client.EditLibraryAsync(row.Binding, row.Session!, first.Id, edit, default), conflict, "stale metadata edit rejected");
                Control<ListBox>("NavList").SelectedIndex = 2;
                if (Control<ComboBox>("LibraryServer").SelectedItem != row)
                {
                    await Until(() => Control<TabItem>("LibraryTab").IsEnabled);
                    Control<ComboBox>("LibraryServer").SelectedItem = row;
                }
                await Until(() => Control<TabItem>("LibraryTab").IsEnabled);
                Require(Control<ComboBox>("LibraryHistory").Items.Count == 2, "library tab loads both revisions");
                if (libraryOnly)
                {
                    Require(row.VersionDetail.Contains("0.7.2") && Control<Border>("LibraryNavigation").Visibility == Visibility.Collapsed &&
                        Control<ComboBox>("LibraryTagFilter").Visibility == Visibility.Collapsed && Control<ListBox>("LibraryList").Items.Count == 1,
                        "legacy server still shows original flat gallery");
                    var unsupported = await window.HandleAiBridgeAsync(new(1, "library_search", Environment.ProcessId,
                        System.Text.Json.JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, tag = "Unity" })), default);
                    Require(!unsupported.Success, "legacy server never silently broadens AI filters");
                    var legacySkill = await window.HandleAiBridgeAsync(new(1, "library_search", Environment.ProcessId,
                        System.Text.Json.JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, category = "Skill" })), default);
                    Require(!legacySkill.Success && !Control<ComboBox>("LibraryFilter").Items.Contains("Skill"),
                        "older servers cannot silently accept an unsupported Skill category");
                    var originalSession = row.Session;
                    one.LegacyLibrary = false;
                    await client.EditLibraryAsync(row.Binding, row.Session!, first.Id, edit with { Revision = changedItem.Revision, Cover = null }, default);
                    await Until(() => row.VersionDetail.Contains("0.8.1") && Control<TabItem>("LibraryTab").IsEnabled &&
                        Control<Border>("LibraryNavigation").Visibility == Visibility.Visible);
                    Require(ReferenceEquals(originalSession, row.Session) && Control<ComboBox>("LibraryTagFilter").Visibility == Visibility.Visible,
                        "an in-place server upgrade refreshes version and library without replacing the session");
                }
                var shell = (FrameworkElement)window.Content;
                void LayoutLibrary()
                {
                    shell.Measure(new Size(1010, 670));
                    shell.Arrange(new Rect(0, 0, 1010, 670));
                    shell.UpdateLayout();
                }
                LayoutLibrary();
                Require(Control<System.Windows.Controls.Image>("LibraryPicture").Source != null &&
                    Control<Border>("LibraryDetails").ActualWidth >= 280, "library inspector fits minimum size");
                Control<Button>("LibraryModify").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                LayoutLibrary();
                Require(Control<Border>("LibraryEditor").Visibility == Visibility.Visible &&
                    Control<Grid>("LibraryBrowse").Visibility == Visibility.Collapsed &&
                    Control<TextBox>("LibraryIntro").Text == "资源简介", "modify opens separate prefilled page");
                Require(Control<ComboBox>("LibraryMember").Items.Count == 1, "online other member listed");
                Control<TextBox>("LibraryIntro").Text = "修改后的简介";
                Control<Button>("LibrarySave").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => Control<TabItem>("LibraryTab").IsEnabled);
                Require(Control<TextBlock>("LibrarySummary").Text == "修改后的简介" &&
                    Control<ComboBox>("LibraryHistory").Items.Count == 2, "save returns to selected card with history intact");
                Control<TextBox>("LibraryQuery").Text = "missing-search-result";
                Require(Control<ListBox>("LibraryList").Items.Count == 0, "library filter clears nonmatches");
                var search = await window.HandleAiBridgeAsync(new(1, "library_search", Environment.ProcessId,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, query = "代码" })), default);
                Require(search.Success && System.Text.Json.JsonSerializer.Serialize(search.Data).Contains(first.Id), "AI search resolves item");
                var fetch = await window.HandleAiBridgeAsync(new(1, "library_fetch", Environment.ProcessId,
                    System.Text.Json.JsonSerializer.SerializeToElement(new { serverId = row.Binding.Id, itemId = first.Id, version = 1 })), default);
                Require(fetch.Success && File.ReadAllText(System.Text.Json.JsonSerializer.SerializeToElement(fetch.Data).GetProperty("path").GetString()!) == "Shared through server", "AI fetch pins version and returns verified file");
                if (libraryOnly)
                {
                    await CheckLibraryFolders(window, row, client, other, otherBinding, session, first.Id, sharedPath);
                    var originalAddress = one.Address;
                    await one.DisposeAsync(); one = null;
                    await Until(() => row.Status.StartsWith("离线"));
                    one = await Host.Start(Path.Combine(rootDir, "one"), originalAddress);
                    await Until(() => row.Status == "在线");
                    var index = new LibraryIndex(await client.LibraryCatalogAsync(row.Binding, row.Session!, default));
                    Require(index.Matches(index.Catalog.Items.Single(i => i.Id == first.Id),
                        index.ResolveScope("训练平台/通用模块"), "", "Unity") && index.References(first.Id).Count() == 1,
                        "renamed paths, tags and a single remaining reference survive restart");
                    Console.WriteLine($"PASS {checks} library checks");
                    return;
                }
                var now = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);
                var plan = new NoticePlan("例会", "请参加例会", [editor], now.AddSeconds(-1), true, 3);
                Require(plan.Due(plan.Start.AddTicks(-1)) == 0 && plan.Due(plan.Start) == 1 &&
                    plan.Due(plan.Start.AddDays(1)) == 2 && plan.Due(plan.Start.AddDays(10)) == 3 &&
                    (plan with { Limit = 0 }).Due(plan.Start.AddDays(10)) == 11, "daily boundaries, finite and unlimited");
                using var admin = new System.Net.Http.HttpClient { BaseAddress = new Uri(one.Address) };
                async Task<string> ScheduleNotice(NoticePlan value)
                {
                    using var response = await admin.PostAsJsonAsync("/admin/api/notices", value);
                    response.EnsureSuccessStatusCode();
                    return (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("id").GetString()!;
                }
                var taskId = await ScheduleNotice(plan);
                var notice = (await other.PendingNoticesAsync(otherBinding, session, default)).Single();
                Require(notice.Id == taskId && notice.Number == 1 && (await client.PendingNoticesAsync(row.Binding, row.Session!, default)).Length == 0, "targeted delivery only");
                var popup = new ReminderWindow("测试服务器", notice);
                var timer = (DispatcherTimer)typeof(ReminderWindow).GetField("autoCloseTimer", Private)!.GetValue(popup)!;
                popup.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Require(!timer.IsEnabled && !popup.ShowActivated && popup.Topmost && !popup.IsVisible, "scheduled notice has no auto close and does not activate");
                popup.Close();
                await ExpectDenied(() => client.AcknowledgeNoticeAsync(row.Binding, row.Session!, notice, default), System.Net.HttpStatusCode.NotFound, "other device cannot acknowledge");
                await ExpectDenied(() => other.AcknowledgeNoticeAsync(otherBinding, session, notice with { Number = 2 }, default), conflict, "cannot acknowledge future delivery");
                Require((await other.PendingNoticesAsync(otherBinding, session, default)).Single() == notice, "unacknowledged delivery retained");
                await other.AcknowledgeNoticeAsync(otherBinding, session, notice, default);
                await other.AcknowledgeNoticeAsync(otherBinding, session, notice, default);
                Require((await other.PendingNoticesAsync(otherBinding, session, default)).Length == 0, "manual confirmation idempotent");
                var ownId = store.GetSettings().Profile.DeviceId;
                var edited = plan with { Title = "修改标题", Message = "修改内容" };
                (await admin.PutAsJsonAsync("/admin/api/notices/" + taskId, edited)).EnsureSuccessStatusCode();
                Require((await other.PendingNoticesAsync(otherBinding, session, default)).Length == 0, "editing message preserves confirmation");
                var newTime = DateTime.SpecifyKind(DateTime.Now.AddMilliseconds(-200), DateTimeKind.Unspecified);
                (await admin.PutAsJsonAsync("/admin/api/notices/" + taskId, edited with { Start = newTime })).EnsureSuccessStatusCode();
                var renewed = (await other.PendingNoticesAsync(otherBinding, session, default)).Single();
                Require(renewed.Id != taskId && renewed.Title == edited.Title && renewed.Number == 1, "rescheduling rotates delivery and resets progress");
                await ExpectDenied(() => other.AcknowledgeNoticeAsync(otherBinding, session, notice, default), System.Net.HttpStatusCode.NotFound, "late confirmation does not consume rescheduled task");
                await other.AcknowledgeNoticeAsync(otherBinding, session, renewed, default);
                var once = plan with { Recipients = [editor, ownId], Daily = false, Limit = 1 };
                var stoppedId = await ScheduleNotice(once);
                Require((await client.PendingNoticesAsync(row.Binding, row.Session!, default)).Single().Id == stoppedId &&
                    (await other.PendingNoticesAsync(otherBinding, session, default)).Single().Id == stoppedId, "multiple recipients");
                (await admin.PostAsJsonAsync("/admin/api/notices/" + stoppedId + "/stop", new { })).EnsureSuccessStatusCode();
                Require((await client.PendingNoticesAsync(row.Binding, row.Session!, default)).Length == 0, "stop prevents new delivery");
                var persistedId = await ScheduleNotice(once with { Recipients = [ownId] });
                var summary = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/admin/api/notices");
                Require(summary.GetProperty("tasks").GetArrayLength() == 3, "admin lists tasks");
                (await admin.PutAsJsonAsync("/admin/api/notices/" + stoppedId, once with { Title = "已停止编辑" })).EnsureSuccessStatusCode();
                Require((await other.PendingNoticesAsync(otherBinding, session, default)).Length == 0, "editing stopped task does not implicitly reactivate it");
                (await admin.PutAsJsonAsync("/admin/api/notices/" + stoppedId + "?enable=true", once with
                    { Start = DateTime.SpecifyKind(DateTime.Now.AddMilliseconds(-100), DateTimeKind.Unspecified), Recipients = [editor] })).EnsureSuccessStatusCode();
                Require((await other.PendingNoticesAsync(otherBinding, session, default)).Length == 1, "explicit enable resumes delivery");
                (await admin.DeleteAsync("/admin/api/notices/" + stoppedId + "?permanent=true")).EnsureSuccessStatusCode();
                var afterDelete = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/admin/api/notices");
                Require(afterDelete.GetProperty("tasks").GetArrayLength() == 2 && (await other.PendingNoticesAsync(otherBinding, session, default)).Length == 0,
                    "permanent delete removes task and pending deliveries");
                await ExpectDenied(() => other.AcknowledgeNoticeAsync(otherBinding, session, renewed with { Number = 2 }, default), conflict, "new generation still rejects early acknowledgment");
                var shared = otherStore.AddResource(sharedPath, PublishMode.Reference);
                otherStore.SetServerPublication(otherBinding.Id, "resource", shared.Id, true);
                var updatePath = Path.Combine(rootDir, "ResourceManager.exe"); File.Copy(Path.ChangeExtension(typeof(MainWindow).Assembly.Location, ".exe"), updatePath);
                var update = otherStore.AddResource(updatePath, PublishMode.Reference);
                otherStore.SetServerPublication(otherBinding.Id, "resource", update.Id, true);
                await other.PublishAsync(otherBinding, session, await new WorkspacePublisher(otherStore).BuildAsync(otherBinding, default), default);
                await Until(() => row.Catalogs.Any(c => c.Owner == otherStore.GetSettings().Profile.DeviceId && c.Catalog.Resources.Count == 2));
                row.SelectedMember = row.Members.Single(m => m.DeviceId == otherStore.GetSettings().Profile.DeviceId);
                Require(row.SelectedMember.ResourceCount == 2 && row.ResourceTree.Count > 0, "server member resource count and group tree are synchronized");
                var candidates = await (Task<IReadOnlyList<LocalUpdateCandidate>>)typeof(MainWindow).GetMethod("FindServerUpdatesAsync", Private)!.Invoke(window, [CancellationToken.None])!;
                Require(candidates.Count == 1 && candidates[0].ServerBindingId == row.Binding.Id && candidates[0].Package.ResourceId == update.Id, "bound server participates in update discovery with source identity");
                MainWindow.ValidateServerUpdateFile(updatePath, candidates[0].Version);
                Require(true, "server update validation accepts matching Windows x64 executable");
                var rejectedVersion = false; try { MainWindow.ValidateServerUpdateFile(updatePath, new Version(999, 0, 0)); } catch (InvalidDataException) { rejectedVersion = true; }
                Require(rejectedVersion, "server update validation rejects advertised version mismatch");
                var ownGroup = store.GetResourceGroups().First();
                var publishDialog = new ServerPublicationDialog(store, "group", ownGroup.Id, ownGroup.Name);
                Require(publishDialog.Choices.Count() == 2 && !publishDialog.IsVisible, "publication dialog lists both server targets without showing a window"); publishDialog.Close();
                Control<ListBox>("NavList").SelectedValue = "7";
                var directory = Control<ListBox>("ServerList");
                Require(directory.SelectedItem is MainWindow.ServerTabRow { Status: "在线" }, "server directory initially highlights an active connection");
                var ad = new FeedbackServerAdvertisement(FeedbackRules.DiscoveryProtocol, "response", row.Binding.ServerId,
                    "unverified name", new Uri(row.Address).Port, "0.1.0", "127.0.0.1");
                var verified = await MainWindow.ProbeServersAsync([ad, ad with { ServerId = Guid.NewGuid().ToString("N") }]);
                Require(verified.Length == 1 && verified[0].Binding.PublicKey == row.Binding.PublicKey && verified[0].Name != ad.Name &&
                    verified[0].Address == row.Address, "workspace discovery checks identity and reads actual capabilities on loopback");
                var remote = ad with { Address = "192.0.2.15", ApiPort = 37644, Name = "Server test" };
                var publicInfo = (await client.InspectAsync(one.Address)) with { Name = remote.Name };
                var lan = remote with { Address = "192.168.3.120", ApiPort = 41234 };
                var directHandler = new DiscoveryResponse(publicInfo, publicInfo);
                using var directHttp = new HttpClient(directHandler);
                var direct = await MainWindow.ProbeServerAsync(directHttp, lan, false, default);
                Require(direct?.Address == "http://192.168.3.120:41234" && directHandler.Requests.SequenceEqual(
                    ["http://192.168.3.120:41234/api/v1/workspace/capabilities"]),
                    "LAN discovery uses the sender IP and advertised port without a second HTTPS probe");
                var dialog = new ServerAddressDialog(null, (_, _) => Task.CompletedTask, direct);
                Require(((StackPanel)dialog.Content).Children.OfType<TextBox>().Last().Text == direct!.Address &&
                    !dialog.IsVisible, "manual connection keeps the complete address from discovery");
                dialog.Close();
                var publicHandler = new DiscoveryResponse(publicInfo, publicInfo);
                using var tls = new HttpClient(publicHandler);
                var secure = await MainWindow.ProbeServerAsync(tls, remote, false, default);
                Require(secure?.Address == "https://192.0.2.15" && publicHandler.Requests.All(s => s.StartsWith("https://")),
                    "public addresses use only HTTPS during discovery and enrollment");
                var wrongId = remote with { ServerId = Guid.NewGuid().ToString("N") };
                Require(await MainWindow.ProbeServerAsync(tls, wrongId, false, default) == null &&
                    await MainWindow.ProbeServerAsync(directHttp, lan with { ServerId = wrongId.ServerId }, false, default) == null,
                    "neither LAN nor HTTPS can claim a different server ID");
                var unverified = MainWindow.ServerTabRow.Candidate(publicInfo, "http://192.0.2.15:37644");
                var candidate = MainWindow.ServerTabRow.Candidate(new WorkspaceCapabilities(WorkspaceProtocol.Protocol,
                    Guid.NewGuid().ToString("N"), "发现的服务器", "0.6.1", "example", ["library-v1"]), "http://192.168.1.90:37644");
                typeof(MainWindow).GetField("discoveredServers", Private)!.SetValue(window, new[] { candidate, candidate, verified[0] });
                typeof(MainWindow).GetMethod("RefreshServerDirectory", Private)!.Invoke(window, null);
                Require(directory.Items.Count == 3 && window.Servers.Count == 2, "LAN candidates deduplicated and not auto-joined");
                directory.SelectedItem = candidate;
                Require(Control<Button>("ConnectSelected").Content.ToString() == "连接", "unbound candidate shows connect action");
                typeof(MainWindow).GetMethod("RefreshServerDirectory", Private)!.Invoke(window, null);
                Require(directory.SelectedItem == candidate && !Control<Button>("ServerUploadButton").IsEnabled,
                    "refresh retains inspected server without enabling uploads to a discovery result");
                Control<ListBox>("NavList").SelectedIndex = 0;
                Control<ListBox>("NavList").SelectedValue = "7";
                Require(directory.SelectedItem is MainWindow.ServerTabRow { Status: "在线" }, "returning to server page focuses an online connection");
                directory.SelectedItem = row;
                var root = (FrameworkElement)window.Content;
                foreach (var size in new[] { (1260, 780), (1010, 630) })
                {
                    root.Measure(new Size(size.Item1, size.Item2)); root.Arrange(new Rect(0, 0, size.Item1, size.Item2)); root.UpdateLayout();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Require(Control<TextBlock>("ServerStateText").Text == "在线" && Control<DockPanel>("ServerInspector").DataContext == row,
                        $"selected connection details at {size}");
                    Require(Control<Button>("ServerUploadButton").IsEnabled, $"upload available for supported active server at {size}");
                    var tab = (ListBoxItem)directory.ItemContainerGenerator.ContainerFromIndex(0);
                    Require(tab.ActualHeight > 10 && tab.ActualWidth > 50, $"server list has visible rows at {size}");
                    var bitmap = new RenderTargetBitmap(size.Item1, size.Item2, 96, 96, PixelFormats.Pbgra32);
                    var background = new DrawingVisual(); using (var drawing = background.RenderOpen()) drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(246, 248, 251)), null, new Rect(0, 0, size.Item1, size.Item2));
                    bitmap.Render(background); bitmap.Render(root);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(Output, $"servers-{size.Item1}.png")); encoder.Save(file);
                }
                Control<ListBox>("NavList").SelectedIndex = 0;
                var deviceSources = Control<ComboBox>("DeviceSource");
                deviceSources.SelectedIndex = window.Servers.IndexOf(row) + 1;
                root.UpdateLayout();
                Require(Control<Grid>("ServerDevices").DataContext == row && Control<Grid>("DirectDevices").Visibility == Visibility.Collapsed,
                    "device source switches to the selected server without a duplicate server-page resource view");
                var selectedFile = row.ResourceTree.SelectMany(n => n.Children).First(n => n.RemoteRow?.Resource.Id == shared.Id);
                selectedFile.IsSelected = true;
                root.UpdateLayout();
                Require(Control<TreeView>("ServerFilesTree").SelectedItem == selectedFile, "server file selection bound to visible device tree");
                Require(row.CanDownload && row.ResourceDetail.Contains(shared.Name) && Control<Button>("ServerFileDownload").IsEnabled,
                    "server file in devices page exposes details and download action");
                deviceSources.SelectedIndex = 0;
                Require(Control<Grid>("DirectDevices").Visibility == Visibility.Visible && Control<Grid>("ServerDevices").Visibility == Visibility.Collapsed,
                    "direct devices restored without losing the saved server");
                var uploadJob = new WorkspaceUploadManager(store, client).Create(row.Binding, sharedPath, GroupAccess.Public, []);
                typeof(MainWindow).GetMethod("StartUpload", Private)!.Invoke(window, [uploadJob.Id]);
                await Until(() => store.GetUploads().Single(j => j.Id == uploadJob.Id).Status == "已完成");
                await Until(() => row.Catalogs.Any(c => c.Owner == store.GetSettings().Profile.DeviceId && c.Catalog.Resources.Any(r => r.Id == uploadJob.Id)));
                row.SelectedMember = row.Members.Single(m => m.DeviceId == store.GetSettings().Profile.DeviceId);
                var storedNode = row.ResourceTree.SelectMany(n => n.Children).Single(n => n.RemoteRow?.Resource.Id == uploadJob.Id);
                row.SelectedResource = storedNode; row.Notify();
                Require(row.CanDownload && row.ResourceDetail.Contains("服务器存储"), "background upload completes and exposes stored-resource details");
                typeof(MainWindow).GetMethod("ServerFavorite_Click", Private)!.Invoke(window, [new Button { DataContext = row }, new RoutedEventArgs()]);
                Require(window.Favorites.Any(f => f.Favorite.ServerId == row.Binding.ServerId && f.Favorite.ServerStored && f.Status == "可下载"), "server favorite records server identity and storage mode in favorites page");
                Require(window.Uploads.Any(u => u.Id == uploadJob.Id && u.Text.Contains("已完成")), "persistent upload task exposes completion and byte progress");
                var permissionDialog = new StoredPermissionDialog(row.Binding.Cached!.Members, new(GroupAccess.Private, []));
                Require(permissionDialog.Permission.Access == GroupAccess.Private && !permissionDialog.IsVisible, "stored permission editor preserves private selection without opening a window"); permissionDialog.Close();
                var clientVersion = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
                Require(row.VersionDetail.Contains("0.5.0") && row.VersionDetail.Contains(clientVersion), "server and client versions are independently displayed");
                typeof(MainWindow).GetField("editingServer", Private)!.SetValue(window, true);
                var control = await window.HandleLocalControlAsync(new(1, "shutdown", Environment.ProcessId), default);
                Require(!control.Success && control.Error == "editing_server", "background shutdown protects server editor");
                typeof(MainWindow).GetField("editingServer", Private)!.SetValue(window, false);
                var address = one.Address;
                await one.DisposeAsync(); one = null;
                await Until(() => row.Status.StartsWith("离线"));
                Require(row.Members.Count == 2 && row.Members.All(m => m.State == "缓存 · 待核对"), "offline roster retained and never presented as live");
                row.Catalogs = [];
                one = await Host.Start(Path.Combine(rootDir, "one"), address);
                await Until(() => row.Status == "在线");
                Require(row.Members.Count == 2, "client automatically reconnects to restarted server with original identity");
                await Until(() => row.Catalogs.Any(c => c.Owner == otherStore.GetSettings().Profile.DeviceId &&
                    c.Catalog.Resources.Count == 2 && !c.Online));
                Require(!row.Catalogs.Single(c => c.Owner == otherStore.GetSettings().Profile.DeviceId).Online, "persisted catalog survives restart while offline publisher is not downloadable");
                Require((await client.LibraryAsync(row.Binding, row.Session!, default)).Single().Versions.Length == 2, "library survives server restart");
                Require((await client.PendingNoticesAsync(row.Binding, row.Session!, default)).Single().Id == persistedId, "unread notice survives server restart");
                var replacement = await client.JoinAsync(row.Binding);
                await Until(() => row.Status == "连接受限");
                await Task.Delay(1500);
                Require(row.Status == "连接受限" && row.Worker!.IsCompleted, "superseded connection stops retries instead of stealing session back");
                await CallAsync("StopServerAsync", row); store.RemoveServerBinding(row.Binding.Id); window.Servers.Remove(row);
                Require(store.GetServerBindings().Count == 1 && window.Servers.Single().Status == "在线", "remove leaves other connection active");
                var saved = window.Servers.Single();
                var serverTwo = MainWindow.ServerTabRow.Candidate(await client.InspectAsync(two.Address), two.Address);
                var serverOne = MainWindow.ServerTabRow.Candidate(await client.InspectAsync(one.Address), one.Address);
                await window.TryAutoConnectAsync([serverOne], default);
                Require(window.Servers.Single() == saved, "a saved choice prevents a second automatic join");
                await CallAsync("StopServerAsync", saved);
                void SetAutomaticConnection(bool enabled)
                {
                    var profile = store.GetSettings();
                    store.SaveSettings(profile.Profile.Nickname, profile.Profile.Avatar, profile.ListenPort, profile.CloseToTray, true, enabled);
                    typeof(MainWindow).GetMethod("CaptureSavedSettings", Private)!.Invoke(window, null);
                    typeof(MainWindow).GetMethod("ApplyServerConnectionPreference", Private)!.Invoke(window, [enabled]);
                }
                SetAutomaticConnection(false);
                typeof(MainWindow).GetMethod("StartServers", Private)!.Invoke(window, null);
                Require(saved.Session == null && saved.Status == "未连接" && saved.ConnectLabel == "连接",
                    "disabling automatic connections leaves history ready for manual connection");
                directory.SelectedItem = saved;
                typeof(MainWindow).GetMethod("ReconnectServer_Click", Private)!.Invoke(window, [window, new RoutedEventArgs()]);
                await Until(() => saved.Status == "在线");
                Require(saved.Session != null, "manual connection works while auto-connect is off");
                await CallAsync("StopServerAsync", saved);
                store.RemoveServerBinding(saved.Binding.Id);
                window.Servers.Remove(saved);
                await window.TryAutoConnectAsync([serverTwo], default);
                Require(window.Servers.Count == 0 && store.GetServerBindings().Count == 0, "disabled automatic selection skips LAN enrollment");
                SetAutomaticConnection(true);
                var mismatch = MainWindow.ServerTabRow.Candidate((await client.InspectAsync(one.Address)) with { PublicKey = "changed" }, one.Address);
                await window.TryAutoConnectAsync([unverified, mismatch], default);
                Require(window.Servers.Count == 0 && store.GetServerBindings().Count == 0, "failed identity verification never saves a server");
                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                await window.TryAutoConnectAsync([serverOne], canceled.Token);
                Require(window.Servers.Count == 0 && store.GetServerBindings().Count == 0,
                    "canceled discovery cannot create a saved binding");
                await window.TryAutoConnectAsync([serverTwo, serverOne], default);
                await Until(() => window.Servers.Count == 1 && window.Servers[0].Status == "在线");
                Require(window.Servers.Single().Address == two.Address && store.GetServerBindings().Single().Address == two.Address &&
                    directory.SelectedItem == window.Servers[0], "first usable LAN server is joined once, highlighted, and remembered");
                Require(!window.IsVisible, "all checks ran without opening windows");
                Console.WriteLine($"PASS: {checks} isolated server UI checks.");
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); result = 1; }
            finally
            {
                if (window is not null) await (Task)typeof(MainWindow).GetMethod("StopServersAsync", Private)!.Invoke(window, null)!;
                if (one is not null) await one.DisposeAsync(); if (two is not null) await two.DisposeAsync();
                if (window is not null) await (Task)typeof(MainWindow).GetMethod("ExitAsync", Private)!.Invoke(window, null)!; else app.Shutdown();
            }
        });
        app.Run();
        if (gitCheck || softwareCheck || releaseCheck || profileCheck) RemoveCheckFixture(rootDir);
        return result;
    }
    private static async Task Until(Func<bool> condition) { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40)); while (!condition()) await Task.Delay(50, timeout.Token); }
    private static void Require(bool value, string message) { if (!value) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }
    private sealed class DiscoveryResponse(WorkspaceCapabilities plain, WorkspaceCapabilities secure) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != "/api/v1/workspace/capabilities")
                throw new InvalidOperationException("Discovery must only read public capabilities");
            Requests.Add(request.RequestUri.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage
            {
                Content = JsonContent.Create(request.RequestUri.Scheme == Uri.UriSchemeHttps ? secure : plain)
            });
        }
    }

    private sealed class Host(WebApplication app) : IWebsiteHost
    {
        internal WorkspaceHub Hub => app.Services.GetRequiredService<WorkspaceHub>();
        public string Address => app.Urls.Single();
        public volatile bool LegacyLibrary;
        public volatile string? FeedbackIdentity;
        public Func<WorkspaceResourceRequest, CancellationToken, Task>? BeforeRead;
        public static async Task<Host> Start(string path, string address = "http://127.0.0.1:0", bool simulateUpgrade = false)
        {
            var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders(); builder.WebHost.UseUrls(address);
            builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = Website.PackageLimit);
            builder.Services.AddSingleton(new ServerStore(path, "Test")); builder.Services.AddSingleton(new ServerRuntimeOptions(path, "Test", 1, 2, 3, "0.5.0", ApiAddress: "127.0.0.1"));
            builder.Services.AddSingleton<WorkspaceHub>(); builder.Services.AddHostedService(s => s.GetRequiredService<WorkspaceHub>());
            var app = builder.Build();
            var host = new Host(app) { LegacyLibrary = simulateUpgrade };
            app.Use(async (context, next) =>
            {
                if (host.BeforeRead is { } intercept && context.Request.Path == "/api/v1/workspace/storage/read")
                {
                    context.Request.EnableBuffering();
                    var request = await context.Request.ReadFromJsonAsync<WorkspaceResourceRequest>(context.RequestAborted);
                    context.Request.Body.Position = 0;
                    await intercept(request!, context.RequestAborted);
                }
                await next(context);
            });
            if (simulateUpgrade)
            {
                app.Use(async (context, next) =>
                {
                    if (context.Request.Path != "/api/v1/workspace/capabilities") { await next(context); return; }
                    var info = app.Services.GetRequiredService<WorkspaceHub>().Capabilities;
                    var old = host.LegacyLibrary;
                    await context.Response.WriteAsJsonAsync(info with
                    {
                        Version = old ? "0.7.2" : "0.8.1",
                        Features = old ? info.Features!.Where(f => f != LibraryCatalog.Feature && f != LibrarySkill.Feature && f != LibraryItem.SoftwareCategoriesFeature && f != LibraryTrashEntry.Feature).ToArray() : info.Features
                    });
                });
            }
            app.MapGet("/api/v1/capabilities", () => new FeedbackServerCapabilities(host.FeedbackIdentity ?? "",
                "隔离服务", "0.10.2", FeedbackRules.Protocol, 10, 26214400, 52428800));
            app.MapWorkspace();
            await app.StartAsync();
            return host;
        }
        public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
    }
}
