using System.IO;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;
using System.Security.Cryptography;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

internal static partial class Program
{
    private static async Task CheckClientMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string source)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var tools = typeof(ResourceManagerMcpTools).GetMethods()
            .SelectMany(m => m.GetCustomAttributes(typeof(McpServerToolAttribute), false))
            .Cast<McpServerToolAttribute>().Select(t => t.Name).Order().ToArray();
        var catalog = ReadMcp(await GetCapabilities());
        Require(tools.SequenceEqual(catalog.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order()) &&
            tools.Distinct().Count() == tools.Length && tools.All(t => !t!.StartsWith("resource_manager_admin_")) &&
            !catalog.GetProperty("serverAdmin").GetBoolean(), "all client tools unique and in capability list, no admin tools");
        Require(ReadMcp(await GetCapabilities("library_delete")).GetProperty("total").GetInt32() >= 2 &&
            ReadMcp(await GetCapabilities("回收站")).GetProperty("total").GetInt32() > 0, "English and Chinese ability lookup");
        var version = catalog.GetProperty("version").GetString()!;
        Require(ReadMcp(await GetReleaseHistory("v" + version)).GetProperty("total").GetInt32() == 1 &&
            ReadMcp(await GetReleaseHistory(limit: 2, offset: 1)).GetProperty("entries").GetArrayLength() == 2, "release version and pagination");
        Require(ReadMcp(await GetHelp()).GetProperty("chapters").GetArrayLength() >= 9 &&
            McpId(await GetHelp("MCP 与 AI"), "aiSetupPrompt").Contains("--mcp"), "help index and copy-to-AI instructions");
        Require((await GetHelpImage("01", "01")).Content.Single() is ImageContentBlock image && image.DecodedData.Length > 20,
            "built-in help screenshot as image");
        await RejectMcp(GetHelp("unknown"), "help_chapter_not_found");
        await RejectMcp(GetHelpImage("01", "../../01"), "help_step_not_found");
        var hash = new string('A', 64);
        var target = new Version(99, 0, 0);
        var sourceUri = new Uri("https://example.invalid/");
        var official = new AppUpdate(target, 42, hash, sourceUri, sourceUri);
        var package = new SharedUpdatePackage("fixture", target.ToString(), 42, hash, DateTimeOffset.Now);
        var candidate = new LocalUpdateCandidate(new("trusted", "127.0.0.1", 1, "测试", null, null), package, target);
        var approval = new MainWindow.UpdateApproval(target, hash, null);
        Require(approval.Select([candidate], official, target).Local == candidate &&
            approval.Select([], official, target).Github == official, "official digest permits identical local bytes or official fallback");
        static bool Blocked(Action action)
        {
            try { action(); return false; }
            catch (InvalidOperationException) { return true; }
        }
        Require(Blocked(() => approval.Select([candidate], null, target)) &&
            Blocked(() => (approval with { TrustedDeviceId = "different" }).Select([candidate], null, target)) &&
            Blocked(() => (approval with { TrustedDeviceId = "trusted" }).Select([candidate], official with { Sha256 = new string('B', 64) }, target)) &&
            (approval with { TrustedDeviceId = "trusted" }).Select([candidate], null, target).Local == candidate,
            "unconfirmed LAN requires exact trusted peer, official conflict rejected");
        var original = File.ReadAllBytes(source);
        var actual = Convert.ToHexString(SHA256.HashData(original));
        await ClientUpdate.ValidatePackageAsync(new MemoryStream(original), actual);
        try { await ClientUpdate.ValidatePackageAsync(new MemoryStream([0,1]), actual); throw new Exception("tampered package accepted"); }
        catch (InvalidDataException) { Require(true, "changed bytes rejected before worker launch"); }
        await RejectMcp(PrepareUpdate(version, hash), "高于当前版本");
        await RejectMcp(PrepareUpdate("99.0.0", "bad"), "SHA-256");
        await RejectMcp(PrepareUpdate("99.0.0", hash), "打包后");
        await RejectMcp(InstallUpdate("99.0.0", hash, true), "没有匹配");
        var editor = (System.Windows.Controls.TextBox)window.FindName("NicknameBox");
        var name = editor.Text;
        editor.Text = "编辑中";
        await RejectMcp(ExitClient(), "unsaved_settings");
        editor.Text = name;
        Require(!window.IsVisible && !ReadMcp(await GetUpdateStatus()).GetProperty("checkingUpdate").GetBoolean(), "no download, exit or UI side effect");
    }
}
