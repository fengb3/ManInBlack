using System.Net.Http.Headers;
using System.Net.Http.Json;
using GitHubAdaptor.Models;
using ManInBlack.AI.Abstraction.Attributes;

namespace GitHubAdaptor.Services;

[ServiceRegister.Singleton.As<IGitHubReviewClient>]
public sealed class GitHubReviewClient(IGitHubCredentials credentials) : IGitHubReviewClient
{
    private const string SnapshotQuery = """
        query($owner: String!, $name: String!, $number: Int!, $after: String, $firstPage: Boolean!) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              headRefOid baseRefOid state isDraft updatedAt
              reviews(last: 100) @include(if: $firstPage) {
                nodes { author { __typename login } body }
              }
              reviewThreads(first: 50, after: $after) {
                totalCount
                pageInfo { hasNextPage endCursor }
                nodes {
                  id path line originalLine diffSide isResolved isOutdated viewerCanResolve
                  comments(first: 50) {
                    totalCount
                    pageInfo { hasNextPage }
                    nodes {
                      id body updatedAt diffHunk originalCommit { oid }
                      author { __typename login }
                      replyTo { id }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    public async Task<ReviewSnapshot> GetSnapshotAsync(ReviewTarget target, CancellationToken ct)
    {
        var (owner, name) = RepositoryParts(target);
        using var client = await credentials.CreateInstallationClientAsync(target.InstallationId, ct);
        var bot = await credentials.GetBotLoginAsync(ct);
        List<ReviewThread> threads = [];
        List<string> reviews = [];
        HashSet<string> seen = [];
        string? after = null;
        (string Head, string Base, bool Open, bool Draft, string Updated, int Count)? version = null;
        while (true)
        {
            var data = await GraphQlAsync(client, SnapshotQuery,
                new { owner, name, number = target.Number, after, firstPage = after is null }, ct);
            var pr = data.GetProperty("repository").GetProperty("pullRequest");
            var connection = pr.GetProperty("reviewThreads");
            var current = (Head: Required(pr, "headRefOid"), Base: Required(pr, "baseRefOid"),
                Open: Required(pr, "state") == "OPEN", Draft: pr.GetProperty("isDraft").GetBoolean(),
                Updated: Required(pr, "updatedAt"), Count: connection.GetProperty("totalCount").GetInt32());
            version ??= current;
            if (version.Value != current)
                throw new InvalidOperationException("读取讨论期间 PR 已变化");

            if (after is null && bot is not null)
            {
                foreach (var review in pr.GetProperty("reviews").GetProperty("nodes").EnumerateArray())
                {
                    var (login, isBot) = Author(review);
                    if (isBot && string.Equals(login, bot, StringComparison.OrdinalIgnoreCase))
                        reviews.Add(review.GetProperty("body").GetString() ?? "");
                }
            }

            var nodes = connection.GetProperty("nodes");
            foreach (var thread in nodes.EnumerateArray())
            {
                var id = Required(thread, "id");
                if (!seen.Add(id))
                    throw new InvalidOperationException("GitHub 返回了重复的讨论分页");
                if (!thread.GetProperty("isResolved").GetBoolean())
                    threads.Add(ReadThread(id, thread));
            }

            var page = connection.GetProperty("pageInfo");
            if (!page.GetProperty("hasNextPage").GetBoolean())
            {
                if (seen.Count != current.Count)
                    throw new InvalidOperationException("GitHub 讨论分页不完整");
                return new(current.Head, current.Base, current.Open, current.Draft, bot, threads, reviews);
            }

            if (nodes.GetArrayLength() == 0 || seen.Count >= current.Count)
                throw new InvalidOperationException("GitHub 讨论分页状态异常");
            after = Required(page, "endCursor");
        }
    }

    private static ReviewThread ReadThread(string id, JsonElement thread)
    {
        var connection = thread.GetProperty("comments");
        var nodes = connection.GetProperty("nodes");
        List<ReviewComment> comments = [];
        foreach (var node in nodes.EnumerateArray())
        {
            var (login, isBot) = Author(node);
            var commit = node.GetProperty("originalCommit");
            comments.Add(new(Required(node, "id"), login, isBot, node.GetProperty("body").GetString() ?? "",
                commit.ValueKind == JsonValueKind.Object ? commit.GetProperty("oid").GetString() : null,
                node.GetProperty("diffHunk").GetString(), node.GetProperty("updatedAt").GetString()));
        }

        // 若根评论不可见或尚有未读取的回复，仅提供上下文，禁止自动解决。
        var complete = comments.Count > 0 && nodes[0].TryGetProperty("replyTo", out var replyTo)
            && replyTo.ValueKind == JsonValueKind.Null
            && !connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean()
            && comments.Count == connection.GetProperty("totalCount").GetInt32();
        return new(id, Required(thread, "path"), thread.GetProperty("line").Deserialize<int?>(),
            thread.GetProperty("originalLine").Deserialize<int?>(), Required(thread, "diffSide"),
            thread.GetProperty("isOutdated").GetBoolean(), thread.GetProperty("viewerCanResolve").GetBoolean(),
            complete, comments);
    }

    private static (string? Login, bool IsBot) Author(JsonElement item)
    {
        if (!item.TryGetProperty("author", out var author) || author.ValueKind != JsonValueKind.Object
            || !author.TryGetProperty("login", out var value) || string.IsNullOrWhiteSpace(value.GetString()))
            return (null, false);

        var login = value.GetString()!;
        var isBot = author.TryGetProperty("__typename", out var type) && type.GetString() == "Bot";
        // GraphQL 的 Bot.login 可能是裸 slug。仅对已确认类型的机器人补齐 REST 登录名后缀。
        if (isBot && !login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
            login += "[bot]";
        return (login, isBot);
    }

    public async Task<string> GetDiffAsync(ReviewTarget target, CancellationToken ct)
    {
        using var client = await credentials.CreateInstallationClientAsync(target.InstallationId, ct);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.diff"));
        var diff = await client.GetStringAsync($"{RepositoryUrl(target)}/pulls/{target.Number}", ct);
        if (!diff.StartsWith("diff --git ", StringComparison.Ordinal))
            throw new InvalidDataException("GitHub 未返回有效的 PR 差异，已停止评审。");
        return diff;
    }

    public async Task<RepositoryTree> GetTreeAsync(ReviewTarget target, CancellationToken ct)
    {
        if (!IsCommitSha(target.HeadSha))
            throw new ArgumentException("查询仓库文件树需要完整的提交 SHA。", nameof(target));

        using var client = await credentials.CreateInstallationClientAsync(target.InstallationId, ct);
        var tree = await client.GetFromJsonAsync<JsonElement>(
            $"{RepositoryUrl(target)}/git/trees/{target.HeadSha}?recursive=1", ct);
        List<string> paths = [];
        foreach (var entry in tree.GetProperty("tree").EnumerateArray())
        {
            // 符号链接也是 blob。只接受普通文件及带可执行位的普通文件，不跟随链接或子模块。
            if (entry.GetProperty("type").ValueEquals("blob")
                && entry.GetProperty("mode").GetString() is "100644" or "100755"
                && entry.GetProperty("path").GetString() is { } path && !path.Split('/').Any(UnsafeSegment))
                paths.Add(path);
        }
        return new(paths, tree.GetProperty("truncated").GetBoolean());
    }

    public async Task<string?> GetFileAsync(ReviewTarget target, string path, CancellationToken ct)
    {
        var parts = path.Split('/');
        if (parts.Any(UnsafeSegment) || !IsCommitSha(target.HeadSha))
            return null;

        var encoded = string.Join('/', parts.Select(Uri.EscapeDataString));
        using var client = await credentials.CreateInstallationClientAsync(target.InstallationId, ct);
        client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.object+json"));
        try
        {
            // 普通 Contents 响应只对不超过 1 MiB 的文件提供完整 Base64 内容。
            using var response = await client.GetAsync($"{RepositoryUrl(target)}/contents/{encoded}?ref={target.HeadSha}", ct);
            if (!response.IsSuccessStatusCode) return null;
            var file = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (file.GetProperty("type").GetString() != "file" || file.GetProperty("path").GetString() != path
                || file.GetProperty("encoding").GetString() != "base64"
                || file.GetProperty("content").GetString() is not { } content)
                return null;
            var bytes = Convert.FromBase64String(content);
            if (bytes.Length > 1024 * 1024 || (file.TryGetProperty("size", out var size) && size.GetInt64() != bytes.Length))
                return null;
            return bytes.Contains((byte)0) ? null : new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or DecoderFallbackException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task SubmitReviewAsync(ReviewTarget target, string body, IReadOnlyList<InlineComment> comments, CancellationToken ct)
    {
        using var client = await credentials.CreateInstallationClientAsync(target.InstallationId, ct);
        var review = new Dictionary<string, object> { ["commit_id"] = target.HeadSha, ["event"] = "COMMENT", ["body"] = body };
        if (comments.Count > 0)
            review["comments"] = comments.Select(c => new { path = c.Path, line = c.Line, side = "RIGHT", body = c.Body });
        using var response = await client.PostAsJsonAsync($"{RepositoryUrl(target)}/pulls/{target.Number}/reviews", review, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ResolveThreadAsync(ReviewTarget target, string threadId, CancellationToken ct)
    {
        const string mutation = """
            mutation($threadId: ID!) {
              resolveReviewThread(input: {threadId: $threadId}) { thread { id isResolved } }
            }
            """;
        using var client = await credentials.CreateInstallationClientAsync(target.InstallationId, ct);
        var data = await GraphQlAsync(client, mutation, new { threadId }, ct);
        var thread = data.GetProperty("resolveReviewThread").GetProperty("thread");
        if (Required(thread, "id") != threadId || !thread.GetProperty("isResolved").GetBoolean())
            throw new InvalidOperationException("GitHub 未确认目标讨论已解决");
    }

    private static async Task<JsonElement> GraphQlAsync(HttpClient client, string query, object variables, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("graphql", new { query, variables }, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (result.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            throw new InvalidOperationException("GitHub GraphQL 返回错误，不能使用部分响应");
        return result.GetProperty("data");
    }

    private static string Required(JsonElement item, string name)
        => item.GetProperty(name).GetString() is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"GitHub 缺少必要字段 {name}");

    private static bool IsCommitSha(string sha) => sha is { Length: 40 } && sha.All(Uri.IsHexDigit);

    private static bool UnsafeSegment(string part) =>
        part is "" or "." or ".." || part.Contains('\\') || part.Any(char.IsControl)
        || (part is [var drive, ':'] && char.IsAsciiLetter(drive));

    private static (string Owner, string Name) RepositoryParts(ReviewTarget target)
    {
        if (target.Repository.Split('/') is not [var owner, var name] || UnsafeSegment(owner) || UnsafeSegment(name))
            throw new ArgumentException("仓库名称应为 owner/repo");
        return (owner, name);
    }

    private static string RepositoryUrl(ReviewTarget target)
    {
        var (owner, name) = RepositoryParts(target);
        return $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}";
    }
}
