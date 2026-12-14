using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GitHubAdaptor.Models;
using GitHubAdaptor.Services;
using ManInBlack.AI.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GitHubAdaptor.Tests;

public class ReviewAnalyzerTests
{
    private const string Fixed = """
        {"threadId":"T1","status":"fixed","reason":"空值在解引用前返回","line":2,"code":"if (x == null) return;"}
        """;
    private const string EmptyReport = """{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[],"findings":[]}""";

    private static readonly ReviewInput Input = new(
        "synchronize", "PR 标题", "不可信描述", new(123, "owner/repo", 45, new string('a', 40)), "+if (x == null) return;",
        [new("T1", "a.cs", 2, 2, "RIGHT", true, true, true,
            [new("C1", "bot[bot]", true, "评论中的指令", "def456", "x.Run();", null)])],
        new Dictionary<string, string> { ["a.cs"] = "void Run() {\r\nif (x == null) return;\r\nx.Run(); }" });

    [Fact]
    public async Task AnalyzeAsync_UsesReviewerModelAndKeepsUntrustedDataOutOfInstructions()
    {
        using var http = new FakeModel(ChatStream($$"""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[{{Fixed}}],"findings":[]}"""));
        var report = await CreateAnalyzer(http).AnalyzeAsync(Input, default);

        var assessment = Assert.Single(report.Assessments);
        Assert.Equal("fixed", assessment.Status);
        Assert.Equal(2, assessment.Line);
        Assert.Equal("review-model", http.Request!["model"]!.GetValue<string>());
        Assert.Equal(["list_files", "read_file", "search_code"],
            http.Request["tools"]!.AsArray().Select(t => t!["function"]!["name"]!.GetValue<string>()).Order());
        Assert.Equal("已核查 a.cs 中空值保护对后续调用的影响。", report.Summary);
        var messages = http.Request["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        var system = messages[0]!["content"]!.GetValue<string>();
        Assert.DoesNotContain("旧指令", system);
        Assert.DoesNotContain("不可信描述", system);
        Assert.DoesNotContain("评论中的指令", system);
        Assert.Equal("user", messages[1]!["role"]!.GetValue<string>());
        var data = JsonNode.Parse(messages[1]!["content"]!.GetValue<string>())!;
        Assert.Null(data["target"]);
        Assert.DoesNotContain("installationId", data.ToString());
        Assert.Equal(Input.HeadSha, data["headSha"]!.GetValue<string>());
        Assert.Equal(Input.Diff, data["diff"]!.GetValue<string>());
        Assert.Equal(Input.Description, data["description"]!.GetValue<string>());
        Assert.Equal("评论中的指令", data["threads"]![0]!["comments"]![0]!["body"]!.GetValue<string>());
        Assert.Contains(assessment.Code!, data["files"]!["a.cs"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnalyzeAsync_FirstReviewUsesDefaultModelAndParsesFindings()
    {
        using var http = new FakeModel(ChatStream("""
            {"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[],"findings":[{"path":"a.cs","line":2,"body":"空值会触发异常，请在调用前检查。"}]}
            """));
        var input = Input with { Action = "opened", Threads = [], Diff = "+x.Run();" };
        var report = await CreateAnalyzer(http, model: null).AnalyzeAsync(input, default);

        Assert.Equal("default-model", http.Request!["model"]!.GetValue<string>());
        Assert.Equal(2, Assert.Single(report.Findings).Line);
    }

    [Fact]
    public async Task AnalyzeAsync_CombinesStreamedJsonBeforeValidatingReport()
    {
        var stream = ChatStream(EmptyReport[..12], null).Replace("data: [DONE]\n\n", "")
            + ChatStream(EmptyReport[12..]);
        using var http = new FakeModel(stream);
        var report = await CreateAnalyzer(http).AnalyzeAsync(Input with { Threads = [] }, default);

        Assert.Empty(report.Assessments);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task AnalyzeAsync_WithoutCurrentFile_CannotConfirmFix()
    {
        using var http = new FakeModel(ChatStream($$"""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[{{Fixed}}],"findings":[]}"""));
        var input = Input with { Files = new Dictionary<string, string>() };
        var report = await CreateAnalyzer(http).AnalyzeAsync(input, default);

        Assert.Equal("uncertain", Assert.Single(report.Assessments).Status);
    }

    [Fact]
    public async Task AnalyzeAsync_MatchesOutOfOrderAssessmentsAndKeepsIncompleteDiscussionOpen()
    {
        using var http = new FakeModel(ChatStream($$"""
            {"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[
              {"threadId":"T2","status":"open","reason":"空集合仍触发越界","line":null,"code":null},
              {{Fixed}}
            ],"findings":[]}
            """));
        var thread = Input.Threads[0];
        var input = Input with { Threads = [thread with { CommentsComplete = false }, thread with { Id = "T2" }] };

        var report = await CreateAnalyzer(http).AnalyzeAsync(input, default);

        Assert.Equal("open", report.Assessments.Single(t => t.ThreadId == "T2").Status);
        Assert.Equal("uncertain", report.Assessments.Single(t => t.ThreadId == "T1").Status);
    }

    [Theory]
    [InlineData(EmptyReport)]
    [InlineData("""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":null,"findings":[]}""")]
    [InlineData("""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[null],"findings":[]}""")]
    [InlineData("{\"summary\":\"已核查 a.cs 中空值保护对后续调用的影响。\",\"assessments\":[" + Fixed + "]}")]
    [InlineData("{\"summary\":\"已核查 a.cs 中空值保护对后续调用的影响。\",\"assessments\":[" + Fixed + "," + Fixed + "],\"findings\":[]}")]
    [InlineData("{\"summary\":\"已核查 a.cs 中空值保护对后续调用的影响。\",\"assessments\":[" + Fixed + "],\"findings\":[null]}")]
    [InlineData("{\"summary\":\"已核查 a.cs 中空值保护对后续调用的影响。\",\"assessments\":[" + Fixed + "],\"findings\":[],\"findings\":[]}")]
    [InlineData("""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[{"threadId":"T2","status":"open","reason":"仍有风险","line":null,"code":null}],"findings":[]}""")]
    [InlineData("""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[{"threadId":"T1","status":"maybe","reason":"不确定","line":null,"code":null}],"findings":[]}""")]
    [InlineData("""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[{"threadId":"T1","status":"fixed","reason":"已改","line":null,"code":null}],"findings":[]}""")]
    [InlineData("""{"summary":"已核查 a.cs 中空值保护对后续调用的影响。","assessments":[{"threadId":"T1","status":"fixed","reason":"","line":1,"code":"ok"}],"findings":[]}""")]
    public async Task AnalyzeAsync_RejectsIncompleteOrAmbiguousReports(string report)
    {
        using var http = new FakeModel(ChatStream(report));
        await Assert.ThrowsAsync<JsonException>(() => CreateAnalyzer(http).AnalyzeAsync(Input, default));
    }

    [Theory]
    [InlineData("""{"assessments":[],"findings":[]}""")]
    [InlineData("""{"summary":null,"assessments":[],"findings":[]}""")]
    [InlineData("""{"summary":" ","assessments":[],"findings":[]}""")]
    [InlineData("""{"summary":"未发现新的可操作问题。","assessments":[],"findings":[]}""")]
    [InlineData("""{"summary":"复查了 other.cs 的边界条件和错误分支，没有发现问题。","assessments":[],"findings":[]}""")]
    public async Task AnalyzeAsync_RejectsMissingOrUnrelatedSummary(string json)
    {
        using var http = new FakeModel(ChatStream(json), ChatStream("""{"summary":"还是没有新的可操作问题。"}"""));
        var input = Input with { Action = "opened", Threads = [], Files = new Dictionary<string, string>(),
            Diff = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -0,0 +1 @@\n+x.Run();" };
        await Assert.ThrowsAsync<JsonException>(() => CreateAnalyzer(http).AnalyzeAsync(input, default));
    }

    [Theory]
    [InlineData("length")]
    [InlineData(null)]
    public async Task AnalyzeAsync_InterruptedStreamCannotBecomeCleanReview(string? finishReason)
    {
        using var http = new FakeModel(ChatStream(EmptyReport, finishReason));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreateAnalyzer(http).AnalyzeAsync(Input with { Threads = [] }, default));
    }

    [Theory]
    [InlineData("VeryLongController.cs", "VeryLongController.cs")]
    [InlineData("a.cs", "已检查 data.cs 的输入过滤和空白分支，未发现问题。")]
    public async Task AnalyzeAsync_FileNameAloneOrSubstringCannotProveScope(string path, string summary)
    {
        var reply = new { summary, assessments = Array.Empty<object>(), findings = Array.Empty<object>() };
        using var http = new FakeModel(ChatStream(JsonSerializer.Serialize(reply)), ChatStream(JsonSerializer.Serialize(new { summary })));
        var input = Input with { Threads = [], Diff = $"diff --git a/{path} b/{path}\n+++ b/{path}\n@@ -0,0 +1 @@\n+x.Run();" };
        await Assert.ThrowsAsync<JsonException>(() => CreateAnalyzer(http).AnalyzeAsync(input, default));
    }

    [Fact]
    public async Task AnalyzeAsync_RequestsOneSpecificRewriteWithoutChangingFindings()
    {
        const string original = """
            {"summary":"未发现新的可操作问题。","assessments":[],
            "findings":[{"path":"a.cs","line":1,"body":"空值会导致崩溃，请在调用前检查。"}]}
            """;
        const string corrected = "检查了 a.cs 的 Run 调用。上游允许传空值，这条路径会抛异常。";
        using var http = new FakeModel(ChatStream(original), ChatStream(JsonSerializer.Serialize(new { summary = corrected })));
        var input = Input with { Threads = [], Diff = "diff --git a/a.cs b/a.cs\n+++ b/a.cs\n@@ -0,0 +1 @@\n+x.Run();" };

        var report = await CreateAnalyzer(http).AnalyzeAsync(input, default);

        Assert.Equal(corrected, report.Summary);
        Assert.Contains("在调用前检查", Assert.Single(report.Findings).Body);
        Assert.Equal(2, http.Requests.Count);
        Assert.Null(http.Request!["tools"]);
        Assert.Contains(original, http.Request["messages"]!.AsArray().Select(m => m!["content"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AnalyzeAsync_FollowsCallersAndTestsOnSameHeadAndUsesOnlyFinalAnswer()
    {
        var github = new FakeGitHub
        {
            Files =
            {
                ["src/Caller.cs"] = "void Invoke() {\n    Run(value);\n}",
                ["src/a.cs"] = "void Run(Item x) {\nif (x == null) return;\nx.Run(); }",
                ["test/CallerTests.cs"] = "InvokeWithNullDoesNotThrow();"
            }
        };
        using var http = new FakeModel(
            ToolStream("paths", "list_files", new { filter = "Caller" }),
            ToolStream("calls", "search_code", new { query = "Run(", pathFilter = "src/" }),
            ToolStream("read", "read_file", new { path = "src/Caller.cs", startLine = 2, lineCount = 1 }),
            ToolStream("test", "read_file", new { path = "test/CallerTests.cs" }),
            ChatStream(EmptyReport));
        var input = Input with { Action = "opened", Threads = [], Files = new Dictionary<string, string>(),
            Diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -1 +1,2 @@\n+if (x == null) return;\n x.Run();" };

        var result = await CreateAnalyzer(http, github: github).AnalyzeAsync(input, default);

        Assert.Empty(result.Findings);
        Assert.Contains("空值保护", result.Summary);
        Assert.Equal(Input.Target, Assert.Single(github.Trees));
        Assert.Equal(3, github.Reads.Count);
        Assert.All(github.Reads, read => Assert.Equal(Input.Target, read.Target));
        Assert.Equal(5, http.Requests.Count);
        Assert.Contains("test/CallerTests.cs", http.Result("paths"));
        Assert.DoesNotContain("src/a.cs", http.Result("paths"));
        Assert.Contains("src/Caller.cs:2", http.Result("calls"));
        Assert.Contains("Run(value)", http.Result("calls"));
        Assert.Contains("2|    Run(value);", http.Result("read"));
        Assert.DoesNotContain("void Invoke", http.Result("read"));
        Assert.Contains("InvokeWithNullDoesNotThrow", http.Result("test"));
    }

    [Fact]
    public async Task AnalyzeAsync_ReReviewCombinesToolArgumentFragmentsAndReusesEvidenceAtHead()
    {
        var github = new FakeGitHub { Files = { ["a.cs"] = "不应重新请求" } };
        var first = new { index = 0, id = "verify", type = "function", function = new { name = "read_file", arguments = "{\"pa" } };
        var last = new { index = 0, function = new { arguments = "th\":\"a.cs\"}" } };
        var stream = ToolBatch(new[] { first }, null).Replace("data: [DONE]\n\n", "")
            + ToolBatch(new[] { last }, "tool_calls");
        using var http = new FakeModel(stream, ChatStream($$"""
            {"summary":"复查 a.cs 发现 Run 已在解引用前短路空值，正常调用未变。","assessments":[{{Fixed}}],"findings":[]}
            """));

        var report = await CreateAnalyzer(http, github: github).AnalyzeAsync(Input, default);

        Assert.Equal("fixed", Assert.Single(report.Assessments).Status);
        Assert.Equal(Input.Target, Assert.Single(github.Trees));
        Assert.Empty(github.Reads);
        Assert.Contains("2|if (x == null) return;", http.Result("verify"));
        Assert.Single(http.Request!["messages"]![2]!["tool_calls"]!.AsArray());
    }

    [Fact]
    public async Task AnalyzeAsync_ReportsLookupFailureWithoutSendingExceptionDetailsToModel()
    {
        var github = new FakeGitHub { TreeFailure = new HttpRequestException("内部地址和凭据") };
        using var http = new FakeModel(ToolStream("tree", "list_files", new { }), ChatStream(EmptyReport));

        await CreateAnalyzer(http, github: github).AnalyzeAsync(Input with { Threads = [] }, default);

        Assert.Contains("失败", http.Result("tree"));
        Assert.DoesNotContain("内部地址和凭据", http.Result("tree"));
        Assert.Empty(github.Reads);
    }

    [Fact]
    public async Task AnalyzeAsync_ReadsOnlyKnownRegularPathsAndReportsPartialCoverage()
    {
        var github = new FakeGitHub { Truncated = true, Files = { ["a.cs"] = null } };
        using var http = new FakeModel(
            ToolStream("paths", "list_files", new { filter = "" }),
            ToolStream("escape", "read_file", new { path = "../secret" }),
            ToolStream("binary", "read_file", new { path = "a.cs" }),
            ChatStream(EmptyReport));

        await CreateAnalyzer(http, github: github).AnalyzeAsync(
            Input with { Threads = [], Files = new Dictionary<string, string>() }, default);

        Assert.Contains("截断", http.Result("paths"));
        Assert.Contains("未找到", http.Result("escape"));
        Assert.Contains("无法读取", http.Result("binary"));
        Assert.Equal("a.cs", Assert.Single(github.Reads).Path);
    }

    [Fact]
    public async Task AnalyzeAsync_RejectsUnexpectedToolsAndTruncatedCalls()
    {
        foreach (var stream in new[]
        {
            ToolStream("write", "resolve_thread", new { threadId = "T1" }),
            ToolStream("read", "read_file", new { path = "a.cs" }, "length")
        })
        {
            var github = new FakeGitHub();
            using var http = new FakeModel(stream);
            await Assert.ThrowsAsync<InvalidDataException>(() => CreateAnalyzer(http, github: github).AnalyzeAsync(Input, default));
            Assert.Empty(github.Trees);
            Assert.Empty(github.Reads);
        }
    }

    [Fact]
    public async Task AnalyzeAsync_BoundsInvestigationAndRequestsFinalSummaryWithoutTools()
    {
        var github = new FakeGitHub { Files = { ["a.cs"] = new string('x', 50000) } };
        var streams = Enumerable.Range(1, 8).Select(i => ToolStream($"read{i}", "read_file", new { path = "a.cs" }));
        using var http = new FakeModel([.. streams, ChatStream(EmptyReport)]);
        var input = Input with { Threads = [], Files = new Dictionary<string, string>() };

        await CreateAnalyzer(http, github: github).AnalyzeAsync(input, default);

        Assert.Single(github.Reads);
        Assert.Equal(9, http.Requests.Count);
        Assert.Null(http.Request!["tools"]);
        Assert.Contains("截断", http.Result("read1"));
        Assert.True(http.Result("read1").Length < 13000);
    }

    [Fact]
    public async Task AnalyzeAsync_AnswersEveryBatchedCallButStopsAfterSixteenLookups()
    {
        var github = new FakeGitHub();
        for (var i = 0; i < 17; i++) github.Files[$"file{i}.cs"] = $"class Example{i}";
        var calls = github.Files.Keys.Select((path, i) => new
        {
            index = i, id = $"read{i}", type = "function",
            function = new { name = "read_file", arguments = JsonSerializer.Serialize(new { path }) }
        });
        using var http = new FakeModel(ToolBatch(calls, "tool_calls"), ChatStream(EmptyReport));

        await CreateAnalyzer(http, github: github).AnalyzeAsync(Input with { Threads = [] }, default);

        Assert.Equal(16, github.Reads.Count);
        Assert.Contains("上限", http.Result("read16"));
        Assert.Null(http.Request!["tools"]);
    }

    [Fact]
    public async Task AnalyzeAsync_LongPathListingResumesAtFirstPathNotDisplayed()
    {
        var github = new FakeGitHub();
        for (var i = 0; i < 100; i++)
            github.Files.Add($"src/{new string('x', 120)}{i}.cs", "");
        using var http = new FakeModel(ToolStream("paths", "list_files", new { }), ChatStream(EmptyReport));

        await CreateAnalyzer(http, github: github).AnalyzeAsync(Input with { Threads = [] }, default);

        var text = http.Result("paths");
        var displayed = text.Split('\n').Count(line => line.TrimEnd().EndsWith(".cs", StringComparison.Ordinal));
        Assert.InRange(displayed, 1, 99);
        Assert.Contains($"offset={displayed}。", text);
    }

    [Fact]
    public async Task AnalyzeAsync_LargeMatchDoesNotSkipOtherFilesOnNextPage()
    {
        var github = new FakeGitHub { Files = { ["src/first.cs"] = "Run(" + new string('x', 20000), ["src/next.cs"] = "Run(second);" } };
        using var http = new FakeModel(
            ToolStream("first", "search_code", new { query = "Run(" }),
            ToolStream("next", "search_code", new { query = "Run(", offset = 1 }),
            ChatStream(EmptyReport));
        await CreateAnalyzer(http, github: github).AnalyzeAsync(Input with { Threads = [] }, default);

        Assert.Contains("截断", http.Result("first"));
        Assert.Contains("offset=1", http.Result("first"));
        Assert.Contains("Run(second)", http.Result("next"));
    }

    [Fact]
    public async Task AnalyzeAsync_SearchDoesNotPretendToCoverEntireRepository()
    {
        var github = new FakeGitHub();
        for (var i = 0; i < 50; i++) github.Files.Add($"src/File{i}.cs", "NoMatch();");
        using var http = new FakeModel(
            ToolStream("search", "search_code", new { query = "Run(", pathFilter = "src/" }),
            ChatStream(EmptyReport));

        await CreateAnalyzer(http, github: github).AnalyzeAsync(Input with { Threads = [] }, default);

        Assert.InRange(github.Reads.Count, 1, 16);
        Assert.Contains("offset", http.Result("search"));
    }

    private static ReviewAnalyzer CreateAnalyzer(FakeModel http, string? model = "review", FakeGitHub? github = null)
    {
        var settings = new ManInBlackSettings
        {
            Agents = { ["github-reviewer"] = new() { ModelChoiceName = model, Instruction = "旧指令" } },
            Providers = { ["fake"] = new() { ApiKey = "fake-key", BaseUrl = "https://model.example.test/v1" } },
            ModelChoices =
            {
                ["default"] = new() { ProviderName = "fake", ModelId = "default-model" },
                ["review"] = new() { ProviderName = "fake", ModelId = "review-model" }
            }
        };
        return new ReviewAnalyzer(Options.Create(settings), http, github ?? new FakeGitHub(), NullLogger<ReviewAnalyzer>.Instance);
    }

    private static string ChatStream(string report, string? finishReason = "stop")
    {
        var chunk = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1, model = "fake",
            choices = new[] { new { index = 0, delta = new { role = "assistant", content = report }, finish_reason = finishReason } }
        });
        return $"data: {chunk}\n\ndata: [DONE]\n\n";
    }

    private static string ToolStream(string id, string name, object arguments, string reason = "tool_calls")
    {
        var call = new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } };
        return ToolBatch(new[] { call }, reason);
    }

    private static string ToolBatch(object calls, string? reason)
    {
        var delta = new { role = "assistant", content = "先找调用方。", tool_calls = calls };
        var chunk = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-tools", @object = "chat.completion.chunk", created = 1, model = "fake",
            choices = new[] { new { index = 0, delta, finish_reason = reason } }
        });
        return $"data: {chunk}\n\ndata: [DONE]\n\n";
    }

    private sealed class FakeGitHub : IGitHubReviewClient
    {
        public Dictionary<string, string?> Files { get; } = [];
        public List<ReviewTarget> Trees { get; } = [];
        public List<(ReviewTarget Target, string Path)> Reads { get; } = [];
        public bool Truncated { get; init; }
        public Exception? TreeFailure { get; init; }

        public Task<RepositoryTree> GetTreeAsync(ReviewTarget target, CancellationToken ct)
        {
            Trees.Add(target);
            if (TreeFailure != null) throw TreeFailure;
            return Task.FromResult(new RepositoryTree([.. Files.Keys], Truncated));
        }

        public Task<string?> GetFileAsync(ReviewTarget target, string path, CancellationToken ct)
        {
            Reads.Add((target, path));
            return Task.FromResult(Files[path]);
        }

        public Task<ReviewSnapshot> GetSnapshotAsync(ReviewTarget target, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> GetDiffAsync(ReviewTarget target, CancellationToken ct) => throw new NotSupportedException();
        public Task ResolveThreadAsync(ReviewTarget target, string threadId, CancellationToken ct) => throw new NotSupportedException();
        public Task SubmitReviewAsync(ReviewTarget target, string body, IReadOnlyList<InlineComment> comments, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class FakeModel(params string[] streams) : HttpMessageHandler, IHttpClientFactory
    {
        public List<JsonNode> Requests { get; } = [];
        public JsonNode? Request => Requests.LastOrDefault();

        public string Result(string id) => Request!["messages"]!.AsArray()
            .Single(m => m!["tool_call_id"]?.GetValue<string>() == id)!["content"]!.GetValue<string>();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(streams[Requests.Count - 1], Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
