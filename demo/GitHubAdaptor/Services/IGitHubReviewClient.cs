using GitHubAdaptor.Models;

namespace GitHubAdaptor.Services;

public interface IGitHubReviewClient
{
    Task<ReviewSnapshot> GetSnapshotAsync(ReviewTarget target, CancellationToken ct);
    Task<string> GetDiffAsync(ReviewTarget target, CancellationToken ct);
    Task<RepositoryTree> GetTreeAsync(ReviewTarget target, CancellationToken ct);
    Task<string?> GetFileAsync(ReviewTarget target, string path, CancellationToken ct);
    Task SubmitReviewAsync(ReviewTarget target, string body, IReadOnlyList<InlineComment> comments, CancellationToken ct);
    Task ResolveThreadAsync(ReviewTarget target, string threadId, CancellationToken ct);
}
