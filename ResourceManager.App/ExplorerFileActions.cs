using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ResourceManager.App;

internal sealed record ExplorerFileAction(string Command, string Path)
{
    public const string Publish = "--explorer-publish";
    public const string Send = "--explorer-send";

    public static ExplorerFileAction? Parse(string[] arguments) => arguments.Length == 2 &&
        IsValid(arguments[0], arguments[1]) ? new(arguments[0], arguments[1]) : null;

    public static bool IsValid(string? command, string? path) => command is Publish or Send &&
        path is { Length: > 0 and <= 32767 } && System.IO.Path.IsPathFullyQualified(path);
}

internal static class ExplorerFileActions
{
    private const uint AssociationsChanged = 0x08000000;

    public static void RegisterInstalledClient()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "ResourceManager", "ResourceManager.exe");
        if (!string.Equals(Environment.ProcessPath, installed, StringComparison.OrdinalIgnoreCase)) return;

        var changed = false;
        foreach (var fileClass in new[] { "*", "Directory" })
        {
            var parent = $@"Software\Classes\{fileClass}\shell";
            changed |= RegisterVerb(parent, "ResourceManager.Publish", "发布到 ResourceManager", installed, ExplorerFileAction.Publish);
            changed |= RegisterVerb(parent, "ResourceManager.Send", "递交到 ResourceManager 聊天", installed, ExplorerFileAction.Send);
        }
        if (changed) SHChangeNotify(AssociationsChanged, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static bool RegisterVerb(string parent, string name, string label, string executable, string action)
    {
        using var verb = Registry.CurrentUser.CreateSubKey($@"{parent}\{name}");
        using var command = verb.CreateSubKey("command");
        var changed = SetIfChanged(verb, "MUIVerb", label);
        changed |= SetIfChanged(verb, "Icon", $"\"{executable}\",0");
        changed |= SetIfChanged(verb, "MultiSelectModel", "Single");
        changed |= SetIfChanged(command, "", $"\"{executable}\" {action} \"%1\"");
        return changed;
    }

    private static bool SetIfChanged(RegistryKey key, string name, string value)
    {
        if (key.GetValue(name) is string existing && existing == value) return false;
        key.SetValue(name, value, RegistryValueKind.String);
        return true;
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
