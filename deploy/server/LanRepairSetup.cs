using System;
using System.Diagnostics;
using System.IO;
using System.Management.Automation;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;

// Windows .NET Framework + Windows PowerShell 5.1. No extraction or server update.
internal static class LanRepairSetup
{
    const string Title = "资源管理器 · 网络修复助手";

    [STAThread]
    static int Main(string[] args)
    {
        bool check = args.Length > 0 && args[0] == "--check";
        int port = 37646;
        if (args.Length != 0 && (!check || args.Length > 2 ||
            (args.Length == 2 && (!int.TryParse(args[1], out port) || port < 1 || port > 65535))))
            return 2;

        try
        {
            var self = Assembly.GetExecutingAssembly();
            if (!check && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Process.Start(new ProcessStartInfo(self.Location) { UseShellExecute = true, Verb = "runas" });
                return 0;
            }
            Environment.SetEnvironmentVariable("PSModulePath",
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules"));
            using (var script = new StreamReader(self.GetManifestResourceStream("Setup")))
            using (var ps = PowerShell.Create())
            {
                ps.AddScript(script.ReadToEnd()).AddParameter("AdminPort", port).AddParameter("CheckOnly", check);
                var output = ps.Invoke();
                if (ps.HadErrors) throw new InvalidOperationException(ps.Streams.Error[0].ToString());
                if (output.Count != 1) throw new InvalidOperationException("无法确认助手状态。");
                if (check) Console.WriteLine(output[0].Properties["Service"].Value);
                else MessageBox.Show("网络修复助手已启用。无需重启服务端。\n服务监测页将在约 3 分钟内刷新状态。", Title);
                return 0;
            }
        }
        catch (Exception ex)
        {
            if (check) Console.Error.WriteLine(ex.Message);
            else MessageBox.Show("未能确认启用成功。请检查本机服务端是否正在运行。\n" + ex.Message,
                Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }
}
