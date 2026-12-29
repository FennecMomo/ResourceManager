using System.Runtime.CompilerServices;

namespace ResourceManager.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is not ["--mcp"]) return RunDesktop();

        // A stdio host needs neither a WPF application nor a desktop message loop.
        try
        {
            ResourceManagerMcpHost.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            AppLog.Write("MCP 进程运行失败", ex);
            return 8;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunDesktop()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
