using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ResourceManager.App;

internal sealed class ClientUpdateFiles(string package, string target, string sha256, TimeSpan retryWindow)
{
    private readonly string backup = target + ".previous-" + Guid.NewGuid().ToString("N") + ".bak";
    private bool originalReadOnly;
    internal string Backup => backup;
    internal bool Installed { get; private set; }
    internal bool HasBackup => File.Exists(backup);
    internal string? StagedCopy { get; private set; }

    // Verify the exact bytes that will be renamed. Nothing is written over the current EXE yet.
    internal async Task StageAsync()
    {
        if (Installed) return;
        // A manual retry may come minutes later. Do not trust a previously closed temporary file.
        DiscardCopy();
        var path = Path.Combine(Path.GetDirectoryName(target)!, ".rm-install-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using var source = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
            await using var copy = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072, true);
            StagedCopy = path;
            await source.CopyToAsync(copy).ConfigureAwait(false);
            copy.Position = 0;
            if (!sha256.Equals(Convert.ToHexString(await SHA256.HashDataAsync(copy).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装文件校验失败，原版本已保留。请重新下载更新。");
        }
        catch (UnauthorizedAccessException ex)
        {
            DiscardCopy();
            throw new IOException($"Windows 拒绝准备安装文件（0x{ex.HResult:X8}）。请检查安装包的读取权限和“{Path.GetDirectoryName(target)}”的写入权限。", ex);
        }
        catch { DiscardCopy(); throw; }
    }

    internal async Task ReplaceAsync(Action<string> occupied, Action<string>? trace = null)
    {
        if (Installed) return;
        var copy = StagedCopy ?? throw new InvalidOperationException("更新尚未校验。");
        var timer = Stopwatch.StartNew();
        int? lastError = null;
        while (true)
        {
            if (HasBackup) throw new IOException($"上次替换留下了备份“{backup}”，请先恢复原版本。");
            try
            {
                ReplaceTarget(copy, backup, lastError == null ? trace : null);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Installed || HasBackup || ex is FileNotFoundException or DirectoryNotFoundException) throw;
                var expired = timer.Elapsed >= retryWindow;
                if (lastError != ex.HResult || expired)
                {
                    var reason = await Task.Run(() => DescribeFailure(ex));
                    if (lastError != ex.HResult) occupied(reason);
                    if (expired) throw new IOException(reason, ex);
                    lastError = ex.HResult;
                }
                await Task.Delay(250);
            }
        }
    }

    private string DescribeFailure(Exception error)
    {
        var detail = $"“{target}”（0x{error.HResult:X8}）";
        var owner = ClientUpdateLocks.Describe(target);
        if (owner.Length != 0) return $"无法替换{detail}。{owner}请关闭占用后重试。";
        if (error is UnauthorizedAccessException)
            return $"Windows 拒绝替换{detail}。请检查程序文件的修改权限和所在目录的写入权限，或将客户端放到可写目录后再更新。";
        if (IsSharingViolation(error))
            return $"程序或临时安装文件被占用，无法替换{detail}。请关闭占用后重试。";
        return $"无法替换{detail}。{error.Message}";
    }

    private static bool IsSharingViolation(Exception error) =>
        error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    // Keep ReplaceFile's atomic swap, backup and permission handling in both directions.
    // Remember the flag for recovery even if the new EXE goes missing. Leave the backup
    // writable so a successful commit can delete it without changing any file permissions.
    private void ReplaceTarget(string source, string? saveAs, Action<string>? trace)
    {
        var attributes = File.GetAttributes(target);
        var readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (saveAs != null) originalReadOnly = readOnly;
        trace?.Invoke($"替换前程序文件属性为 {attributes}，目标 {target}");
        if (readOnly)
        {
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("无法自动更改只读链接的属性。");
            File.SetAttributes(target, attributes & ~FileAttributes.ReadOnly);
        }
        var replaced = false;
        try
        {
            File.Replace(source, target, saveAs, ignoreMetadataErrors: true);
            replaced = true;
            Installed = saveAs != null;
            if (Installed) StagedCopy = null;
        }
        finally
        {
            // On failure put the flag back before waiting, showing a prompt, or exiting.
            if ((replaced ? originalReadOnly : readOnly) && File.Exists(target))
                File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        }
    }

    internal async Task RestoreAsync()
    {
        try { await RestoreBackupAsync(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException || IsSharingViolation(ex))
        {
            throw new IOException(await Task.Run(() => DescribeFailure(ex)), ex);
        }
    }

    private async Task RestoreBackupAsync()
    {
        if (!HasBackup)
        {
            if (Installed) throw new IOException("找不到原版本备份，未改动现有程序。");
            return;
        }
        if (File.Exists(target))
        {
            await using (var file = File.OpenRead(target))
            {
                if (!sha256.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file)), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("安装位置的文件已被其他程序更改，保留原版本备份。");
            }
            ReplaceTarget(backup, null, null);
        }
        else
        {
            File.Move(backup, target);
            Installed = false;
            if (originalReadOnly) File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        }
    }

    internal void Commit()
    {
        if (Installed && HasBackup) File.Delete(backup);
    }

    internal void DiscardCopy()
    {
        if (StagedCopy == null) return;
        File.Delete(StagedCopy);
        StagedCopy = null;
    }
}

// Query Restart Manager for this one executable. Never close arbitrary programs.
internal static class ClientUpdateLocks
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        internal int Pid;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Started;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string App;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Service;
        internal uint Type, Status, Session, Restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint handle, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint handle, int count, string[] paths, int apps, IntPtr processes, int services, IntPtr names);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint handle, out uint needed, ref uint count, [In, Out] ProcessInfo[]? info, out uint reasons);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint handle);

    internal static string Describe(string path)
    {
        const string unavailable = "";
        try
        {
            if (RmStartSession(out var session, 0, new StringBuilder(33)) != 0) return unavailable;
            try
            {
                if (RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return unavailable;
                uint count = 0;
                if (RmGetList(session, out var needed, ref count, null, out _) != 234 || needed is 0 or > 1024) return unavailable;
                var entries = new ProcessInfo[needed];
                count = needed;
                if (RmGetList(session, out _, ref count, entries, out _) != 0 || count == 0) return unavailable;
                var names = entries.Take((int)count).Take(4).Select(p => $"{p.App} (PID {p.Pid})");
                return $"程序文件正在被 {string.Join("、", names)} 使用。";
            }
            finally { RmEndSession(session); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        { return unavailable; }
    }
}
