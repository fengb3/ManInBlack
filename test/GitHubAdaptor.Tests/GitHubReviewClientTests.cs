using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using GitHubAdaptor.Models;
using GitHubAdaptor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GitHubAdaptor.Tests;

public class GitHubReviewClientTests
{
    private static readonly ReviewTarget Target = new(123, "owner/repo", 42, new string('a', 40));

    [Fact]
    public async Task GetBotLoginAsync_RequiresMatchingAppIdAndNonemptySlug()
    {
        // 只签发本次测试用的 JWT，所有请求都由内存中的处理器接收。
        using var key = RSA.Create(2048);
        var settings = new GitHubSettings { AppId = 42, PrivateKeyPath = Path.GetTempFileName() };
        try
        {
            await File.WriteAllTextAsync(settings.PrivateKeyPath, key.ExportPkcs8PrivateKeyPem());
            var responses = new Queue<HttpResponseMessage>([
                Json(new { id = 42, slug = "reviewer" }),
                Json(new { id = 41, slug = "reviewer" }),
                Json(new { id = 42 }),
                Json(new { slug = "reviewer" }),
                new(HttpStatusCode.Forbidden)
            ]);
            using var http = new FakeHttp(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("https://api.github.com/app", request.RequestUri!.AbsoluteUri);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                return Task.FromResult(responses.Dequeue());
            });
            var service = new GitHubAppTokenService(settings, http, NullLogger<GitHubAppTokenService>.Instance);
            Assert.Equal("reviewer[bot]", await service.GetBotLoginAsync(default));
            for (var i = 0; i < 4; i++)
                Assert.Null(await service.GetBotLoginAsync(default));
            Assert.Empty(responses);
        }
        finally
        {
            File.Delete(settings.PrivateKeyPath);
        }
    }

    [Fact]
    public async Task GetSnapshotAsync_ReadsAllPagesAndIdentifiesOnlyAuthenticatedBot()
    {
        var calls = 0;
        var client = CreateClient(async request =>
        {
            Assert.Equal("/graphql", request.RequestUri!.AbsolutePath);
            var input = await ReadJsonAsync(request);
            var cursor = input.GetProperty("variables").GetProperty("after").GetString();
            if (++calls == 1)
            {
                Assert.Null(cursor);
                return SnapshotPage(true, Thread("closed", resolved: true), Thread("own"));
            }

            Assert.Equal("next", cursor);
            return SnapshotPage(false, Thread("reply", reply: true), Thread("partial", moreComments: true));
        });

        var snapshot = await client.GetSnapshotAsync(Target, default);

        Assert.Equal(2, calls);
        Assert.True(snapshot.IsOpen);
        Assert.False(snapshot.IsDraft);
        Assert.Equal(Target.HeadSha, snapshot.HeadSha);
        Assert.Equal("reviewer[bot]", snapshot.BotLogin);
        Assert.Equal("本应用的评审", Assert.Single(snapshot.BotReviewBodies));
        Assert.Equal(["own", "reply", "partial"], snapshot.Threads.Select(t => t.Id));
        var thread = snapshot.Threads[0];
        Assert.Equal("RIGHT", thread.DiffSide);
        Assert.Equal(5, thread.OriginalLine);
        Assert.True(thread.CommentsComplete);
        Assert.True(thread.ViewerCanResolve);
        Assert.Equal(2, thread.Comments.Count);
        Assert.True(thread.Comments[0].IsBot);
        Assert.Equal(snapshot.BotLogin, thread.Comments[0].AuthorLogin);
        Assert.Equal("old", thread.Comments[0].OriginalCommit);
        Assert.False(thread.Comments[1].IsBot);
        Assert.False(snapshot.Threads[1].CommentsComplete);
        Assert.False(snapshot.Threads[2].CommentsComplete);
    }

    [Fact]
    public async Task GetSnapshotAsync_UnknownIdentity_DoesNotClaimBotReviews()
    {
        var client = CreateClient(_ => Task.FromResult(SnapshotPage(false, Thread("one"))), botLogin: null);
        var snapshot = await client.GetSnapshotAsync(Target, default);
        Assert.Null(snapshot.BotLogin);
        Assert.Empty(snapshot.BotReviewBodies);
    }

    [Fact]
    public async Task GetSnapshotAsync_RejectsVersionChangeBetweenPages()
    {
        var page = 0;
        var client = CreateClient(_ => Task.FromResult(++page == 1
            ? SnapshotPage(true, Thread("a"), Thread("b"))
            : SnapshotPage(false, Thread("c"), Thread("d"), head: "changed")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSnapshotAsync(Target, default));
    }

    [Fact]
    public async Task ResolveThreadAsync_RejectsGraphQlErrorsEvenWithPartialData()
    {
        var client = CreateClient(async request =>
        {
            var input = await ReadJsonAsync(request);
            Assert.Equal("abc", input.GetProperty("variables").GetProperty("threadId").GetString());
            return Json(new
            {
                errors = new[] { new { message = "forbidden" } },
                data = new { resolveReviewThread = new { thread = new { id = "abc", isResolved = true } } }
            });
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveThreadAsync(Target, "abc", default));
    }

    [Theory]
    [InlineData("abc", false)]
    [InlineData("other", true)]
    public async Task ResolveThreadAsync_RequiresConfirmationForSameThread(string id, bool isResolved)
    {
        var client = CreateClient(_ => Task.FromResult(Json(new
        {
            data = new { resolveReviewThread = new { thread = new { id, isResolved } } }
        })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ResolveThreadAsync(Target, "abc", default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitReviewAsync_BindsCommentToReviewedCommit(bool hasFindings)
    {
        var calls = 0;
        var client = CreateClient(async request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/repos/owner/repo/pulls/42/reviews", request.RequestUri!.AbsolutePath);
            var input = await ReadJsonAsync(request);
            Assert.Equal(Target.HeadSha, input.GetProperty("commit_id").GetString());
            Assert.Equal("COMMENT", input.GetProperty("event").GetString());
            Assert.Equal("总结", input.GetProperty("body").GetString());
            Assert.Equal(hasFindings, input.TryGetProperty("comments", out var comments));
            if (hasFindings)
            {
                var comment = Assert.Single(comments.EnumerateArray());
                Assert.Equal("src/X.cs", comment.GetProperty("path").GetString());
                Assert.Equal("RIGHT", comment.GetProperty("side").GetString());
                Assert.Equal(6, comment.GetProperty("line").GetInt32());
                Assert.Equal("问题", comment.GetProperty("body").GetString());
            }
            return Json(new { id = 1 });
        });

        await client.SubmitReviewAsync(Target, "总结", hasFindings ? [new("src/X.cs", 6, "问题")] : [], default);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"number\":42}")]
    public async Task GetDiffAsync_RejectsEmptyOrNonDiffResponse(string content)
    {
        var client = CreateClient(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content)
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetDiffAsync(Target, default));
    }

    [Fact]
    public async Task GetDiffAsync_PreservesLargeChanges()
    {
        var diff = "diff --git a/sample b/sample\n" + new string('x', 315000) + "\n+last line";
        var client = CreateClient(request =>
        {
            Assert.Equal("application/vnd.github.diff", Assert.Single(request.Headers.Accept).MediaType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(diff) });
        });
        Assert.Equal(diff, await client.GetDiffAsync(Target, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTreeAsync_ListsOnlyRegularFilesAtReviewedCommit(bool truncated)
    {
        var client = CreateClient(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"https://api.github.com/repos/owner/repo/git/trees/{Target.HeadSha}?recursive=1",
                request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Json(new
            {
                truncated,
                tree = new[]
                {
                    new { path = "src/入口.cs", type = "blob", mode = "100644" },
                    new { path = "tools/build.sh", type = "blob", mode = "100755" },
                    new { path = "src", type = "tree", mode = "040000" },
                    new { path = "dependency", type = "commit", mode = "160000" },
                    new { path = "link.cs", type = "blob", mode = "120000" },
                    new { path = "unknown", type = "blob", mode = "000000" },
                    new { path = "other", type = "commit", mode = "100644" },
                    new { path = "../outside", type = "blob", mode = "100644" },
                    new { path = "/absolute", type = "blob", mode = "100644" },
                    new { path = "dir\\file", type = "blob", mode = "100644" },
                    new { path = "dir//file", type = "blob", mode = "100644" },
                    new { path = "dir\nfile", type = "blob", mode = "100644" }
                }
            }));
        });

        var result = await client.GetTreeAsync(Target, default);

        Assert.Equal(["src/入口.cs", "tools/build.sh"], result.Paths);
        Assert.Equal(truncated, result.Truncated);
    }

    [Fact]
    public async Task GetTreeAsync_RefusesUnpinnedRevisionBeforeRequest()
    {
        var client = CreateClient(_ => throw new InvalidOperationException("不应发出请求"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetTreeAsync(Target with { HeadSha = "main" }, default));
    }

    [Fact]
    public async Task GetTreeAsync_DoesNotReportFailedReadAsEmptyRepository()
    {
        var client = CreateClient(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetTreeAsync(Target, default));
    }

    [Fact]
    public async Task GetFileAsync_UsesExactCommitAndEncodesEachPathSegment()
    {
        var client = CreateClient(request =>
        {
            Assert.Equal($"/repos/owner/repo/contents/src/a%23b%3F.cs?ref={Target.HeadSha}",
                request.RequestUri!.PathAndQuery);
            return Task.FromResult(Json(new { type = "file", path = "src/a#b?.cs", encoding = "base64", content = "YWJj" }));
        });

        Assert.Equal("abc", await client.GetFileAsync(Target, "src/a#b?.cs", default));
    }

    [Theory]
    [InlineData("../pulls")]
    [InlineData("x/../a.cs")]
    [InlineData("/abs")]
    [InlineData("dir\\file")]
    [InlineData("dir\nfile")]
    [InlineData("C:/file")]
    public async Task GetFileAsync_RejectsUnsafePathsLocally(string path)
    {
        var client = CreateClient(_ => throw new InvalidOperationException("不应发出请求"));
        Assert.Null(await client.GetFileAsync(Target, path, default));
    }

    [Theory]
    [InlineData(3, 5)]
    [InlineData(1048577, 1048577)]
    public async Task GetFileAsync_RejectsIncompleteOrOversizedContent(int bytes, int size)
    {
        string content = Convert.ToBase64String(Enumerable.Repeat((byte)'a', bytes).ToArray());
        var client = CreateClient(_ => Task.FromResult(Json(new
        {
            type = "file", path = "src/X.cs", encoding = "base64", size, content
        })));

        Assert.Null(await client.GetFileAsync(Target, "src/X.cs", default));
    }

    private static object Thread(string id, bool resolved = false, bool reply = false, bool moreComments = false)
        => new
        {
            id, isResolved = resolved, path = "src/X.cs", line = 6, originalLine = 5, diffSide = "RIGHT",
            viewerCanResolve = true, isOutdated = false,
            comments = new
            {
                pageInfo = new { hasNextPage = moreComments },
                totalCount = moreComments ? 51 : 2,
                nodes = new object[]
                {
                    new
                    {
                        id = "c1", author = new { __typename = "Bot", login = "reviewer" },
                        body = "问题", originalCommit = new { oid = "old" }, diffHunk = "@@", updatedAt = "v1",
                        replyTo = reply ? new { id = "other" } : null
                    },
                    new
                    {
                        id = "c2", author = new { __typename = "User", login = "member" },
                        body = "回复", originalCommit = new { oid = "old" }, diffHunk = "@@", updatedAt = "v2",
                        replyTo = new { id = "c1" }
                    }
                }
            }
        };

    private static HttpResponseMessage SnapshotPage(bool more, object first, object? second = null, string? head = null)
    {
        var pullRequest = new
        {
            headRefOid = head ?? Target.HeadSha, baseRefOid = "base", state = "OPEN", isDraft = false, updatedAt = "now",
            reviews = new
            {
                nodes = new[]
                {
                    new { author = new { __typename = "Bot", login = "reviewer" }, body = "本应用的评审" },
                    new { author = new { __typename = "User", login = "reviewer" }, body = "人类" },
                    new { author = new { __typename = "Bot", login = "another[bot]" }, body = "其他机器人" }
                }
            },
            reviewThreads = new
            {
                totalCount = second is null ? 1 : 4, pageInfo = new { hasNextPage = more, endCursor = "next" },
                nodes = second is null ? new[] { first } : new[] { first, second }
            }
        };
        return Json(new { data = new { repository = new { pullRequest } } });
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static async Task<JsonElement> ReadJsonAsync(HttpRequestMessage request)
        => await request.Content!.ReadFromJsonAsync<JsonElement>();

    private static GitHubReviewClient CreateClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond,
        string? botLogin = "reviewer[bot]") => new(new FakeHttp(respond, botLogin));

    private sealed class FakeHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, string? login = null)
        : HttpMessageHandler, IGitHubCredentials, IHttpClientFactory
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => respond(request);

        public Task<string?> GetBotLoginAsync(CancellationToken ct) => Task.FromResult(login);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        public Task<HttpClient> CreateInstallationClientAsync(long installationId, CancellationToken ct)
        {
            Assert.Equal(Target.InstallationId, installationId);
            return Task.FromResult(new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://api.github.com/") });
        }
    }
}
