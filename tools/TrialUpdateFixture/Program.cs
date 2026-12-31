using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Test double for Software.v1. Only a disposable installation created by test_client.py
// can accept its own fixture package. Never point it at another application.
Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);
var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
var name = "TrialUpdateFixture.exe";
var self = Path.Combine(root, name);
var marker = Path.Combine(root, "trial-expected.sha256");
if (!File.Exists(marker) || !Path.GetFileName(Directory.GetParent(root)!.FullName).StartsWith("rm-trial-")) return 1;
if (args is ["pipe" or "pipe-hold", _])
{
    await using var channel = new NamedPipeClientStream(".", $"FennecMomo.ResourceManager.Software.v1.{int.Parse(args[1])}", PipeDirection.InOut, PipeOptions.Asynchronous);
    await channel.ConnectAsync(7000);
    using var writer = new StreamWriter(channel, new UTF8Encoding(false), leaveOpen:true) { AutoFlush = true };
    using var reader = new StreamReader(channel, Encoding.UTF8, leaveOpen:true);
    await writer.WriteLineAsync(await Console.In.ReadLineAsync());
    Console.WriteLine(await reader.ReadLineAsync());
    if (args[0] == "pipe-hold") await Console.In.ReadLineAsync();
    return 0;
}
if (args is ["--rm-update", var input])
{
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
        ArgumentList = {Path.Combine(root, "TrialUpdateFixture.dll"), "finish", Environment.ProcessId.ToString(), input}
    };
    Process.Start(start)?.Dispose();
    return 0;
}
if (args is ["finish", var parent, var path])
{
    try { await Process.GetProcessById(int.Parse(parent)).WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
    catch (ArgumentException) { }
    using var request = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
    string Arg(string k) => request.RootElement.GetProperty(k).GetString()!;
    var result = Arg("resultPath");
    if (Arg("exePath") != self || Arg("appId")!="TrialUpdateFixture" || Path.GetDirectoryName(path)!=Path.GetDirectoryName(result)
        || Path.GetFileName(result)!="result.json" || !Path.IsPathFullyQualified(path)) return 3;
    var expected = (await File.ReadAllTextAsync(marker)).Trim();
    using var zip = ZipFile.OpenRead(Arg("packagePath"));
    var dest = Path.Combine(root, "new.exe");
    zip.GetEntry(name)!.ExtractToFile(dest);
    if (Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dest))) != expected ||
        FileVersionInfo.GetVersionInfo(dest).FileVersion != Arg("targetVersion")) return 4;
    File.Replace(dest, self, Path.Combine(root, "old.exe"));
    var actual = FileVersionInfo.GetVersionInfo(self).FileVersion;
    await File.AppendAllTextAsync(Path.Combine(root,"runs.txt"), actual + "\n");
    var output = new { protocol=1, updateId=Arg("updateId"), state="installed", installedVersion=actual, message="fixture installed" };
    await File.WriteAllBytesAsync(result+".new", JsonSerializer.SerializeToUtf8Bytes(output));
    File.Move(result+".new",result);
    return 0;
}
return 1;
