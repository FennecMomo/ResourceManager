using System.IO;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    // The local receiver can inspect its approval scope. The remote sender still receives only AiSearchView.
    private object LocalAiRequestInfo(AiSearchSession session) => new
    {
        session.Id, session.DeviceId, nickname = store.GetPeer(session.DeviceId)?.Nickname,
        session.State, session.Question, session.CreatedUtc, session.ExpiresUtc, session.ScopeId, session.Directory,
        session.Answer, files = session.Files ?? [], session.Turns, session.Error
    };

    private Task<AiBridgeResponse> DelegationActionAsync(string command, JsonElement args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        object result;
        switch (command)
        {
            case "get_ai_settings":
            {
                var executable = store.GetAiCodexExecutable();
                result = new { executable, configured = File.Exists(executable), scopes = store.GetAiSearchScopes() };
                break;
            }
            case "set_ai_cli":
            {
                var executable = Required(args, "executable", 2048);
                if (!Path.IsPathFullyQualified(executable) || new Uri(Path.GetFullPath(executable)).IsUnc ||
                    !Path.GetFileName(executable).Equals("codex.exe", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("请选择已安装的本机 codex.exe 绝对路径。");
                store.SetAiCodexExecutable(executable);
                aiRequestWindow?.Refresh();
                result = new { executable = store.GetAiCodexExecutable(), configured = true };
                break;
            }
            case "save_ai_scope":
            {
                var deviceId = Required(args, "deviceId", 100);
                var path = Required(args, "directory", 2048);
                if (!Path.IsPathFullyQualified(path) || new Uri(Path.GetFullPath(path)).IsUnc)
                    throw new ArgumentException("请选择本机目录的绝对路径。");
                result = store.SaveAiSearchScope(deviceId, path, RequiredBool(args, "autoApprove"));
                aiRequestWindow?.Refresh();
                break;
            }
            case "remove_ai_scope":
            {
                var deviceId = Required(args, "deviceId", 100);
                var scopeId = Required(args, "scopeId", 100);
                if (!store.GetAiSearchScopes().Any(s => s.DeviceId == deviceId && s.Id == scopeId))
                    throw new ArgumentException("未找到该设备的目录授权。");
                aiRequests.RemoveScope(scopeId);
                result = new { deviceId, scopeId, removed = true };
                break;
            }
            case "approve_incoming_ai_request":
            case "cancel_incoming_ai_request":
            {
                var deviceId = Required(args, "deviceId", 100);
                var requestId = Required(args, "requestId", 100);
                var incoming = aiRequests.ListLocal().FirstOrDefault(r => r.Id == requestId && r.DeviceId == deviceId)
                    ?? throw new ArgumentException("未找到来自该设备的本机请求。");
                if (command == "approve_incoming_ai_request")
                    aiRequests.Approve(incoming.Id, Required(args, "scopeId", 100));
                else if (incoming.State is "AwaitingApproval" or "Running" or "Sending" or "Ready")
                    aiRequests.Cancel(incoming.Id, incoming.State == "AwaitingApproval");
                else throw new InvalidOperationException("请求已结束。");
                result = LocalAiRequestInfo(aiRequests.ListLocal().Single(r => r.Id == requestId));
                break;
            }
            default: throw new ArgumentException("unsupported_command");
        }
        return Task.FromResult(new AiBridgeResponse(true, Data: result));
    }
}
