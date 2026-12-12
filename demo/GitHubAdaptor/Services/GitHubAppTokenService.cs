using ManInBlack.AI.Abstraction.Attributes;
using GitHubAdaptor.Models;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace GitHubAdaptor.Services;

public interface IGitHubCredentials
{
    Task<HttpClient> CreateInstallationClientAsync(long installationId, CancellationToken ct);
    Task<string?> GetBotLoginAsync(CancellationToken ct);
}

[ServiceRegister.Singleton.As<IGitHubCredentials>]
public class GitHubAppTokenService(
    GitHubSettings settings,
    IHttpClientFactory httpClientFactory,
    ILogger<GitHubAppTokenService> logger) : IGitHubCredentials
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<long, (string Token, DateTime ExpiresAt)> _tokenCache = [];

    public async Task<HttpClient> CreateInstallationClientAsync(long installationId, CancellationToken ct)
        => CreateClient(await GetInstallationTokenAsync(installationId, ct));

    public async Task<string?> GetBotLoginAsync(CancellationToken ct)
    {
        try
        {
            // 用 App 自己的 JWT 确认身份，不信任 Webhook、评论或模型给出的机器人名称。
            using var client = CreateClient(GenerateJwt());
            var app = await client.GetFromJsonAsync<JsonElement>("app", ct);
            if (settings.AppId > 0 && app.TryGetProperty("id", out var id) && id.TryGetInt64(out var appId)
                && appId == settings.AppId && app.TryGetProperty("slug", out var slug)
                && !string.IsNullOrWhiteSpace(slug.GetString()))
                return $"{slug.GetString()}[bot]";

            logger.LogWarning("GitHub App 身份不匹配或缺少 slug，跳过自动解决讨论");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException
                or IOException or CryptographicException or ArgumentException)
        {
            logger.LogWarning(ex, "无法确认 GitHub App 身份，跳过自动解决讨论");
        }

        return null;
    }

    public async Task<string> GetInstallationTokenAsync(long installationId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_tokenCache.TryGetValue(installationId, out var cached) && DateTime.UtcNow < cached.ExpiresAt)
                return cached.Token;

            var jwt = GenerateJwt();
            var token = await ExchangeInstallationTokenAsync(jwt, installationId, ct);

            _tokenCache[installationId] = (token, DateTime.UtcNow.AddMinutes(55));

            logger.LogInformation("获取 installation token 成功，installation_id: {InstallationId}", installationId);
            return token;
        }
        finally
        {
            _lock.Release();
        }
    }

    private string GenerateJwt()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = $"{{\"iat\":{now - 60},\"exp\":{now + 600},\"iss\":\"{settings.AppId}\"}}";
        var header = "{\"alg\":\"RS256\",\"typ\":\"JWT\"}";

        var headerBytes = Encoding.UTF8.GetBytes(header);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var message = $"{Base64UrlUrlEncode(headerBytes)}.{Base64UrlUrlEncode(payloadBytes)}";

        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(settings.PrivateKeyPath));

        var signature = rsa.SignData(
            Encoding.UTF8.GetBytes(message),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        return $"{message}.{Base64UrlUrlEncode(signature)}";
    }

    private HttpClient CreateClient(string token)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri("https://api.github.com/");
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GitHubAdaptor", "1.0"));
        return client;
    }

    private async Task<string> ExchangeInstallationTokenAsync(string jwt, long installationId, CancellationToken ct)
    {
        using var client = CreateClient(jwt);
        using var response = await client.PostAsync($"app/installations/{installationId}/access_tokens", null, ct);

        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("GitHub API 未返回 token");
    }

    private static string Base64UrlUrlEncode(byte[] data)
    {
        return Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
