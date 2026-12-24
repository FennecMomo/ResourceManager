using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ResourceManager.App;

internal static partial class Program
{
    private static async Task CheckClientUpdate(string root)
    {
        Directory.CreateDirectory(root);
        var previous = Path.Combine(root, "示例 安装位置.exe");
        var package = Path.Combine(root, "update.exe");
        File.WriteAllText(previous, "v1");
        File.WriteAllText(package, "v2");
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package)));
        var suffix = Guid.NewGuid().ToString("N");
        var name = SingleInstanceCoordinator.InstanceName + suffix;
        using var bridge = ClientUpdateGuard.BridgeSignal(previous);
        using var unrelated = ClientUpdateGuard.BridgeSignal(package);
        var primary = new Mutex(true, name, out var created);
        using (var guard = new ClientUpdateGuard(previous, suffix))
        {
            Require(created && !await guard.WaitForExitAsync(TimeSpan.FromMilliseconds(60)), "updater waits for original primary");
            primary.ReleaseMutex();
            primary.Dispose();
            Require(await guard.WaitForExitAsync(TimeSpan.FromSeconds(1)), "original primary exits");
            using (var duplicate = new Mutex(true, name, out var duplicatePrimary))
                Require(!duplicatePrimary, "double-click in a pre-1.9 client cannot take over during replacement");
            Require(ClientUpdateGuard.Redirect(true, suffix) && guard.Requested && !guard.Requested,
                "interactive double-click directed to update window");
            Require(ClientUpdateGuard.Redirect(false, suffix) && !guard.Requested, "background start does not surface updater");
            try { using var another = new ClientUpdateGuard(previous, suffix); throw new Exception("duplicate updater"); }
            catch (InvalidOperationException) { Require(guard.Requested, "only one update worker"); }
            guard.Listen();
            Require(bridge.WaitOne(0) && !unrelated.WaitOne(0), "only this executable's MCP receives stop signal");
            guard.ReleaseForLaunch();
            using var replacement = new Mutex(true, name, out var nextPrimary);
            Require(nextPrimary && ClientUpdateGuard.Redirect(true, suffix), "new primary can start, manual launch stays gated until confirmation");
            replacement.ReleaseMutex();
        }
        Require(!ClientUpdateGuard.Redirect(true, suffix) && !bridge.WaitOne(0), "normal startup restored after handoff");
        using (var ready = new UpdateHandshake())
        {
            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
            info.ArgumentList.Add("--update-signal-fixture");
            info.ArgumentList.Add(ready.Id);
            using var child = Process.Start(info)!;
            await ready.WaitAsync(child, TimeSpan.FromSeconds(10), "隔离客户端");
            await child.WaitForExitAsync();
            Require(child.ExitCode == 0, "independent process acknowledged startup over one-time event");
            using var missing = new UpdateHandshake();
            try { await missing.WaitAsync(child, TimeSpan.FromSeconds(1), "隔离客户端"); throw new Exception("missing acknowledgement accepted"); }
            catch (IOException) { Require(true, "early exit detected even with code zero"); }
        }
        var damaged = new ClientUpdateFiles(package, previous, new string('a', 64), TimeSpan.Zero);
        try { await damaged.StageAsync(); throw new Exception("bad package accepted"); }
        catch (InvalidDataException) { Require(damaged.StagedCopy == null && File.ReadAllText(previous) == "v1", "invalid package never replaces current version"); }
        var files = new ClientUpdateFiles(package, previous, digest, TimeSpan.FromMilliseconds(300));
        await files.StageAsync();
        var busy = "";
        using (var hold = new FileStream(previous, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { await files.ReplaceAsync(s => busy = s); throw new Exception("lock ignored"); }
            catch (IOException) { Require(busy.Length > 0 && !files.Installed && File.ReadAllText(previous) == "v1", "real file lock blocks replacement and reports reason"); }
        }
        Console.WriteLine("Lock detail: " + busy);
        await files.ReplaceAsync(_ => throw new Exception("still locked"));
        Require(File.ReadAllText(previous) == "v2" && File.ReadAllText(files.Backup) == "v1", "retry succeeds, backup retained until new window ready");
        await files.RestoreAsync();
        Require(!files.Installed && File.ReadAllText(previous) == "v1" && !files.HasBackup, "failed launch can restore original EXE");
        await files.StageAsync();
        await files.ReplaceAsync(_ => { });
        files.Commit();
        Require(File.ReadAllText(previous) == "v2" && Directory.GetFiles(root).Length == 2, "successful commit removes only worker's temporary files");
        var interrupted = new ClientUpdateFiles(package, previous, digest, TimeSpan.Zero);
        await interrupted.StageAsync();
        interrupted.DiscardCopy();
        Require(File.ReadAllText(previous) == "v2" && Directory.GetFiles(root).Length == 2, "interrupted preparation leaves original and no work file");
        File.WriteAllText(previous, "v1");
        await interrupted.StageAsync();
        await interrupted.ReplaceAsync(_ => { });
        File.WriteAllText(previous, "external replacement");
        try { await interrupted.RestoreAsync(); throw new Exception("external change overwritten"); }
        catch (IOException) { Require(File.ReadAllText(previous) == "external replacement" && File.ReadAllText(interrupted.Backup) == "v1",
            "recovery preserves a third party change and old backup"); }
        File.Delete(previous);
        await interrupted.RestoreAsync();
        using (var reopened = new Mutex(true, name, out var acquired))
        {
            Require(acquired && File.ReadAllText(previous) == "v1", "missing executable restored and ordinary startup can become primary");
            reopened.ReleaseMutex();
        }
        var denial = await CheckProtectedClient(previous, package, digest);

        var dialog = new UpdateWindow("1.8.0", typeof(UpdateWindow).Assembly.GetName().Version!.ToString(3));
        dialog.Display(2, "正在替换程序文件，个人资料将保留。");
        RenderOperation(dialog, "client-installing");
        var retry = dialog.AskAsync(2, busy, false, true);
        RenderOperation(dialog, "client-locked");
        ((Button)((Panel)dialog.Restore.Parent).Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(await retry == UpdateChoice.Retry, "retry action routed");
        var reopen = dialog.AskAsync(2, denial + " 原程序未被替换。", false, true);
        RenderOperation(dialog, "client-denied");
        dialog.Restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(await reopen == UpdateChoice.Restore, "access denied offers reopening the unchanged client");
        var restore = dialog.AskAsync(3, "新版客户端提前退出。已保留原版本备份。", true, true);
        dialog.Restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(await restore == UpdateChoice.Restore && !dialog.IsVisible, "restore action routed without displaying a window");
        dialog.Finish();
    }

    private static async Task<string> CheckProtectedClient(string previous, string package, string digest)
    {
        var original = File.GetAttributes(previous);
        var files = new ClientUpdateFiles(package, previous, digest, TimeSpan.Zero);
        try
        {
            File.SetAttributes(previous, original | FileAttributes.ReadOnly);
            await files.StageAsync();
            await files.ReplaceAsync(_ => { });
            Require(File.ReadAllText(previous) == "v2" && File.ReadAllText(files.Backup) == "v1"
                && File.GetAttributes(previous).HasFlag(FileAttributes.ReadOnly), "read-only EXE updated atomically, original retained");
            using (var hold = new FileStream(previous, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { await files.RestoreAsync(); throw new Exception("rollback ignored lock"); }
                catch (IOException ex)
                {
                    Require(ex.Message.Contains("0x80070020") && files.Installed && File.ReadAllText(files.Backup) == "v1"
                        && File.GetAttributes(previous).HasFlag(FileAttributes.ReadOnly), "blocked rollback preserves read-only client and backup");
                }
            }
            await files.RestoreAsync();
            Require(File.ReadAllText(previous) == "v1" && File.GetAttributes(previous) == (original | FileAttributes.ReadOnly)
                && !files.HasBackup, "rollback restores the original read-only EXE and its attributes");

            await files.StageAsync();
            using (var hold = new FileStream(previous, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { await files.ReplaceAsync(_ => { }); throw new Exception("read-only lock ignored"); }
                catch (IOException ex)
                {
                    Require(ex.Message.Contains("0x80070020") && !files.Installed && !files.HasBackup
                        && File.ReadAllText(previous) == "v1" && File.GetAttributes(previous).HasFlag(FileAttributes.ReadOnly),
                        "failed read-only swap reports sharing violation and restores attributes before retry");
                }
            }
            var stale = files.StagedCopy!;
            File.WriteAllText(stale, "tampered");
            await files.StageAsync();
            Require(!File.Exists(stale) && File.ReadAllText(files.StagedCopy!) == "v2", "manual retry discards stale bytes and stages a verified package");
            await files.ReplaceAsync(_ => { });
            File.SetAttributes(previous, original);
            File.Delete(previous);
            await files.RestoreAsync();
            Require(File.ReadAllText(previous) == "v1" && File.GetAttributes(previous).HasFlag(FileAttributes.ReadOnly),
                "missing read-only executable recovered with original attributes");
            await files.StageAsync();
            await files.ReplaceAsync(_ => { });
            files.Commit();
            Require(File.ReadAllText(previous) == "v2" && !files.HasBackup && files.StagedCopy == null,
                "read-only retry succeeds and commit removes only the backup");
        }
        finally
        {
            files.DiscardCopy();
            File.SetAttributes(previous, original);
        }

        // Only change the isolated fixture's ACL. Being allowed to create a sibling file
        // does not imply that Windows will allow replacing the existing executable.
        var exe = new FileInfo(previous);
        var restricted = exe.GetAccessControl(AccessControlSections.Access);
        var originalAcl = restricted.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        using var user = WindowsIdentity.GetCurrent();
        var denyDelete = new FileSystemAccessRule(user.User!, FileSystemRights.Delete, AccessControlType.Deny);
        restricted.AddAccessRule(denyDelete);
        var denied = new ClientUpdateFiles(package, previous, digest, TimeSpan.Zero);
        string message;
        File.WriteAllText(previous, "v1");
        try
        {
            exe.SetAccessControl(restricted);
            await denied.StageAsync();
            try { await denied.ReplaceAsync(_ => { }); throw new Exception("denied deletion ignored"); }
            catch (IOException ex)
            {
                Require(ex.Message.Contains("0x80070005") && ex.Message.Contains(previous) && ex.Message.Contains("权限")
                    && !denied.Installed && !denied.HasBackup && File.ReadAllText(previous) == "v1",
                    "denied replacement identifies the path and permissions without changing the original");
                message = ex.Message;
            }
        }
        finally
        {
            // SetAccessControl only persists modified sections. Reapplying an unedited
            // snapshot would silently leave the test's deny rule on disk.
            restricted.RemoveAccessRuleSpecific(denyDelete);
            exe.SetAccessControl(restricted);
            denied.DiscardCopy();
        }
        Require(exe.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access) == originalAcl,
            "fixture access rules restored and verified on disk");
        return message;
    }

    private static void RenderOperation(Window window, string name)
    {
        var panel = (FrameworkElement)window.Content;
        var width = (int)window.Width - 16;
        panel.Measure(new Size(width, double.PositiveInfinity));
        var height = (int)Math.Ceiling(panel.DesiredSize.Height);
        panel.Arrange(new Rect(0, 0, width, height));
        panel.UpdateLayout();
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var surface = new DrawingVisual();
        using (var draw = surface.RenderOpen()) draw.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        image.Render(surface);
        image.Render(panel);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(Output, name + ".png"));
        png.Save(file);
    }
}
