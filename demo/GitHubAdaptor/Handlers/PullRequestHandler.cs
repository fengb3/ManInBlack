using GitHubAdaptor.Models;
using GitHubAdaptor.Services;
using ManInBlack.AI.Abstraction.Attributes;

namespace GitHubAdaptor.Handlers;

public interface IPullRequestHandler
{
    Task HandleAsync(PullRequestPayload payload, CancellationToken ct = default);
}

[ServiceRegister.Singleton.As<IPullRequestHandler>]
public sealed class PullRequestHandler(
    IGitHubReviewClient github,
    IReviewAnalyzer analyzer,
    ILogger<PullRequestHandler> logger) : IPullRequestHandler
{
    // 串行处理投递，后到的重复事件可以看到上一轮已写入的评审标记。
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public async Task HandleAsync(PullRequestPayload payload, CancellationToken ct = default)
    {
        if (payload.PullRequest is not { Draft: false, Head.Sha: { Length: 40 } sha } pr
            || !sha.All(Uri.IsHexDigit) || payload.Number <= 0 || payload.Installation is not { Id: > 0 }
            || string.IsNullOrWhiteSpace(payload.Repository?.FullName))
        {
            logger.LogWarning("跳过草稿或信息不完整的 PR #{Number}", payload.Number);
            return;
        }

        var target = new ReviewTarget(payload.Installation.Id, payload.Repository.FullName, payload.Number, sha);
        await _semaphore.WaitAsync(ct);
        try
        {
            await ReviewAsync(target, pr, payload.Action, ct);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task ReviewAsync(ReviewTarget target, PullRequest pr, string action, CancellationToken ct)
    {
        var marker = $"<!-- maninblack-review:{target.HeadSha} -->";
        var initial = await github.GetSnapshotAsync(target, ct);
        if (!IsCurrent(initial) || pr.Base?.Sha is { Length: > 0 } sha && sha != initial.BaseSha)
        {
            logger.LogInformation("跳过过期、已关闭、已转草稿或已评审的 PR {Target}", target);
            return;
        }

        var diff = await github.GetDiffAsync(target, ct);
        var files = new Dictionary<string, string>();
        foreach (var path in initial.Threads.Select(t => t.Path).Distinct())
        {
            if (await github.GetFileAsync(target, path, ct) is { } file)
                files.Add(path, file);
        }

        var input = new ReviewInput(action, pr.Title, pr.Body, target.HeadSha, diff, initial.Threads, files);
        var report = await analyzer.AnalyzeAsync(input, ct);
        var assessments = report.Assessments.ToDictionary(a => a.ThreadId);
        var pending = initial.Threads.ToDictionary(t => t.Id);
        var resolved = new HashSet<string>();
        var originals = new Dictionary<(string, string), string?>();

        foreach (var thread in initial.Threads)
        {
            if (action != "synchronize" || !IsOwnThread(thread, initial.BotLogin))
                continue;

            var assessment = assessments[thread.Id];
            var original = thread.Comments[0].OriginalCommit;
            if (original is not { Length: 40 } || !original.All(Uri.IsHexDigit) || original == target.HeadSha
                || assessment.Status != "fixed" || !files.TryGetValue(thread.Path, out var current))
                continue;

            var key = (original, thread.Path);
            if (!originals.TryGetValue(key, out var before))
            {
                before = await github.GetFileAsync(target with { HeadSha = original }, thread.Path, ct);
                originals.Add(key, before);
            }
            if (before is null || !HasFixEvidence(thread, assessment, current, before))
                continue;

            // GitHub 的 resolveReviewThread 不接受预期 SHA。每次写入前重新核对版本、归属及所有回复。
            if (!await StillCurrentAsync()) return;
            await github.ResolveThreadAsync(target, thread.Id, ct);
            pending.Remove(thread.Id);
            resolved.Add(thread.Id);
            logger.LogInformation("已解决 {Target} 的讨论 {ThreadId}，依据 {Path}:{Line}",
                target, thread.Id, thread.Path, assessment.Line);
        }

        var review = ReviewSummary.Create(input, report, resolved);
        if (!await StillCurrentAsync()) return;

        await github.SubmitReviewAsync(target, $"{marker}\n{review.Body}", review.Comments, ct);
        logger.LogInformation("完成 {Target} 评审，新增 {Findings} 条行内评论，解决 {Resolved} 条讨论",
            target, review.Comments.Count, resolved.Count);

        bool IsCurrent(ReviewSnapshot snapshot) =>
            snapshot.IsOpen && !snapshot.IsDraft && snapshot.HeadSha == target.HeadSha
            && !snapshot.BotReviewBodies.Any(body => body.StartsWith(marker, StringComparison.Ordinal));

        async Task<bool> StillCurrentAsync()
        {
            var latest = await github.GetSnapshotAsync(target, ct);
            if (IsCurrent(latest) && latest.BaseSha == initial.BaseSha && latest.BotLogin == initial.BotLogin
                && latest.Threads.Count == pending.Count && latest.Threads.All(thread =>
                    pending.TryGetValue(thread.Id, out var prior) && SameThread(prior, thread)))
                return true;

            logger.LogInformation("PR 版本、身份或讨论状态已变化，停止写入 {Target}", target);
            return false;
        }
    }

    private static bool SameThread(ReviewThread before, ReviewThread after) =>
        before with { Comments = after.Comments } == after && before.Comments.SequenceEqual(after.Comments);

    private static bool IsOwnThread(ReviewThread thread, string? botLogin) =>
        thread.ViewerCanResolve && thread.CommentsComplete && !string.IsNullOrWhiteSpace(botLogin)
        && thread.Comments is [{ IsBot: true } root, ..] && !string.IsNullOrWhiteSpace(root.Body)
        && string.Equals(root.AuthorLogin, botLogin, StringComparison.OrdinalIgnoreCase);

    private static bool HasFixEvidence(ReviewThread thread, ThreadAssessment assessment, string current, string before)
    {
        // 只在讨论所在行前后三行内自动处理。无法对应到右侧代码或只有简短结论时交给人工。
        var anchor = thread.Line ?? thread.OriginalLine;
        if (thread.DiffSide != "RIGHT" || anchor is not > 0 || assessment.Line is not > 0
            || Math.Abs(assessment.Line.Value - anchor.Value) > 3 || string.IsNullOrWhiteSpace(assessment.Code)
            || string.IsNullOrWhiteSpace(assessment.Reason) || assessment.Reason.Count(char.IsLetterOrDigit) < 8)
            return false;

        var lines = current.Split('\n');
        var original = before.Split('\n');
        if (thread.Line > lines.Length || thread.OriginalLine > original.Length ||
            lines.ElementAtOrDefault(assessment.Line.Value - 1)?.TrimEnd('\r') != assessment.Code)
            return false;

        // 忽略常见行尾注释和空白，避免把改注释、重新排版或移动代码视为修复。
        var evidence = CompactCode(assessment.Code);
        return evidence.Any(char.IsLetterOrDigit) && !evidence.StartsWith('*')
            && !original.Any(old => CompactCode(old) == evidence);
    }

    private static string CompactCode(string line)
    {
        var code = line.Split(["//", "/*", "#", "--", "<!--"], 2, StringSplitOptions.None)[0];
        return string.Concat(code.Where(c => !char.IsWhiteSpace(c)));
    }
}
