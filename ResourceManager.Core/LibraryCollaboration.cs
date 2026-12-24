namespace ResourceManager.Core;

public sealed record LibraryReceipt(string JobId, string Storage);
public sealed record LibraryVisibility(int Revision, bool Hidden);
public sealed record LibraryProjectGrant(string Device, bool Allow);
public sealed record LibraryProposal(bool RequestEdit, string Message);
public sealed record LibraryDecision(string[] Ids, bool Approve);
public sealed record LibraryRequest(string Id, string ItemId, string ItemName, string Author, string Name,
    bool RequestEdit, string Message, DateTimeOffset Created, bool? Approved)
{
    public const string Feature = "library-collaboration-v1";
    public string Type => RequestEdit ? "申请修改权限" : "修改意见";
    public string State => Approved == null ? "待处理" : Approved.Value ? (RequestEdit ? "已授权" : "已采纳") : "已拒绝";
    public string Time => Created.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
}

public sealed partial class WorkspaceClient
{
    public Task<long> ReportLibraryDownloadAsync(ServerBinding b, WorkspaceSession s, string id, LibraryReceipt receipt, CancellationToken t) =>
        SendJsonAsync<long>(b, s, HttpMethod.Post, $"library/{Uri.EscapeDataString(id)}/downloads", receipt, t);
    public Task<LibraryItem> SetLibraryVisibilityAsync(ServerBinding b, WorkspaceSession s, string id, LibraryVisibility change, CancellationToken t) =>
        SendJsonAsync<LibraryItem>(b, s, HttpMethod.Patch, $"library/{Uri.EscapeDataString(id)}/visibility", change, t);
    public Task<LibraryFolder> SetLibraryProjectMemberAsync(ServerBinding b, WorkspaceSession s, string project, LibraryProjectGrant grant, CancellationToken t) =>
        SendJsonAsync<LibraryFolder>(b, s, HttpMethod.Patch, $"library/folders/{Uri.EscapeDataString(project)}/members", grant, t);
    public Task<LibraryRequest> ProposeLibraryChangeAsync(ServerBinding b, WorkspaceSession s, string id, LibraryProposal proposal, CancellationToken t) =>
        SendJsonAsync<LibraryRequest>(b, s, HttpMethod.Post, $"library/{Uri.EscapeDataString(id)}/requests", proposal, t);
    public Task<LibraryRequest[]> GetLibraryRequestsAsync(ServerBinding b, WorkspaceSession s, CancellationToken t) =>
        SendJsonAsync<LibraryRequest[]>(b, s, HttpMethod.Get, "library/requests", null, t);
    public Task<int> ReviewLibraryRequestsAsync(ServerBinding b, WorkspaceSession s, LibraryDecision decision, CancellationToken t) =>
        SendJsonAsync<int>(b, s, HttpMethod.Post, "library/requests/review", decision, t);
}
