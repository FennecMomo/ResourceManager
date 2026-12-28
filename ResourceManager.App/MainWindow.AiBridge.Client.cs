using System.IO;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private bool backgroundUpdate;

    internal sealed record UpdateApproval(Version Version, string Sha256, string? TrustedDeviceId)
    {
        public (LocalUpdateCandidate? Local, AppUpdate? Github) Select(LocalUpdateCandidate[] sources, AppUpdate? github, Version latest)
        {
            var official = github?.Version == Version ? github : null;
            if (official != null && !Sha256.Equals(official.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("版本对应的官方校验值不匹配，请重新核对。");
            var local = sources.FirstOrDefault(item => item.Version == Version &&
                Sha256.Equals(item.Package.Sha256, StringComparison.OrdinalIgnoreCase) &&
                (official != null || item.Peer.DeviceId == TrustedDeviceId));
            if (official == null && (Version != latest || local == null))
                throw new InvalidOperationException("未找到已确认的更新来源，请核对版本、校验值和受信任设备。");
            return (local, official);
        }
    }

    private static UpdateApproval ReadUpdateApproval(JsonElement args)
    {
        var version = UpdateClient.ParseVersion(Required(args, "version", 32));
        var hash = Required(args, "sha256", 64);
        if (version <= UpdateClient.ParseVersion(AppVersion) || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("需要高于当前版本的版本号和完整的 SHA-256。");
        return new(version, hash, Optional(args, "trustedDeviceId", 100));
    }

    private async Task<AiBridgeResponse> ClientActionAsync(string command, JsonElement args, CancellationToken token)
    {
        switch (command)
        {
            case "get_skill":
            {
                var skill = Required(args, "name", 32) switch
                {
                    "resource-manager" => ClientSkills.Manager,
                    "resource-library" => ClientSkills.Library,
                    _ => throw new ArgumentException("name 仅支持 resource-manager 或 resource-library。")
                };
                return new(true, Data: new { version = AppVersion, skill.Name, skill.Content, skill.Sha256,
                    lastSync = ClientSkills.LastSync(skill.Name).ToArray() });
            }
            case "get_capabilities":
            {
                var query = Optional(args, "query", 100) ?? "";
                var tools = HelpWindow.ClientTools;
                var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var matches = tools.Where(t => terms.All(t.Matches))
                    .OrderByDescending(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                        t.Name.Equals("resource_manager_" + query, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(t => terms.Any(term => t.Description.StartsWith(term, StringComparison.OrdinalIgnoreCase)))
                    .ThenByDescending(t => terms.Count(term => t.Description.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    .ToArray();
                return new(true, Data: new
                {
                    version = AppVersion, clientOnly = true, serverAdmin = false,
                    toolCount = tools.Count, total = matches.Length, tools = matches,
                    note = "当前用户的客户端操作。请用 list_servers 核对在线状态和服务端能力，资源权限请查 library_get。"
                });
            }
            case "get_help":
            case "get_help_image":
            {
                var chapters = HelpWindow.CreateChapters();
                var key = Optional(args, "chapter", 80);
                if (key == null && command == "get_help")
                    return new(true, Data: new { chapters = chapters.Select(c => new { c.Number, c.Title, c.Subtitle }).ToArray() });
                var chapter = chapters.FirstOrDefault(c => c.Number == key || c.Title == key);
                if (chapter == null) return new(false, "help_chapter_not_found");
                if (command == "get_help")
                    return new(true, Data: new { chapter.Number, chapter.Title, chapter.Intro, chapter.Tip, chapter.AiSetupPrompt,
                        steps = chapter.Steps.Select(s => new { s.Number, s.Title, s.Description }).ToArray() });
                var number = Required(args, "step", 10);
                var step = chapter.Steps.FirstOrDefault(s => s.Number == number);
                if (step == null) return new(false, "help_step_not_found");
                var image = System.Windows.Application.GetResourceStream(new Uri(step.Screenshot, UriKind.Relative));
                if (image == null) return new(false, "help_image_not_found");
                using var input = image.Stream;
                using var buffer = new MemoryStream();
                await input.CopyToAsync(buffer, token);
                return new(true, Data: new { bytes = buffer.ToArray() });
            }
            case "get_release_history":
            {
                var results = ReleaseHistory.SearchEntries(Optional(args, "query", 200) ?? "");
                return new(true, Data: new { version = AppVersion, total = results.Length,
                    entries = results.Skip(Offset(args)).Take(Limit(args, 20)).ToArray() });
            }
            case "prepare_update":
            {
                if (checkingUpdate || stagedUpdate != null) return new(false, "请先查看已有更新任务的状态。");
                var approval = ReadUpdateApproval(args);
                if (!IsPackaged) return new(false, "请使用打包后的客户端。");
                _ = CheckForUpdatesAsync(manual: false, downloadUpdate: true, approval);
                return new(true, Data: new { requested = true, version = approval.Version.ToString(), approval.Sha256,
                    note = "已开始重新核对来源。请通过 get_update_status 核对下载、校验和待安装状态。" });
            }
            case "install_update":
            case "exit_client":
            {
                if (AgentExitBlocker() is { } blocker) return new(false, blocker);
                var install = command == "install_update";
                if (!install && stagedUpdate != null) return new(false, "已有待安装的更新，请核对后使用 install_update。");
                var restart = install && RequiredBool(args, "restart");
                if (install)
                {
                    var approval = ReadUpdateApproval(args);
                    if (stagedUpdate is not { } staged || staged.Version != approval.Version.ToString() ||
                        !staged.Sha256.Equals(approval.Sha256, StringComparison.OrdinalIgnoreCase))
                        return new(false, "没有匹配的已校验更新。");
                    ValidateServerUpdateFile(staged.PackagePath, approval.Version);
                }
                agentExitPending = true;
                return new(true, Data: new { requested = true, install, restart, version = stagedUpdate?.Version })
                {
                    AfterResponse = () => Dispatcher.BeginInvoke(async () =>
                    {
                        try
                        {
                            restartAfterUpdate = restart;
                            backgroundUpdate = install;
                            await FinishExitAsync();
                        }
                        catch (Exception ex) { AppLog.Write("客户端退出失败", ex); }
                        finally { agentExitPending = false; }
                    })
                };
            }
            default:
                return new(false, "unsupported_command");
        }
    }
}
