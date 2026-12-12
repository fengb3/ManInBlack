using System.Security.Cryptography;
using System.Text;
using GitHubAdaptor.Handlers;
using GitHubAdaptor.Models;
using GitHubAdaptor.Webhook;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GitHubAdaptor.Tests;

public class GitHubEventDispatcherTests
{
    private readonly RecordingHandler _handler = new();
    private readonly GitHubEventDispatcher _dispatcher;

    public GitHubEventDispatcherTests()
    {
        _dispatcher = new GitHubEventDispatcher(_handler, NullLogger<GitHubEventDispatcher>.Instance);
    }

    [Theory]
    [InlineData("test-secret", "test-secret", 200)]
    [InlineData("test-secret", "wrong-secret", 401)]
    [InlineData("", "", 401)]
    public async Task Webhook_RequiresConfiguredSecretAndValidSignature(string secret, string signingKey, int status)
    {
        var settings = new GitHubSettings { WebhookSecret = secret };
        var context = new DefaultHttpContext();
        context.Request.Path = settings.WebhookEndpoint;
        var body = """{ "action": "synchronize", "pull_request": { "draft": false } }"""u8.ToArray();
        context.Request.Body = new MemoryStream(body);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), body);
        context.Request.Headers["X-Hub-Signature-256"] = $"sha256={Convert.ToHexStringLower(hash)}";
        var middleware = new GitHubWebhookMiddleware(
            ctx => _dispatcher.DispatchAsync("pull_request", (string)ctx.Items["RawBody"]!),
            settings, NullLogger<GitHubWebhookMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(status == 200 ? 1 : 0, _handler.Requests.Count);
    }

    [Theory]
    [InlineData("opened")]
    [InlineData("synchronize")]
    [InlineData("ready_for_review")]
    public async Task DispatchAsync_NonDraftPullRequest_TriggersOneReview(string action)
    {
        var body = $$"""
            {
              "action": "{{action}}",
              "number": 42,
              "pull_request": { "draft": false },
              "repository": { "full_name": "owner/repo" },
              "installation": { "id": 123 }
            }
            """;

        await _dispatcher.DispatchAsync("pull_request", body);

        var payload = Assert.Single(_handler.Requests);
        Assert.Equal(action, payload.Action);
        Assert.Equal(42, payload.Number);
        Assert.Equal("owner/repo", payload.Repository?.FullName);
    }

    [Theory]
    [InlineData("opened")]
    [InlineData("synchronize")]
    [InlineData("ready_for_review")]
    public async Task DispatchAsync_DraftPullRequest_SkipsReview(string action)
    {
        var body = $$"""{ "action": "{{action}}", "pull_request": { "draft": true } }""";

        await _dispatcher.DispatchAsync("pull_request", body);

        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("reopened")]
    [InlineData("closed")]
    [InlineData("edited")]
    [InlineData("converted_to_draft")]
    public async Task DispatchAsync_OtherActions_SkipReview(string action)
    {
        var body = $$"""{ "action": "{{action}}", "pull_request": { "draft": false } }""";

        await _dispatcher.DispatchAsync("pull_request", body);

        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("issues", """{ "action": "opened", "issue": { "number": 42 } }""")]
    [InlineData("issue_comment", """{ "action": "created" }""")]
    [InlineData("push", """{ "action": "opened", "pull_request": { "draft": false } }""")]
    [InlineData("pull_request", """{ "action": "opened" }""")]
    [InlineData("pull_request", """{ "action": "opened", "pull_request": {} }""")]
    [InlineData("pull_request", """{ "action": "opened", "pull_request": { "draft": null } }""")]
    public async Task DispatchAsync_NonPullRequestOrUnknownDraftStatus_SkipsReview(string eventType, string body)
    {
        await _dispatcher.DispatchAsync(eventType, body);

        Assert.Empty(_handler.Requests);
    }

    private sealed class RecordingHandler : IPullRequestHandler
    {
        public List<PullRequestPayload> Requests { get; } = [];

        public Task HandleAsync(PullRequestPayload payload, CancellationToken ct = default)
        {
            Requests.Add(payload);
            return Task.CompletedTask;
        }
    }
}
