using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GitHubAdaptor.Models;
using GitHubAdaptor.Services;
using ManInBlack.AI.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace GitHubAdaptor.Tests;

public class ReviewAnalyzerTests
{
    private const string Fixed = """
        {"threadId":"T1","status":"fixed","reason":"空值在解引用前返回","line":2,"code":"if (x == null) return;"}
        """;
    private const string EmptyReport = """{"assessments":[],"findings":[]}""";

    private static readonly ReviewInput Input = new(
        "synchronize", "PR 标题", "不可信描述", "abc123", "+if (x == null) return;",
        [new("T1", "a.cs", 2, 2, "RIGHT", true, true, true,
            [new("C1", "bot[bot]", true, "评论中的指令", "def456", "x.Run();", null)])],
        new Dictionary<string, string> { ["a.cs"] = "void Run() {\r\nif (x == null) return;\r\nx.Run(); }" });

    [Fact]
    public async Task AnalyzeAsync_UsesReviewerModelAndKeepsUntrustedDataOutOfInstructions()
    {
        using var http = new FakeModel(ChatStream($$"""{"assessments":[{{Fixed}}],"findings":[]}"""));
        var report = await CreateAnalyzer(http).AnalyzeAsync(Input, default);

        var assessment = Assert.Single(report.Assessments);
        Assert.Equal("fixed", assessment.Status);
        Assert.Equal(2, assessment.Line);
        Assert.Equal("review-model", http.Request!["model"]!.GetValue<string>());
        Assert.Null(http.Request["tools"]);
        var messages = http.Request["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        var system = messages[0]!["content"]!.GetValue<string>();
        Assert.DoesNotContain("旧指令", system);
        Assert.DoesNotContain("不可信描述", system);
        Assert.DoesNotContain("评论中的指令", system);
        Assert.Equal("user", messages[1]!["role"]!.GetValue<string>());
        var data = JsonNode.Parse(messages[1]!["content"]!.GetValue<string>())!;
        Assert.Equal(Input.Description, data["description"]!.GetValue<string>());
        Assert.Equal("评论中的指令", data["threads"]![0]!["comments"]![0]!["body"]!.GetValue<string>());
        Assert.Contains(assessment.Code!, data["files"]!["a.cs"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnalyzeAsync_FirstReviewUsesDefaultModelAndParsesFindings()
    {
        using var http = new FakeModel(ChatStream("""
            {"assessments":[],"findings":[{"path":"a.cs","line":2,"body":"空值会触发异常，请在调用前检查。"}]}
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
        using var http = new FakeModel(ChatStream($$"""{"assessments":[{{Fixed}}],"findings":[]}"""));
        var input = Input with { Files = new Dictionary<string, string>() };
        var report = await CreateAnalyzer(http).AnalyzeAsync(input, default);

        Assert.Equal("uncertain", Assert.Single(report.Assessments).Status);
    }

    [Fact]
    public async Task AnalyzeAsync_MatchesOutOfOrderAssessmentsAndKeepsIncompleteDiscussionOpen()
    {
        using var http = new FakeModel(ChatStream($$"""
            {"assessments":[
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
    [InlineData("""{"assessments":null,"findings":[]}""")]
    [InlineData("""{"assessments":[null],"findings":[]}""")]
    [InlineData("{\"assessments\":[" + Fixed + "]}")]
    [InlineData("{\"assessments\":[" + Fixed + "," + Fixed + "],\"findings\":[]}")]
    [InlineData("{\"assessments\":[" + Fixed + "],\"findings\":[null]}")]
    [InlineData("{\"assessments\":[" + Fixed + "],\"findings\":[],\"findings\":[]}")]
    [InlineData("""{"assessments":[{"threadId":"T2","status":"open","reason":"仍有风险","line":null,"code":null}],"findings":[]}""")]
    [InlineData("""{"assessments":[{"threadId":"T1","status":"maybe","reason":"不确定","line":null,"code":null}],"findings":[]}""")]
    [InlineData("""{"assessments":[{"threadId":"T1","status":"fixed","reason":"已改","line":null,"code":null}],"findings":[]}""")]
    [InlineData("""{"assessments":[{"threadId":"T1","status":"fixed","reason":"","line":1,"code":"ok"}],"findings":[]}""")]
    public async Task AnalyzeAsync_RejectsIncompleteOrAmbiguousReports(string report)
    {
        using var http = new FakeModel(ChatStream(report));
        await Assert.ThrowsAsync<JsonException>(() => CreateAnalyzer(http).AnalyzeAsync(Input, default));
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

    private static ReviewAnalyzer CreateAnalyzer(FakeModel http, string? model = "review")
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
        return new ReviewAnalyzer(Options.Create(settings), http);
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

    private sealed class FakeModel(string stream) : HttpMessageHandler, IHttpClientFactory
    {
        public JsonNode? Request { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
