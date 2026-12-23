using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ResourceManager.App;

internal sealed class ClientUpdateFiles(string package, string target, string sha256, TimeSpan retryWindow)
{
    private readonly string backup = target + ".previous-" + Guid.NewGuid().ToString("N") + ".bak";
    internal string Backup => backup;
    internal bool Installed { get; private set; }
    internal bool HasBackup => File.Exists(backup);
    internal string? StagedCopy { get; private set; }

    // Verify the exact bytes that will be renamed. Nothing is written over the current EXE yet.
    internal async Task StageAsync()
    {
        if (Installed || StagedCopy != null) return;
        var path = Path.Combine(Path.GetDirectoryName(target)!, ".rm-install-" + Guid.NewGuid().ToString("N") + ".tmp");
        await using var source = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        try
        {
            await using var copy = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072, true);
            StagedCopy = path;
            await source.CopyToAsync(copy).ConfigureAwait(false);
            copy.Position = 0;
            if (!sha256.Equals(Convert.ToHexString(await SHA256.HashDataAsync(copy).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装文件校验失败，原版本已保留。请重新下载更新。");
        }
        catch { DiscardCopy(); throw; }
    }

    internal async Task ReplaceAsync(Action<string> occupied)
    {
        if (Installed) return;
        var copy = StagedCopy ?? throw new InvalidOperationException("更新尚未校验。");
        var timer = Stopwatch.StartNew();
        string? blocker = null;
        while (true)
        {
            try
            {
                // File.Replace retains the old binary until the new one acknowledges startup.
                if (HasBackup) throw new IOException("上次替换留下了备份，请先恢复原版本。");
                File.Replace(copy, target, backup, ignoreMetadataErrors: true);
                StagedCopy = null;
                Installed = true;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (HasBackup) throw;
                if (blocker == null)
                {
                    blocker = await Task.Run(() => ClientUpdateLocks.Describe(target));
                    occupied(blocker);
                }
                if (timer.Elapsed >= retryWindow)
                    throw new IOException($"{await Task.Run(() => ClientUpdateLocks.Describe(target))} 关闭占用后重试，或检查安装目录的写入权限。", ex);
                await Task.Delay(250);
            }
        }
    }

    internal async Task RestoreAsync()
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
            File.Replace(backup, target, null, ignoreMetadataErrors: true);
        }
        else File.Move(backup, target);
        Installed = false;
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
        const string unavailable = "暂时无法替换程序文件，可能被占用或没有写入权限。";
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
