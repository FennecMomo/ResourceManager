using System.IO;
using System.Text.Json;
using ResourceManager.App;
using ResourceManager.Core;
using static ResourceManager.App.ResourceManagerMcpTools;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ResourceManager.Server;

internal static partial class Program
{
    private static async Task CheckFeedbackMcp(MainWindow window, MainWindow.ServerTabRow row, NodeStore store, string source)
    {
        await using var bridge = new TestBridge(window);
        var server = row.Binding.Id;
        var root = Path.GetDirectoryName(source)!;
        var service = new ServerStore(Path.Combine(root, "personal-feedback"), "回环反馈");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var owner = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers[FeedbackRules.ClientIdHeader] != owner) { context.Response.StatusCode = 403; return; }
            await next(context);
        });
        app.MapPost("/api/v1/issues", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var metadata = JsonSerializer.Deserialize<FeedbackSubmission>(form["metadata"][0]!, LocalAiBridge.Json)!;
            var staged = new List<StagedServerAttachment>();
            foreach (var file in form.Files)
            {
                var id = Guid.NewGuid().ToString("N");
                var path = Path.Combine(service.TemporaryDirectory, id);
                await using (var stream = File.Create(path)) await file.CopyToAsync(stream);
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                staged.Add(new(id, file.FileName, path, file.Length, hash, false));
            }
            return service.SaveIssue(new(owner, metadata.UserName), metadata, staged);
        });
        app.MapGet("/api/v1/issues/{id}", (string id) =>
        {
            var saved = service.GetIssueBySubmission(owner, id)!;
            return new FeedbackStatusSnapshot(id, saved.Id, saved.Status, saved.UpdatedUtc);
        });
        app.MapPost("/api/v1/issues/{id}/close", (string id) => service.CloseBySubmitter(new(owner, "测试"), id));
        await app.StartAsync();
        var target = new FeedbackServerBinding(service.ServerId, "回环反馈", app.Urls.Single(), owner);
        typeof(MainWindow).GetField("feedbackServerBinding", Private)!.SetValue(window, target);
        typeof(MainWindow).GetMethod("RefreshFeedbackTargets", Private)!.Invoke(window, [true]);
        var targets = await ListFeedbackTargets();
        Require(McpId(targets, "serverIdentity") == service.ServerId && !targets.Contains(owner) && !targets.Contains("accessToken"),
            "client target without IDs used for authorization");
        Require(McpId(await SelectFeedbackTarget("Github"), "selected") == "Github", "choose target without submitting");
        var current = McpId(await GetFeedbackDraft(), "draftVersion");
        var draft = await SaveFeedbackDraft(current, "Problem", "标题", "详细内容", [source]);
        var version = McpId(draft, "draftVersion");
        await RejectMcp(SubmitFeedback("Github", version), "登录");
        await SelectFeedbackTarget("LanServer");
        await RejectMcp(SaveFeedbackDraft(current, title: "错误覆盖"), "草稿已更改");
        await RejectMcp(SaveFeedbackDraft(version, addAttachmentPaths: ["relative.txt"]), "绝对路径");
        await RejectMcp(SubmitFeedback("LanServer", version, other), "服务端已更改");
        Require(!service.GetIssues().Any() && new FeedbackStore(store.DataDirectory).GetDraft().Title == "标题",
            "no accidental submission, draft persisted");
        var attachmentId = ReadMcp(draft).GetProperty("attachments")[0].GetProperty("id").GetString()!;
        await RejectMcp(SaveFeedbackDraft(version, removeAttachmentIds: ["invalid"]), "附件");
        var stripped = await SaveFeedbackDraft(version, removeAttachmentIds: [attachmentId]);
        Require(File.Exists(source) && window.FeedbackAttachments.Count == 0, "remove draft attachment only");
        var ready = await SaveFeedbackDraft(McpId(stripped, "draftVersion"), addAttachmentPaths: [source]);
        var sent = await SubmitFeedback("LanServer", McpId(ready, "draftVersion"), service.ServerId);
        var submission = McpId(sent, "submissionId");
        var issue = service.GetIssues().Single();
        Require(issue.SubmissionId == submission && issue.ClientId == owner && issue.Title == "标题" &&
            issue.Attachments.Single().Size == new FileInfo(source).Length && File.Exists(source) &&
            McpId(await GetFeedbackDraft(), "title") == "", "real multipart upload and preserved original");
        Require(McpId(await GetFeedback(submission), "body") == "详细内容" &&
            ReadMcp(await ListFeedback()).GetProperty("total").GetInt32() == 1, "personal record history");
        await RejectMcp(DeleteFeedbackHistory(submission), "暂不能");
        await RejectMcp(CloseFeedback(other), "feedback_not_found");
        service.SetStatus(issue.Id, LocalIssueStatus.Accepted);
        Require(McpId(await RefreshFeedback(submission), "status") == "Accepted", "refresh from owner status endpoint");
        await CloseFeedback(submission);
        await RejectMcp(CloseFeedback(submission), "暂不能");
        await DeleteFeedbackHistory(submission);
        Require(service.GetIssues().Single().Status == LocalIssueStatus.UserClosed &&
            ReadMcp(await ListFeedback()).GetProperty("total").GetInt32() == 0, "local removal preserves closed server record");
        await app.StopAsync();
    }
}
