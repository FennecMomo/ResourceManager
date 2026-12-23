using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ResourceManager.Core;

namespace ResourceManager.App;

public partial class MainWindow
{
    private FeedbackDraft CurrentFeedbackDraft() => new(
        FeedbackCategoryBox.SelectedIndex < 0 ? FeedbackCategory.Problem : (FeedbackCategory)FeedbackCategoryBox.SelectedIndex,
        FeedbackTitleBox.Text, FeedbackBodyBox.Text, FeedbackAttachments.Select(a => a.Attachment).ToArray(), DateTimeOffset.UtcNow);

    private static string FeedbackDraftVersion(FeedbackDraft draft) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { draft.Category, draft.Title, draft.Body, draft.Attachments })));

    private static object DraftInfo(FeedbackDraft draft) => new
    {
        draftVersion = FeedbackDraftVersion(draft), draft.Category, draft.Title, draft.Body,
        attachments = draft.Attachments.Select(a => new { id = Path.GetFileName(a.StagedPath), a.FileName, a.Size }).ToArray()
    };

    private object FeedbackDestinationInfo() => new
    {
        selected = (FeedbackTargetBox.SelectedItem as FeedbackTargetOption)?.Kind,
        targets = FeedbackTargets.ToArray(), serverIdentity = feedbackServerBinding?.ServerId,
        address = feedbackServerBinding?.BaseUrl, githubLogin = feedbackGitHubLogin,
        githubConfigured = !string.IsNullOrWhiteSpace(GitHubClientId), githubLoginPending,
        signedIn = feedbackGitHubSession != null, feedbackBusy, feedbackRefreshBusy,
        nextSubmitUtc = lastFeedbackSubmitUtc.AddMinutes(1), environment = EnvironmentSummary()
    };

    private FeedbackTargetOption FeedbackDestination(JsonElement args)
    {
        var target = Required(args, "target", 25);
        return FeedbackTargets.FirstOrDefault(t => t.Kind.ToString().Equals(target, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("未绑定此反馈目标，请先核对当前反馈目标。");
    }

    private static object PersonalFeedbackInfo(FeedbackHistoryItem item, bool details)
    {
        var row = new FeedbackHistoryRow(item);
        return new
        {
            submissionId = item.ClientSubmissionId, item.TargetKind, item.TargetName, item.Category, item.Title,
            body = details ? item.Body : null, item.AttachmentNames, item.RemoteIssueId, item.RemoteUrl,
            item.Status, item.CreatedUtc, item.UpdatedUtc, item.Error, row.CanClose, row.CanDelete
        };
    }

    private async Task<AiBridgeResponse> FeedbackActionAsync(string command, JsonElement args, CancellationToken token)
    {
        switch (command)
        {
            case "list_feedback_targets": return new(true, Data: FeedbackDestinationInfo());
            case "get_feedback_draft": return new(true, Data: DraftInfo(CurrentFeedbackDraft()));
            case "list_feedback":
            {
                var history = feedbackStore.GetHistory();
                return new(true, Data: new { total = history.Count, feedback = history.Skip(Offset(args)).Take(Limit(args, 50))
                    .Select(item => PersonalFeedbackInfo(item, false)).ToArray() });
            }
            case "get_feedback":
                return feedbackStore.GetHistory(Required(args, "submissionId", 100)) is { } item
                    ? new(true, Data: PersonalFeedbackInfo(item, true)) : new(false, "feedback_not_found");
        }
        if (feedbackBusy || feedbackRefreshBusy) return new(false, "feedback_busy");
        switch (command)
        {
            case "refresh_feedback_targets":
                await RefreshFeedbackServerAsync();
                return new(true, Data: FeedbackDestinationInfo());
            case "select_feedback_target":
                FeedbackTargetBox.SelectedItem = FeedbackDestination(args);
                return new(true, Data: FeedbackDestinationInfo());
            case "start_feedback_github_login":
                var flow = await StartFeedbackLoginAsync(fromAgent: true);
                return new(true, Data: new { flow.VerificationUri, flow.ExpiresIn, action = "请本人查看客户端反馈页的设备码，在 GitHub 完成授权。" });
            case "logout_feedback_github":
                if (githubLoginPending) return new(false, "github_login_pending");
                LogoutFeedbackAccount();
                return new(true, Data: FeedbackDestinationInfo());
            case "save_feedback_draft":
            case "submit_feedback":
            {
                var draft = CurrentFeedbackDraft();
                if (Required(args, "draftVersion", 100) != FeedbackDraftVersion(draft))
                    return new(false, "反馈草稿已更改，请重新读取后再操作。");
                if (command == "save_feedback_draft")
                    return new(true, Data: DraftInfo(EditFeedbackDraft(args, draft)));
                var target = FeedbackDestination(args);
                if (target.Kind == FeedbackTargetKind.LanServer && Required(args, "serverIdentity", 100) != feedbackServerBinding?.ServerId)
                    return new(false, "反馈服务端已更改，请先核对目标。");
                if (target.Kind == FeedbackTargetKind.Github && feedbackGitHubSession == null)
                    return new(false, "请先登录 GitHub。");
                var history = await SubmitFeedbackDraftAsync(target, fromAgent: true);
                return new(true, Data: PersonalFeedbackInfo(history, true));
            }
            case "refresh_feedback":
            {
                var id = Optional(args, "submissionId", 100);
                if (id != null && feedbackStore.GetHistory(id) == null) return new(false, "feedback_not_found");
                await RefreshFeedbackRecordsAsync(id);
                if (id != null) return new(true, Data: PersonalFeedbackInfo(feedbackStore.GetHistory(id)!, true));
                var history = feedbackStore.GetHistory();
                return new(true, Data: new { total = history.Count, errors = history.Count(i => i.Error != null) });
            }
            case "close_feedback":
            case "delete_feedback_history":
            {
                var id = Required(args, "submissionId", 100);
                if (feedbackStore.GetHistory(id) is not { } item) return new(false, "feedback_not_found");
                var row = new FeedbackHistoryRow(item);
                if (command == "delete_feedback_history")
                {
                    if (!row.CanDelete) return new(false, "该反馈暂不能移除本机记录。");
                    feedbackStore.DeleteHistory(id);
                    RefreshFeedbackHistoryView();
                    return new(true, Data: new { submissionId = id, removedLocally = true });
                }
                if (!row.CanClose) return new(false, "该反馈暂不能关闭。");
                feedbackBusy = true;
                try { await CloseFeedbackRecordAsync(item); }
                finally { feedbackBusy = false; UpdateFeedbackTargetStatus(); }
                return new(true, Data: PersonalFeedbackInfo(feedbackStore.GetHistory(id)!, true));
            }
            default: return new(false, "unsupported_command");
        }
    }

    private FeedbackDraft EditFeedbackDraft(JsonElement args, FeedbackDraft current)
    {
        var category = current.Category;
        if (Optional(args, "category", 40) is { } requested &&
            (!Enum.TryParse(requested, true, out category) || !Enum.IsDefined(category)))
            throw new ArgumentException("反馈类别无效。");
        var title = Optional(args, "title", 120) ?? current.Title;
        var body = Optional(args, "body", 10000) ?? current.Body;
        var remove = StringArray(args, "removeAttachmentIds", 100);
        var removed = current.Attachments.Where(a => remove.Contains(Path.GetFileName(a.StagedPath))).ToArray();
        if (removed.Length != remove.Length) throw new ArgumentException("找不到指定草稿附件。");
        var retained = current.Attachments.Except(removed).ToList();
        var files = new List<FileInfo>();
        if (args.TryGetProperty("addAttachmentPaths", out var paths) && paths.ValueKind != JsonValueKind.Null)
        {
            if (paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() > FeedbackRules.MaxAttachments)
                throw new ArgumentException("最多只能添加 10 个附件。");
            foreach (var path in paths.EnumerateArray())
            {
                if (path.ValueKind != JsonValueKind.String || path.GetString() is not { } file || !Path.IsPathFullyQualified(file))
                    throw new ArgumentException("附件需传本机文件的绝对路径。");
                files.Add(new FileInfo(file));
            }
        }
        FeedbackRules.ValidateAttachments(retained.Select(a => (a.FileName, a.Size)).Concat(files.Select(f => (f.Name, f.Length))));
        var staged = new List<string>();
        FeedbackDraft updated;
        try
        {
            if (files.Count > 0) StorageLocation.EnsureSpace(feedbackStore.DraftDirectory, files.Sum(f => f.Length));
            foreach (var file in files)
            {
                var path = Path.Combine(feedbackStore.DraftDirectory, Guid.NewGuid().ToString("N") + file.Extension.ToLowerInvariant());
                File.Copy(file.FullName, path);
                staged.Add(path);
                if (new FileInfo(path).Length != file.Length) throw new IOException("附件在复制时发生变化。");
                retained.Add(new(file.Name, path, file.Length));
            }
            updated = new(category, title, body, retained, DateTimeOffset.UtcNow);
            feedbackStore.SaveDraft(updated);
        }
        catch
        {
            foreach (var path in staged) TryDeleteDraftAttachment(path);
            throw;
        }
        feedbackDraftTimer.Stop();
        feedbackInitialized = false;
        try
        {
            FeedbackCategoryBox.SelectedIndex = (int)updated.Category;
            FeedbackTitleBox.Text = updated.Title;
            FeedbackBodyBox.Text = updated.Body;
            FeedbackAttachments.Clear();
            foreach (var attachment in retained) FeedbackAttachments.Add(new(attachment));
            UpdateFeedbackTargetStatus();
        }
        finally { feedbackInitialized = true; }
        foreach (var old in removed) TryDeleteDraftAttachment(old.StagedPath);
        return CurrentFeedbackDraft();
    }

    private void TryDeleteDraftAttachment(string path)
    {
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(path))?.Equals(feedbackStore.DraftDirectory, StringComparison.OrdinalIgnoreCase) == true &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) File.Delete(path);
        }
        catch (IOException ex) { AppLog.Write("清理草稿附件失败", ex); }
        catch (UnauthorizedAccessException ex) { AppLog.Write("清理草稿附件失败", ex); }
    }
}
