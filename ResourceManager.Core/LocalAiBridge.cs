using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace ResourceManager.Core;

public sealed record AiBridgeRequest(int Protocol, string Command, int ProcessId, JsonElement Arguments);
public sealed record AiBridgeResponse(bool Success, string? Error = null, object? Data = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public Action? AfterResponse { get; init; }
}

/// <summary>Current-user-only endpoint for the separately launched MCP stdio process.</summary>
public sealed class LocalAiBridge : IDisposable, IAsyncDisposable
{
    public static string PipeName(int processId) => $"FennecMomo.ResourceManager.Ai.v1.{processId}";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static TimeSpan CommandTimeout(string command) =>
        command is "project_clone" or "project_attach" or "project_fetch" or "project_pull" or "project_push" or "project_commit"
            ? TimeSpan.FromMinutes(60) :
        command is "library_fetch" or "library_publish" or "library_commit" ? TimeSpan.FromMinutes(30) :
        command is "deploy_website" or "replace_website_package" ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(2);
    public const int MaxRequestCharacters = 32768;
    private static readonly HashSet<string> Commands =
    [
        "library_search", "library_fetch", "library_get", "library_get_cover", "library_list_folders", "library_check_updates",
        "library_publish", "library_commit", "library_edit", "library_create_folder", "library_move",
        "library_reference", "library_unreference", "library_set_editor",
        "library_rename_folder", "library_delete_folder", "library_delete", "library_list_trash",
        "library_restore", "library_purge", "library_ignore_update",
        "project_list", "project_create", "project_organize", "project_request_access", "project_set_member",
        "project_archive", "project_attach", "project_clone", "project_unlink",
        "project_status", "project_commit", "project_fetch", "project_pull",
        "project_push", "project_history",
        "list_websites", "check_website", "publish_website", "deploy_website", "update_website",
        "replace_website_package", "remove_website",
        "library_set_visibility", "library_set_project_member", "library_propose_change",
        "library_list_requests", "library_review_requests",
        "list_personal_reminders", "save_personal_reminder", "respond_personal_reminder",
        "delete_personal_reminder", "list_memos", "save_memo", "delete_memo",
        "get_stored_permission", "set_device_note", "remove_device", "refresh_publications", "get_publication_permissions",
        "create_group", "rename_group", "move_group", "delete_group",
        "remove_download", "remove_upload", "mark_conversation_read", "clear_conversation",
        "cancel_message", "cancel_private_resource_operation", "clean_private_copies", "get_message_resource",
        "download_message_resource",
        "list_server_directory", "discover_servers", "add_server", "edit_server",
        "connect_server", "remove_server", "diagnose_server", "list_notices",
        "acknowledge_notice", "snooze_notice",
        "get_settings", "update_settings", "get_storage", "migrate_storage",
        "list_gateways", "save_gateway", "remove_gateway", "refresh_gateway",
        "cancel_gateway_refresh", "get_router", "remove_router_mapping",
        "list_feedback_targets", "refresh_feedback_targets", "select_feedback_target", "get_feedback_draft",
        "save_feedback_draft", "submit_feedback", "list_feedback", "get_feedback",
        "refresh_feedback", "close_feedback", "delete_feedback_history", "start_feedback_github_login",
        "logout_feedback_github",
        "get_ai_settings", "set_ai_cli", "save_ai_scope", "remove_ai_scope",
        "approve_incoming_ai_request", "cancel_incoming_ai_request",
        "get_message_image", "save_sent_image", "send_resource_reminder", "list_resource_reminders",
        "dismiss_resource_reminder", "mute_resource_reminders", "download_reminder_resource",
        "get_capabilities", "get_skill", "get_help", "get_help_image", "get_release_history",
        "prepare_update", "install_update", "exit_client",
        "status", "list_devices", "refresh_devices", "list_device_resources", "search_resources",
        "list_publications", "publish", "get_publication_operation", "list_conversations", "list_messages", "send_message", "send_resource_card",
        "list_servers", "list_server_resources", "list_downloads", "download_resource", "pause_download", "resume_download",
        "list_favorites", "add_favorite", "remove_favorite", "set_publication_note", "move_publication",
        "set_group_permission", "set_server_publication", "revoke_publication", "replace_publication_reference", "list_uploads",
        "upload_to_server", "pause_upload", "resume_upload", "set_stored_permission", "delete_stored_resource",
        "mute_conversation", "retry_message", "send_private_resource", "get_private_resource_operation",
        "check_updates", "get_update_status", "request_ai_search", "get_ai_request", "continue_ai_request",
        "send_ai_result", "cancel_ai_request", "list_ai_requests"
    ];
    public static bool SupportsCommand(string command) => Commands.Contains(command);
    private const int MaxClients = 4;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task listener;
    private bool disposed;

    public LocalAiBridge(Func<AiBridgeRequest, CancellationToken, Task<AiBridgeResponse>> handler,
        string? pipeName = null)
    {
        // A long file transfer must leave room for status, progress and pause requests.
        listener = Task.WhenAll(Enumerable.Range(0, MaxClients).Select(_ =>
            ListenAsync(pipeName ?? PipeName(Environment.ProcessId), handler, cancellation.Token)));
    }

    private static async Task ListenAsync(string name,
        Func<AiBridgeRequest, CancellationToken, Task<AiBridgeResponse>> handler, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, MaxClients,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                using var reader = new StreamReader(pipe, new UTF8Encoding(false, true), false, 1024, true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true);
                AiBridgeResponse response;
                try
                {
                    // Bound the input independently of the caller's advertised content length.
                    var text = new StringBuilder();
                    var buffer = new char[1];
                    while (true)
                    {
                        if (await reader.ReadAsync(buffer, deadline.Token).ConfigureAwait(false) == 0)
                            throw new InvalidDataException("incomplete_request");
                        if (buffer[0] == '\n') break;
                        if (text.Length >= MaxRequestCharacters) throw new InvalidDataException("request_too_large");
                        text.Append(buffer[0]);
                    }
                    var request = JsonSerializer.Deserialize<AiBridgeRequest>(text.ToString(), Json);
                    if (request != null) deadline.CancelAfter(CommandTimeout(request.Command));
                    response = request is null || request.Protocol != 1 || request.ProcessId != Environment.ProcessId
                        ? new(false, "invalid_protocol_or_process")
                        : !SupportsCommand(request.Command)
                            ? new(false, "unsupported_command")
                            : await handler(request, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException)
                {
                    response = new(false, "invalid_request");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    response = new(false, "handler_failed");
                }
                try
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json).AsMemory(), deadline.Token).ConfigureAwait(false);
                    await writer.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    // Once the client has accepted a restart it must not be stranded with a pending migration.
                    response.AfterResponse?.Invoke();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException) { if (!token.IsCancellationRequested) await Task.Delay(50, token).ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancellation.Cancel();
        _ = listener.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        try { await listener.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}

public sealed class LocalAiBridgeClient
{
    private readonly int? preferredProcessId;
    public LocalAiBridgeClient(int? preferredProcessId = null) => this.preferredProcessId = preferredProcessId;

    public async Task<JsonElement> CallAsync(string command, object? arguments = null, CancellationToken token = default)
    {
        var targets = preferredProcessId is int id ? [id]
            : Process.GetProcessesByName("ResourceManager").Select(process => process.Id)
                .Where(id => id != Environment.ProcessId).ToArray();
        if (targets.Length == 0)
            throw new InvalidOperationException("ResourceManager 客户端未运行。请先启动客户端。");
        if (targets.Length == 1)
        {
            try { return Data(await SendAsync(targets[0], command, arguments, LocalAiBridge.CommandTimeout(command), token)); }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                throw new InvalidOperationException("ResourceManager 客户端版本不支持 MCP，或本机通道暂不可用。", ex);
            }
        }
        async Task<int?> ProbeAsync(int target)
        {
            try
            {
                var status = await SendAsync(target, "status", null, TimeSpan.FromSeconds(3), token);
                return status.GetProperty("success").GetBoolean() ? target : null;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or
                OperationCanceledException && !token.IsCancellationRequested) { return null; }
        }
        var available = (await Task.WhenAll(targets.Select(ProbeAsync))).OfType<int>().ToArray();
        if (available.Length == 0) throw new InvalidOperationException("ResourceManager 客户端未运行或版本不支持 MCP。请先启动新版客户端。");
        if (available.Length != 1) throw new InvalidOperationException("检测到多个 ResourceManager 实例；请设置 RESOURCEMANAGER_CLIENT_PID 指定目标。");
        return Data(await SendAsync(available[0], command, arguments, LocalAiBridge.CommandTimeout(command), token));
    }

    private static JsonElement Data(JsonElement response)
    {
        if (!response.GetProperty("success").GetBoolean())
            throw new InvalidOperationException(response.TryGetProperty("error", out var error) ? error.GetString() : "operation_failed");
        return response.GetProperty("data").Clone();
    }

    private static async Task<JsonElement> SendAsync(int processId, string command, object? arguments,
        TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        await using var pipe = new NamedPipeClientStream(".", LocalAiBridge.PipeName(processId),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(2000, deadline.Token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true);
        var request = new { protocol = 1, command, processId, arguments };
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, LocalAiBridge.Json).AsMemory(), deadline.Token);
        await writer.FlushAsync(deadline.Token);
        var line = await reader.ReadLineAsync(deadline.Token) ?? throw new IOException("ResourceManager MCP 通道已断开。");
        return JsonDocument.Parse(line).RootElement.Clone();
    }
}
