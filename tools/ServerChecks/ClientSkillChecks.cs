using System.IO;
using System.Text;
using ResourceManager.App;

internal static partial class Program
{
    private static void CheckClientSkills(string root, string? historical)
    {
        var code = Path.Combine(root, "codex-home");
        var custom = Path.Combine(root, "another-agent");
        var roots = ClientSkills.SkillRoots(root, code, custom).ToArray();
        Require(roots.Contains(Path.Combine(root, ".codex", "skills")) && roots.Contains(Path.Combine(code, "skills"))
            && roots.Contains(custom), "default, CODEX_HOME and custom skills paths");
        var templates = new[] { ClientSkills.Manager, ClientSkills.Library };
        Require(ClientSkills.Sync(roots, templates).Length == 0 && !Directory.Exists(custom),
            "first run without installed skills creates nothing");
        foreach (var skill in templates)
        {
            Require(ClientSkills.Published(skill, skill.Sha256),
                $"include {skill.Name} digest {skill.Sha256} in SkillReleases.json for future upgrades");
            var directory = Directory.CreateDirectory(Path.Combine(custom, skill.Name)).FullName;
            var path = Path.Combine(directory, "SKILL.md");
            var companion = Path.Combine(directory, "agents", "openai.yaml");
            Directory.CreateDirectory(Path.GetDirectoryName(companion)!);
            File.WriteAllText(companion, "local policy");
            File.WriteAllText(path, skill.Content.ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(true));
            var next = skill with { Content = skill.Content + "\nUpdated", Sha256 = ClientSkills.Digest(skill.Content + "\nUpdated") };
            string State(ClientSkills.Template target) => ClientSkills.Sync([custom, custom], [target]).Single().State;
            Require(State(skill) == "current", skill.Name + " accepts BOM and CRLF");
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try { Require(State(next) == "skipped" && File.ReadAllText(path).TrimEnd() == skill.Content.ReplaceLineEndings("\r\n"),
                "read-only copy skipped without changing text"); }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Require(State(next) == "skipped", "busy copy is left alone");
            Require(State(next) == "updated" && File.ReadAllText(path).TrimEnd() == next.Content,
                "replace recognized template atomically");
            var stamp = File.GetLastWriteTimeUtc(path);
            Require(State(next) == "current" && State(skill) == "custom" && stamp == File.GetLastWriteTimeUtc(path),
                "repeat sync is a no-op and older executable cannot downgrade unknown content");
            const string local = "\n\n我的自定义规则";
            File.WriteAllText(path, skill.Content + local);
            Require(State(next) == "custom" && File.ReadAllText(path) == skill.Content + local &&
                File.ReadAllText(companion) == "local policy" && !Directory.EnumerateFiles(directory, "*.tmp").Any(),
                "custom skill and other files remain intact");
            if (historical == null) continue;
            foreach (var file in Directory.GetFiles(Path.Combine(historical, skill.Name), "*.md"))
            {
                var old = File.ReadAllText(file);
                File.WriteAllText(path, old.ReplaceLineEndings("\r\n"), new UTF8Encoding(true));
                Require(State(skill) == "updated" && File.ReadAllText(path).TrimEnd() == skill.Content &&
                    State(skill) == "current", skill.Name + " upgrade from " + Path.GetFileName(file));
            }
        }
    }
}
