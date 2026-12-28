using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ResourceManager.App;

internal static class ClientSkills
{
    internal sealed record Template(string Name, string Content, string Sha256);
    internal sealed record Copy(string Name, string Path, string State);
    private const int MaxBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Lazy<Dictionary<string, string[]>> Known = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(ReadAsset("SkillReleases.json"))!);
    internal static readonly Template Manager = Load("resource-manager", "AiSkill.md");
    internal static readonly Template Library = Load("resource-library", "LibrarySkill.md");
    private static volatile Copy[] lastSync = [];
    internal static IEnumerable<Copy> LastSync(string name) => lastSync.Where(c => c.Name == name);

    private static string ReadAsset(string file)
    {
        using var stream = typeof(ClientSkills).Assembly.GetManifestResourceStream("ResourceManager." + file)
            ?? throw new InvalidOperationException("缺少内置 Skill 文件 " + file);
        using var reader = new StreamReader(stream, Utf8);
        return reader.ReadToEnd();
    }

    // Normalize only the BOM and line endings introduced by editors and copying from Help.
    internal static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(
        Utf8.GetBytes(text.TrimStart('\uFEFF').Replace("\r\n", "\n").TrimEnd('\n'))));

    private static Template Load(string name, string file)
    {
        var text = ReadAsset(file).TrimEnd();
        return new(name, text, Digest(text));
    }

    internal static bool Published(Template skill, string digest) =>
        Known.Value.TryGetValue(skill.Name, out var entries) && entries.Contains(digest, StringComparer.Ordinal);

    internal static IEnumerable<string> SkillRoots(string home, string? codexHome, string? additional)
    {
        if (Path.IsPathFullyQualified(home))
        {
            yield return Path.Combine(home, ".codex", "skills");
            yield return Path.Combine(home, ".agents", "skills");
            yield return Path.Combine(home, ".claude", "skills");
        }
        if (codexHome != null && Path.IsPathFullyQualified(codexHome)) yield return Path.Combine(codexHome, "skills");
        if (additional != null && Path.IsPathFullyQualified(additional)) yield return additional;
    }

    internal static void SyncInstalled()
    {
        try
        {
            var roots = SkillRoots(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("CODEX_HOME"), Environment.GetEnvironmentVariable("RESOURCEMANAGER_SKILLS_DIR"));
            lastSync = Sync(roots, [Manager, Library]);
        }
        catch (Exception e) { AppLog.Write("检查配套 Skill 失败", e); }
    }

    internal static Copy[] Sync(IEnumerable<string> roots, Template[] templates)
    {
        var results = new List<Copy>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        foreach (var skill in templates)
        {
            var path = Path.Combine(root, skill.Name, "SKILL.md");
            if (!File.Exists(path)) continue;
            try
            {
                results.Add(new(skill.Name, path, Refresh(path, skill)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                results.Add(new(skill.Name, path, "skipped"));
            }
        }
        return results.ToArray();
    }

    private static string Refresh(string path, Template skill)
    {
        // A linked directory or file can belong to a project or a different installation.
        for (var current = path; current != null; current = Path.GetDirectoryName(current))
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return "linked";
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (source.Length is 0 or > MaxBytes) return "custom";
        using var reader = new StreamReader(source, Utf8, detectEncodingFromByteOrderMarks: false);
        var previous = Digest(reader.ReadToEnd());
        if (previous == skill.Sha256) return "current";
        // Unknown copies include user edits and releases newer than this executable.
        if (!Published(skill, previous)) return "custom";
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) return "skipped";

        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(Utf8.GetBytes(skill.Content + "\n"));
            File.Replace(staging, path, null);
            return "updated";
        }
        finally { File.Delete(staging); }
    }
}
