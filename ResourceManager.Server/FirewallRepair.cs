using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Security.AccessControl;
using ServiceBase = System.ServiceProcess.ServiceBase;
using Microsoft.Win32.SafeHandles;

namespace ResourceManager.Server;

internal sealed record RepairTarget(string ServerId, string Program, string UserSid, int ApiPort, int DiscoveryPort, int AdminPort)
{
    internal bool Matches(string? program, bool enabled, int direction, int action, int protocol, string? ports) =>
        enabled && direction == 1 && action == 1 && string.Equals(program, Program, StringComparison.OrdinalIgnoreCase) &&
        (protocol == 6 && (ports == ApiPort.ToString() || AdminPort > 0 && ports == AdminPort.ToString()) ||
         protocol == 17 && DiscoveryPort > 0 && ports == DiscoveryPort.ToString());
}

// The optional, locally installed service accepts a single operation from one account and
// executable. The caller cannot supply a path, port, rule name, command or network address.
internal static class FirewallRepair
{
    internal static string Name(string id) => "ResourceManager.LanRepair." + id;

    internal static async Task<string> RequestAsync(string id, CancellationToken token, bool checkOnly = false)
    {
        if (!OperatingSystem.IsWindows()) return "unsupported";
        using var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await pipe.ConnectAsync(1200, deadline.Token);
            await pipe.WriteAsync(new byte[] { checkOnly ? (byte)0 : (byte)1 }, deadline.Token);
            var answer = new byte[1];
            await pipe.ReadExactlyAsync(answer, deadline.Token);
            return answer[0] switch
            {
                0 => "available", 1 => "refreshed", 2 => "no-matching-rule",
                3 => "rate-limited", 4 => "not-authorized", _ => "repair-error"
            };
        }
        catch (TimeoutException) { return "not-installed"; }
        catch (UnauthorizedAccessException) { return "not-authorized"; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "repair-timeout"; }
        catch (IOException) { return "repair-error"; }
    }

    [SupportedOSPlatform("windows")]
    internal static int Run()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (!dir.Name.StartsWith("ResourceManager.LanRepair.", StringComparison.Ordinal) ||
            !string.Equals(dir.Parent?.FullName, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                StringComparison.OrdinalIgnoreCase) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 2;
        var target = ManagedInstallation.Read<RepairTarget>(Path.Combine(dir.FullName, "target.json"));
        if (target == null || !Guid.TryParseExact(target.ServerId, "N", out _) || dir.Name != Name(target.ServerId) ||
            !Path.IsPathFullyQualified(target.Program) || Path.GetFileName(target.Program) != "ResourceManager.Server.exe" ||
            target.ApiPort is <= 0 or > 65535 || target.AdminPort is < 0 or > 65535 ||
            target.DiscoveryPort is < 0 or > 65535) return 2;
        using var service = new RepairService(target);
        ServiceBase.Run(service);
        return 0;
    }

    [SupportedOSPlatform("windows")]
    internal static bool Reapply(RepairTarget target)
    {
        var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!;
        dynamic policy = Activator.CreateInstance(policyType)!;
        bool api = false;
        foreach (dynamic rule in policy.Rules)
        {
            if (!(bool)rule.Enabled || (int)rule.Direction != 1 || (int)rule.Action != 1) continue;
            string? program = rule.ApplicationName;
            if (!string.Equals(program, target.Program, StringComparison.OrdinalIgnoreCase)) continue;
            int protocol = rule.Protocol;
            if (protocol is not (6 or 17)) continue;
            string? ports = rule.LocalPorts;
            if (!target.Matches(program, true, 1, 1, protocol, ports)) continue;
            // Commit the unchanged path through INetFwRule. Never disable protection, add
            // rules, modify policy/log settings, change profiles or widen address scopes.
            rule.ApplicationName = program;
            if (protocol == 6 && ports == target.ApiPort.ToString()) api = true;
        }
        return api;
    }

    [SupportedOSPlatform("windows")]
    internal sealed class RepairService : ServiceBase
    {
        private readonly RepairTarget target;
        private readonly Func<RepairTarget, bool> apply;
        private readonly CancellationTokenSource stopping = new();
        private Task? worker;
        private long lastRepair;
        private readonly PipeSecurity security = new();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);

        internal RepairService(RepairTarget target, Func<RepairTarget, bool>? refresh = null)
        {
            this.target = target;
            apply = refresh ?? Reapply;
            ServiceName = Name(target.ServerId);
            AutoLog = false;
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(target.UserSid),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        protected override void OnStart(string[] args) => worker = Task.Run(() => ServeAsync(stopping.Token));

        private byte Respond(NamedPipeServerStream pipe, byte command)
        {
            if (command > 1 || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) return 4;
            using var caller = Process.GetProcessById((int)pid);
            if (!string.Equals(caller.MainModule?.FileName, target.Program, StringComparison.OrdinalIgnoreCase)) return 4;
            if (command == 0) return 0;
            if (lastRepair != 0 && Environment.TickCount64 - lastRepair < 900000) return 3;
            lastRepair = Environment.TickCount64;
            return apply(target) ? (byte)1 : (byte)2;
        }

        internal async Task ServeAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = NamedPipeServerStreamAcl.Create(ServiceName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 128, 128, security);
                    await pipe.WaitForConnectionAsync(token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var data = new byte[1];
                    await pipe.ReadExactlyAsync(data, timeout.Token);
                    try { data[0] = Respond(pipe, data[0]); }
                    catch (Exception) { data[0] = 5; }
                    await pipe.WriteAsync(data, timeout.Token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception) { await Task.Delay(1000, token); }
            }
        }

        protected override void OnStop()
        {
            stopping.Cancel();
            try { worker?.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { }
        }
    }
}
