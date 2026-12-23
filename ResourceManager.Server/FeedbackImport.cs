using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using ResourceManager.Core;

namespace ResourceManager.Server;

internal sealed record FeedbackImport(string SourceServerId, string TargetServerId, ServerLocalIssue[] Issues, bool Apply);
internal sealed record FeedbackImportResult(int Added, int Existing, int ToAdd, string? Backup);

internal static class FeedbackImportEndpoint
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static void MapFeedbackImport(this WebApplication app) =>
        app.MapPost("/admin/api/issues/import", (Delegate)Import);

    private static async Task<IResult> Import(HttpContext context, ServerStore store, ILogger<ServerStore> logger, CancellationToken token)
    {
        // The same admin port, network, Host and Origin checks as the rest of /admin apply before this handler.
        var request = context.Request;
        if (request.Headers["X-ResourceManager-Import"] != "1") return Results.StatusCode(403);
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        const int limit = 2 * 1024 * 1024;
        if (request.ContentLength > limit) return Results.StatusCode(413);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
        try
        {
            var batch = await request.ReadFromJsonAsync<FeedbackImport>(Json, token);
            if (batch == null) return Results.BadRequest("缺少历史反馈。");
            var result = store.ImportFeedback(batch, token);
            if (result.Added > 0)
                logger.LogInformation("导入历史反馈，来源 {Source}，新增 {Count}，备份 {Backup}",
                    batch.SourceServerId, result.Added, result.Backup);
            return Results.Ok(result);
        }
        catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
        catch (JsonException) { return Results.BadRequest("反馈资料格式不正确或缺少字段。"); }
        catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        catch (FeedbackImportConflict ex) { return Results.Conflict(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogError(ex, "历史反馈备份或写入失败");
            return Results.Problem("无法备份或写入历史反馈，请检查服务端日志。");
        }
    }
}

internal sealed class FeedbackImportConflict(string message) : Exception(message);

public sealed partial class ServerStore
{
    internal FeedbackImportResult ImportFeedback(FeedbackImport batch, CancellationToken token = default)
    {
        if (batch.TargetServerId != ServerId || !CanonicalId(batch.SourceServerId) || batch.SourceServerId == ServerId)
            throw new ArgumentException("请核对源服务器和目标服务器编号。");
        if (batch.Issues is not { Length: > 0 and <= 200 }) throw new ArgumentException("每批支持 1 至 200 条反馈。");
        var ids = new HashSet<string>();
        var submissions = new HashSet<(string, string)>();
        foreach (var item in batch.Issues)
        {
            if (item == null || !CanonicalId(item.Id) || !CanonicalId(item.ClientId) ||
                !Guid.TryParseExact(item.SubmissionId, "D", out var submission) || submission == Guid.Empty ||
                item.SubmissionId != submission.ToString("D"))
                throw new ArgumentException("反馈、客户端或提交编号无效。");
            if (!ids.Add(item.Id) || !submissions.Add((item.ClientId, item.SubmissionId)))
                throw new ArgumentException("同一批次存在重复反馈或提交编号。");
            if (item.Attachments is not { Count: 0 })
                throw new ArgumentException("此入口仅导入不带附件的反馈，请单独保留带附件记录。");
            if (!Enum.IsDefined(item.Status) || string.IsNullOrWhiteSpace(item.Nickname) || item.Nickname.Length > 80 ||
                item.CreatedUtc == default || item.UpdatedUtc < item.CreatedUtc ||
                (item.Status == LocalIssueStatus.Rejected
                    ? string.IsNullOrWhiteSpace(item.RejectionReason) || item.RejectionReason.Length > 1000
                    : item.RejectionReason != null))
                throw new ArgumentException("反馈状态、拒绝原因、昵称或时间无效。");
            FeedbackRules.ValidateSubmission(new(item.SubmissionId, item.Category, item.Title, item.Body, item.UserName,
                item.AppVersion, item.OsDescription, item.OsArchitecture, item.ProcessArchitecture, item.CreatedUtc));
        }

        lock (gate)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction(deferred: !batch.Apply);
            var insert = new List<ServerLocalIssue>();
            foreach (var item in batch.Issues)
            {
                token.ThrowIfCancellationRequested();
                using var command = Cmd(db, IssueSelect + " WHERE id=$id OR (client_id=$client AND submission_id=$submission)",
                    "$id", item.Id, "$client", item.ClientId, "$submission", item.SubmissionId);
                using var reader = command.ExecuteReader();
                if (!reader.Read()) { insert.Add(item); continue; }
                var saved = ReadIssue(reader);
                // Status may have changed on the destination since the first import. Never replace it.
                var original = saved with
                {
                    Attachments = item.Attachments, Status = item.Status,
                    RejectionReason = item.RejectionReason, UpdatedUtc = item.UpdatedUtc
                };
                if (reader.Read() || saved.Attachments.Count != 0 || original != item)
                    throw new FeedbackImportConflict($"反馈 {item.Id} 与已有记录冲突，已取消整批导入。");
            }
            var existing = batch.Issues.Length - insert.Count;
            if (!batch.Apply || insert.Count == 0) return new(0, existing, insert.Count, null);
            token.ThrowIfCancellationRequested();
            var backup = BackupFeedback();
            foreach (var item in insert)
            {
                token.ThrowIfCancellationRequested();
                InsertIssue(db, item);
            }
            transaction.Commit();
            return new(insert.Count, existing, 0, backup);
        }
    }

    private static bool CanonicalId(string value) => Guid.TryParseExact(value, "N", out var id)
        && id != Guid.Empty && value == id.ToString("N");

    private string BackupFeedback()
    {
        var directory = Path.Combine(DataDirectory, "backups");
        Directory.CreateDirectory(directory);
        var name = $"feedback-before-import-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db";
        // An independent read connection sees the last committed state, including the WAL.
        using var source = Open();
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, name), Pooling = false }.ToString());
        copy.Open();
        source.BackupDatabase(copy);
        using var check = Cmd(copy, "PRAGMA quick_check");
        if (check.ExecuteScalar() as string != "ok") throw new IOException("历史反馈备份校验失败。");
        return name;
    }
}
