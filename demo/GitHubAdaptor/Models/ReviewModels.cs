namespace GitHubAdaptor.Models;

public record ReviewTarget(long InstallationId, string Repository, int Number, string HeadSha);

/// <summary>一次读取的 PR 状态、未解决讨论和本应用最近发布的评审。</summary>
public record ReviewSnapshot(
    string HeadSha, string BaseSha, bool IsOpen, bool IsDraft, string? BotLogin,
    IReadOnlyList<ReviewThread> Threads, IReadOnlyList<string> BotReviewBodies);

public record ReviewThread(
    string Id, string Path, int? Line, int? OriginalLine, string DiffSide, bool IsOutdated, bool ViewerCanResolve,
    bool CommentsComplete, IReadOnlyList<ReviewComment> Comments);

public record ReviewComment(
    string Id, string? AuthorLogin, bool IsBot, string Body,
    string? OriginalCommit, string? DiffHunk, string? UpdatedAt);

/// <summary>模型只接收本次评审的数据，不接收 GitHub 凭据和写入能力。</summary>
public record ReviewInput(
    string Action, string Title, string? Description, [property: JsonIgnore] ReviewTarget Target, string Diff,
    IReadOnlyList<ReviewThread> Threads, IReadOnlyDictionary<string, string> Files)
{
    public string HeadSha => Target.HeadSha;
}

public record ReviewReport(IReadOnlyList<ThreadAssessment> Assessments, IReadOnlyList<InlineComment> Findings, string Summary);

public record ThreadAssessment(string ThreadId, string Status, string Reason, int? Line, string? Code);

public record InlineComment(string Path, int Line, string Body);
