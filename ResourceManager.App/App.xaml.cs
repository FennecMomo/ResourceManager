using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class App : System.Windows.Application
{
    private SingleInstanceCoordinator? singleInstance;
    private LocalControlServer? localControl;
    private LocalAiBridge? localAiBridge;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception) AppLog.Write("未处理的进程异常", exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Write("未观察的后台任务异常", args.Exception);
            args.SetObserved();
        };
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Write("未处理的界面异常", e.Exception);
    }

    private async void App_Startup(object sender, StartupEventArgs e)
    {
        if (e.Args.Length == 1 && e.Args[0] == "--mcp")
        {
            try { await ResourceManagerMcpHost.RunAsync(); Shutdown(); }
            catch (Exception ex) { AppLog.Write("MCP 进程运行失败", ex); Shutdown(8); }
            return;
        }
        var background = e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        try
        {
            if (WindowsDesktopContext.EnsureNativeDesktop(e.Args)) { Shutdown(); return; }
        }
        catch (Exception ex)
        {
            if (background) { AppLog.Write("后台启动环境检查失败", ex); Shutdown(6); return; }
            System.Windows.MessageBox.Show($"无法确认统一的资料位置，程序尚未打开数据库。\n\n{ex.Message}",
                "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(6);
            return;
        }
        var arguments = e.Args.Where(argument => argument != WindowsDesktopContext.RelaunchArgument).ToArray();
        var storageRestart = arguments is ["--storage-restart", _] or ["--storage-restart", _, "--background"];
        if (storageRestart && int.TryParse(arguments[1], out var parentId))
        {
            try
            {
                using var parent = Process.GetProcessById(parentId);
                await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            }
            catch (ArgumentException) { }
            catch (TimeoutException) { Shutdown(5); return; }
        }
        if (arguments.Length > 0 && arguments[0] == "--apply-update")
        {
            int code;
            try { code = await ClientUpdate.ApplyAsync(arguments.Skip(1).ToArray()); }
            catch (Exception ex)
            {
                ClientUpdate.Log("更新器启动失败", ex);
                if (arguments.Length == 5 && arguments[3] == "restart" && ex is not InvalidOperationException)
                    System.Windows.MessageBox.Show(ex.Message, "无法开始更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                code = 4;
            }
            Shutdown(code);
            return;
        }

        using var launch = arguments is ["--update-start", _] or ["--update-start", _, "--background"]
            ? UpdateHandshake.Open(arguments[1]) : null;
        if (launch == null && ClientUpdateGuard.Redirect(!background && !arguments.Contains("--startup", StringComparer.OrdinalIgnoreCase)))
        {
            Shutdown();
            return;
        }
        var explorerAction = ExplorerFileAction.Parse(arguments);

        singleInstance = new SingleInstanceCoordinator();
        if (!singleInstance.IsPrimary)
        {
            if (explorerAction is not null)
            {
                if (!await SingleInstanceCoordinator.ForwardExplorerActionAsync(explorerAction))
                    System.Windows.MessageBox.Show("无法把文件交给正在运行的 ResourceManager，请稍后重试。", "ResourceManager");
            }
            else if (!background && !arguments.Contains("--startup", StringComparer.OrdinalIgnoreCase))
                await SingleInstanceCoordinator.ActivatePrimaryAsync();
            Shutdown();
            return;
        }

        if (background)
        {
            try
            {
                var existing = StorageBootstrap.Locations.ReadForStartup(ex => AppLog.Write("后台启动引导配置不可用", ex))
                    ?? new StorageConfiguration(NodeDefaults.LegacyDataDirectory);
                if (existing.Pending is not null)
                {
                    if (!storageRestart) throw new IOException("存在待处理迁移；请正常打开程序完成迁移或选择新建资料。");
                    existing = await StorageBootstrap.CompleteBackgroundMigrationAsync(StorageBootstrap.Locations, existing);
                }
                existing = StorageBootstrap.Locations.PrepareForStartup(existing, StorageBootstrap.RecoveryRoot,
                    ex => AppLog.Write("后台启动原资料无法使用，已切换新资料目录", ex));
                NodeDefaults.UseDataDirectory(existing.Directory);
            }
            catch (Exception ex) { AppLog.Write("后台启动资料检查失败", ex); Shutdown(7); return; }
        }
        else if (!await StorageBootstrap.PrepareAsync()) { Shutdown(); return; }
        await GitTools.InitializeAsync(typeof(App).Assembly, NodeDefaults.DataDirectory,
            ex => AppLog.Write("内置 Git 工具初始化失败", ex));
        var startup = background || arguments.Contains("--startup", StringComparer.OrdinalIgnoreCase);
        var window = new MainWindow(startup);
        var storage = StorageBootstrap.Locations.Read()!;
        StorageBootstrap.Locations.Save(storage with { Initialized = true });
        MainWindow = window;
        singleInstance.StartListening(() => Dispatcher.BeginInvoke(window.ShowWindow),
            action => Dispatcher.BeginInvoke(() => _ = window.HandleExplorerFileActionAsync(action)));
        localControl = new LocalControlServer(window.HandleLocalControlAsync);
        localAiBridge = new LocalAiBridge(window.HandleAiBridgeAsync);
        try { ExplorerFileActions.RegisterInstalledClient(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AppLog.Write("无法注册 Windows 文件右键菜单", ex);
        }
        window.Show();
        if (launch != null)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window.IsLoaded && !Dispatcher.HasShutdownStarted) launch.Set();
        }
        _ = Task.Run(ClientSkills.SyncInstalled);
        if (explorerAction is not null) await window.HandleExplorerFileActionAsync(explorerAction);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        localControl?.Dispose();
        localAiBridge?.Dispose();
        singleInstance?.Dispose();
        base.OnExit(e);
    }
}
