using System.IO;
using System.Net;
using ResourceManager.App;
using ResourceManager.Core;

internal static partial class Program
{
    private static async Task CheckSkillStorage(string root, NodeStore store, WorkspaceClient client,
        MainWindow.ServerTabRow row, WorkspaceClient reader, ServerBinding binding, WorkspaceSession session)
    {
        var server = row.Binding;
        Require((await client.InspectAsync(row.Address)).Features!.Contains(LibrarySkill.Feature), "server advertises native Skill support");
        var folder = Directory.CreateDirectory(Path.Combine(root, "example-skill")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(folder, "scripts")).FullName;
        File.WriteAllText(Path.Combine(nested, "SKILL.md"), "nested file");
        var entry = Path.Combine(folder, "SKILL.md");
        File.WriteAllText(entry, "");
        Require(!LibrarySkill.IsSource(folder), "an empty entry point is insufficient");
        File.Delete(entry);
        Task<LibraryItem> Publish(string category, string source, LibraryItem? previous = null) =>
            client.PublishLibraryAsync(server, () => row.Session, previous, "独立技能", category, "说明", source, null, default);

        try { await Publish("Skill", folder); throw new Exception("accepted a nested skill as root"); }
        catch (ArgumentException ex) when (ex.Message.Contains("SKILL.md"))
        { Require(store.GetUploads().Count == 0, "invalid package rejected before starting an upload"); }

        async Task Reject(Func<Task> operation, string label)
        {
            try { await operation(); throw new Exception("expected rejection: " + label); }
            catch (WorkspaceException ex) when (ex.Code == HttpStatusCode.BadRequest) { Require(true, label); }
        }
        var uploads = new WorkspaceUploadManager(store, client);
        var raw = uploads.Create(server, folder, GroupAccess.Private, []);
        await uploads.RunAsync(raw.Id, server, () => row.Session, null, default);
        await Reject(() => client.CommitLibraryAsync(server, row.Session!, new("", 0, raw.Id, "不合法", "其他", "",
            new("不合法", "Skill", "", 0)), default), "the effective category is validated even for a direct commit");
        var regular = await Publish("代码模块", folder);
        await Reject(() => client.EditLibraryAsync(server, row.Session!, regular.Id, new("错分", "Skill", "", regular.Revision),
            default), "an unrelated resource cannot be relabeled as Skill");

        File.WriteAllText(entry, "# Example");
        var first = await Publish("Skill", folder);
        await Reject(() => client.CommitLibraryAsync(server, row.Session!, new(first.Id, 1, raw.Id, first.Name, "其他", ""),
            default), "changing the request category cannot bypass version validation");
        Require(await client.DeleteStoredAsync(server, row.Session!, raw.Id, default), "failed commits never pin private storage");
        store.RemoveUpload(raw.Id);
        File.WriteAllText(entry, "# Example v2");
        var second = await Publish("Skill", folder, first);
        var saved = await reader.FetchLibraryAsync(binding, () => session, second.Versions[1], root, default);
        Require(second.Versions.Length == 2 && second.Category == "Skill" && File.ReadAllText(Path.Combine(saved, "SKILL.md")) == "# Example"
            && File.Exists(Path.Combine(saved, "scripts", "SKILL.md")), "other device retrieves the original tree after a new Skill version");
        var single = await Publish("其他", entry);
        var updated = await client.EditLibraryAsync(server, row.Session!, single.Id, new("单文件", "Skill", "", single.Revision), default);
        Require(updated.Category == "Skill" && updated.Versions.Single().Kind == ResourceKind.File
            && (await reader.LibraryAsync(binding, session, default)).Single(i => i.Id == regular.Id).Category == "代码模块",
            "standalone SKILL.md can be reclassified, existing code modules are unchanged");
    }
}
