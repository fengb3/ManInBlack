using GitHubAdaptor.Handlers;
using GitHubAdaptor.Models;
using GitHubAdaptor.Services;
using GitHubAdaptor.Webhook;
using ManInBlack.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GitHubAdaptor.Tests;

public class PullRequestHandlerTests
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string Previous = "2222222222222222222222222222222222222222";
    private const string Base = "3333333333333333333333333333333333333333";
    private const string Bot = "reviewer[bot]";
    private const string Guard = "if (items.Count == 0) return;";
    private const string Source = Guard + "\nUse(items[0]);";
    private const string Summary = "核查了 `a.cs` 中的空列表判断及首项读取路径。";

    private static readonly ReviewComment Root = new("C1", Bot, true, "空列表会越界", Previous, "Use(items[0]);", null);
    private static readonly ReviewThread Thread = new("T1", "a.cs", 2, 1, "RIGHT", false, true, true, [Root]);
    private static readonly ThreadAssessment Fixed = new("T1", "fixed", "空列表会在读取首项前返回", 1, Guard);

    private readonly FakeGitHub _github = new();
    private readonly FakeAnalyzer _analyzer = new();

    [Fact]
    public async Task RegisteredDispatcher_ReviewsReadyEventWithWebhookHead()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new GitHubSettings());
        services.AddManInBlack();
        services.AddSingleton<IGitHubReviewClient>(_github);
        services.AddSingleton<IReviewAnalyzer>(_analyzer);
        await using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<GitHubEventDispatcher>();
        var body = $$"""
            {
              "action": "ready_for_review",
              "number": 42,
              "pull_request": { "draft": false, "head": { "sha": "{{Head}}" } },
              "repository": { "full_name": "owner/repo" },
              "installation": { "id": 123 }
            }
            """;

        await dispatcher.DispatchAsync("pull_request", body);

        Assert.Equal("ready_for_review", Assert.Single(_analyzer.Inputs).Action);
        Assert.Single(_github.Reviews);
        Assert.Empty(_github.Resolved);
    }

    private Task HandleAsync(string action = "synchronize")
    {
        var handler = new PullRequestHandler(_github, _analyzer, NullLogger<PullRequestHandler>.Instance);
        return handler.HandleAsync(new PullRequestPayload
        {
            Action = action,
            Number = 42,
            Repository = new() { FullName = "owner/repo" },
            Installation = new() { Id = 123 },
            PullRequest = new() { Draft = false, Head = new() { Sha = Head }, Base = new() { Sha = Base } }
        });
    }

    [Fact]
    public async Task Synchronize_ChecksEveryThreadAndOnlyResolvesConfirmedOwnFix()
    {
        var other = Thread with { Id = "T2", Comments = [Root with { AuthorLogin = "alice", IsBot = false }, Root] };
        var open = Thread with { Id = "T3" };
        _github.Snapshot = _github.Snapshot with { Threads = [Thread, other, open] };
        _analyzer.Report = new([Fixed, Fixed with { ThreadId = "T2" }, new("T3", "open", "异常分支仍会越界", null, null)],
            [], Summary);

        await HandleAsync();

        var input = Assert.Single(_analyzer.Inputs);
        Assert.Equal(new ReviewTarget(123, "owner/repo", 42, Head), input.Target);
        Assert.Equal(Head, input.HeadSha);
        Assert.Equal(Source, input.Files["a.cs"]);
        Assert.Equal(3, input.Threads.Count);
        Assert.Equal(["T1"], _github.Resolved);
        var review = Assert.Single(_github.Reviews);
        Assert.StartsWith($"<!-- maninblack-review:{Head} -->\n{Summary}", review);
        Assert.Contains("已解决", review);
        Assert.Contains("保留讨论，需人工确认", review);
        Assert.Contains("仍需修复", review);
        Assert.Contains(Fixed.Reason, review);
        Assert.Contains("a.cs:1", review);
        Assert.Contains("异常分支仍会越界", review);
        Assert.Empty(_github.Inline);
    }

    [Theory]
    [InlineData("opened")]
    [InlineData("ready_for_review")]
    public async Task FirstReview_NeverResolvesThreads(string action)
    {
        await HandleAsync(action);

        Assert.Empty(_github.Resolved);
        Assert.Single(_github.Reviews);
    }

    [Theory]
    [InlineData("unknown-bot")]
    [InlineData("unknown-author")]
    [InlineData("different-bot")]
    [InlineData("not-a-bot")]
    [InlineData("denied")]
    [InlineData("incomplete")]
    [InlineData("same-commit")]
    [InlineData("missing-commit")]
    [InlineData("uncertain")]
    [InlineData("wrong-line")]
    [InlineData("invented-code")]
    [InlineData("missing-source")]
    [InlineData("missing-before")]
    [InlineData("unchanged")]
    [InlineData("comment-only")]
    [InlineData("trailing-comment")]
    [InlineData("generic-reason")]
    [InlineData("far-away")]
    [InlineData("missing-location")]
    [InlineData("left-side")]
    public async Task Synchronize_UnsafeOrUnprovenFix_LeavesThreadOpen(string scenario)
    {
        var thread = Thread;
        var answer = Fixed;
        switch (scenario)
        {
            case "unknown-bot": _github.Snapshot = _github.Snapshot with { BotLogin = null }; break;
            case "unknown-author": thread = Thread with { Comments = [Root with { AuthorLogin = null }] }; break;
            case "different-bot": thread = Thread with { Comments = [Root with { AuthorLogin = "another[bot]" }] }; break;
            case "not-a-bot": thread = Thread with { Comments = [Root with { IsBot = false }] }; break;
            case "denied": thread = Thread with { ViewerCanResolve = false }; break;
            case "incomplete": thread = Thread with { CommentsComplete = false }; break;
            case "same-commit": thread = Thread with { Comments = [Root with { OriginalCommit = Head }] }; break;
            case "missing-commit": thread = Thread with { Comments = [Root with { OriginalCommit = null }] }; break;
            case "uncertain": answer = Fixed with { Status = "uncertain" }; break;
            case "wrong-line": answer = Fixed with { Line = 2 }; break;
            case "invented-code": answer = Fixed with { Code = "return items.FirstOrDefault();" }; break;
            case "missing-source": _github.Current = null; break;
            case "missing-before": _github.Before = null; break;
            case "unchanged": _github.Before = "   " + Source; break;
            case "comment-only": _github.Current = "// " + Source; answer = Fixed with { Code = "// " + Guard }; break;
            case "trailing-comment":
                _github.Current = "Use(items[0]); // 已修复";
                answer = Fixed with { Code = _github.Current };
                break;
            case "generic-reason": answer = Fixed with { Reason = "已修复" }; break;
            case "far-away":
                _github.Current = "Use(items[0]);\n}\n\nvoid Other()\n{\n" + Guard;
                answer = Fixed with { Line = 6 };
                break;
            case "missing-location": thread = Thread with { Line = null, OriginalLine = null }; break;
            case "left-side": thread = Thread with { DiffSide = "LEFT" }; break;
        }
        _github.Snapshot = _github.Snapshot with { Threads = [thread] };
        _analyzer.Report = new([answer], [], Summary);

        await HandleAsync();

        Assert.Empty(_github.Resolved);
        Assert.DoesNotContain("已解决", Assert.Single(_github.Reviews));
    }

    [Fact]
    public async Task OutdatedThread_VerifiesFixAgainstOriginalLocationAndCurrentSource()
    {
        var outdated = Thread with { Line = null, IsOutdated = true };
        _github.Snapshot = _github.Snapshot with { Threads = [outdated] };

        await HandleAsync();

        Assert.Equal(["T1"], _github.Resolved);
        Assert.Contains(Fixed.Reason, Assert.Single(_github.Reviews));
    }

    [Theory]
    [InlineData("head")]
    [InlineData("base")]
    [InlineData("draft")]
    [InlineData("closed")]
    [InlineData("comment-edited")]
    [InlineData("replied")]
    [InlineData("resolved")]
    [InlineData("permission")]
    [InlineData("bot-changed")]
    public async Task Synchronize_ChangesDuringAnalysis_DiscardStaleResult(string change)
    {
        var initial = _github.Snapshot;
        _github.AfterRead = change switch
        {
            "head" => initial with { HeadSha = Previous },
            "base" => initial with { BaseSha = Previous },
            "draft" => initial with { IsDraft = true },
            "closed" => initial with { IsOpen = false },
            "comment-edited" => initial with { Threads = [Thread with { Comments = [Root with { Body = "另一个问题" }] }] },
            "replied" => initial with { Threads = [Thread with { Comments = [Root, Root] }] },
            "resolved" => initial with { Threads = [] },
            "permission" => initial with { Threads = [Thread with { ViewerCanResolve = false }] },
            "bot-changed" => initial with { BotLogin = null },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        await HandleAsync();

        Assert.Empty(_github.Resolved);
        Assert.Empty(_github.Reviews);
    }

    [Fact]
    public async Task Synchronize_RechecksHeadBeforeEveryWrite()
    {
        _github.Snapshot = _github.Snapshot with { Threads = [Thread, Thread with { Id = "T2" }] };
        _analyzer.Report = new([Fixed, Fixed with { ThreadId = "T2" }], [], Summary);
        _github.PushAfterResolve = true;

        await HandleAsync();

        Assert.Equal(["T1"], _github.Resolved);
        Assert.Empty(_github.Reviews);
    }

    [Fact]
    public async Task StaleDelivery_SkipsBeforeAnalysis()
    {
        _github.Snapshot = _github.Snapshot with { HeadSha = Previous };

        await HandleAsync();

        Assert.Empty(_analyzer.Inputs);
        Assert.Empty(_github.Reviews);
        Assert.Empty(_github.Resolved);
    }

    [Fact]
    public async Task Synchronize_DeduplicatesByThreadLocationAndContentAndWithinReview()
    {
        var finding = new InlineComment("b.cs", 7, "新分支未释放连接，请使用 using。");
        _analyzer.Report = new([new("T1", "open", "仍需检查空列表", null, null)],
            [new("a.cs", 2, "同一行的重复问题"), new("a.cs", 1, Root.Body), finding, finding],
            "检查了空列表分支，还发现 b.cs 中的连接未释放。");

        await HandleAsync();

        Assert.Equal(finding, Assert.Single(_github.Inline));
        Assert.Empty(_github.Resolved);
    }

    [Fact]
    public async Task InvalidLocation_DoesNotPostInlineOrClaimCleanReview()
    {
        _github.Snapshot = _github.Snapshot with { Threads = [] };
        _analyzer.Report = new([], [new("b.cs", 6, "这是上下文行"), new("missing.cs", 7, "文件不存在")],
            "检查连接释放路径时发现异常分支需要进一步核实。");

        await HandleAsync();

        Assert.Empty(_github.Inline);
        var review = Assert.Single(_github.Reviews);
        Assert.Contains(_analyzer.Report.Summary, review);
        Assert.Contains("2 条分析结果无法定位", review);
        Assert.DoesNotContain("未发现", review);
    }

    [Fact]
    public async Task Redelivery_SameCommitGetsOneCleanSummary()
    {
        _github.Snapshot = _github.Snapshot with { Threads = [] };
        const string summary = "核对了 `a.cs` 中的空列表保护。\n\n空列表在访问首项前返回，非空列表仍调用 `Use`，未发现回归。";
        _analyzer.Report = new([], [], summary);

        await HandleAsync("opened");
        await HandleAsync();

        Assert.Single(_analyzer.Inputs);
        Assert.Equal($"<!-- maninblack-review:{Head} -->\n{summary}",
            Assert.Single(_github.Reviews).ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public async Task FirstReview_WithFindings_PublishesModelSummaryAlongsideInlineComments()
    {
        _github.Snapshot = _github.Snapshot with { Threads = [] };
        const string summary = "追踪了 `OpenConnection` 的调用路径，提前返回的分支未释放连接。";
        var finding = new InlineComment("b.cs", 7, "请使用 using，确保提前返回时也能释放连接。");
        _analyzer.Report = new([], [finding], summary);

        await HandleAsync("ready_for_review");

        Assert.Equal(finding, Assert.Single(_github.Inline));
        Assert.Equal($"<!-- maninblack-review:{Head} -->\n{summary}", Assert.Single(_github.Reviews).TrimEnd());
    }

    [Fact]
    public async Task Review_EscapesFakeMarkersAndMentionsInAllModelText()
    {
        const string injected = "@review-team <!-- maninblack-review:fake -->";
        _analyzer.Report = new([new("T1", "uncertain", $"边界情况还需核实。\n{injected}", null, null)],
            [new("b.cs", 7, $"检查连接释放。\n{injected}")], $"{Summary}\n\n{injected}");

        await HandleAsync();

        var review = Assert.Single(_github.Reviews);
        Assert.StartsWith($"<!-- maninblack-review:{Head} -->\n{Summary}", review);
        Assert.Contains("证据不足", review);
        Assert.Contains("边界情况还需核实", review);
        foreach (var text in new[] { review, Assert.Single(_github.Inline).Body })
        {
            Assert.DoesNotContain("@review-team", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<!-- maninblack-review:fake", text);
        }
        Assert.Empty(_github.Resolved);
    }

    private sealed class FakeAnalyzer : IReviewAnalyzer
    {
        public List<ReviewInput> Inputs { get; } = [];
        public ReviewReport Report { get; set; } = new([Fixed], [], Summary);

        public Task<ReviewReport> AnalyzeAsync(ReviewInput input, CancellationToken ct)
        {
            Inputs.Add(input);
            return Task.FromResult(Report);
        }
    }

    private sealed class FakeGitHub : IGitHubReviewClient
    {
        public List<string> Resolved { get; } = [];
        public List<string> Reviews { get; } = [];
        public List<InlineComment> Inline { get; } = [];
        public string? Current { get; set; } = Source;
        public string? Before { get; set; } = "Use(items[0]);";
        public ReviewSnapshot Snapshot { get; set; } = new(Head, Base, true, false, Bot, [Thread], []);
        public ReviewSnapshot? AfterRead { get; set; }
        public bool PushAfterResolve { get; set; }

        public Task<ReviewSnapshot> GetSnapshotAsync(ReviewTarget target, CancellationToken ct)
        {
            Assert.Equal(new ReviewTarget(123, "owner/repo", 42, Head), target);
            var snapshot = Snapshot;
            Snapshot = AfterRead ?? snapshot;
            return Task.FromResult(snapshot);
        }

        public Task<string> GetDiffAsync(ReviewTarget target, CancellationToken ct) => Task.FromResult("""
            diff --git a/a.cs b/a.cs
            --- a/a.cs
            +++ b/a.cs
            @@ -0,0 +1,2 @@
            +if (items.Count == 0) return;
            +Use(items[0]);
            diff --git a/b.cs b/b.cs
            --- a/b.cs
            +++ b/b.cs
            @@ -6,1 +6,2 @@
             var x = 1;
            +OpenConnection();
            """);

        public Task<string?> GetFileAsync(ReviewTarget target, string path, CancellationToken ct)
            => Task.FromResult(target.HeadSha == Head ? Current : Before);

        public Task<RepositoryTree> GetTreeAsync(ReviewTarget target, CancellationToken ct)
            => Task.FromResult(new RepositoryTree(["a.cs", "b.cs"], false));

        public Task ResolveThreadAsync(ReviewTarget target, string threadId, CancellationToken ct)
        {
            Resolved.Add(threadId);
            Snapshot = Snapshot with
            {
                HeadSha = PushAfterResolve ? Previous : Head,
                Threads = Snapshot.Threads.Where(t => t.Id != threadId).ToArray()
            };
            return Task.CompletedTask;
        }

        public Task SubmitReviewAsync(ReviewTarget target, string body, IReadOnlyList<InlineComment> comments, CancellationToken ct)
        {
            Reviews.Add(body);
            Inline.AddRange(comments);
            Snapshot = Snapshot with { BotReviewBodies = Reviews };
            return Task.CompletedTask;
        }
    }
}
