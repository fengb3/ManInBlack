using GitHubAdaptor.Models;
using GitHubAdaptor.Webhook;
using ManInBlack.AI;
using ManInBlack.AI.Configuration;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddManInBlackSettings();

var githubSettings = new GitHubSettings();
builder.Configuration.GetSection("GitHub").Bind(githubSettings);

builder.Services.AddSerilog(loggerConfig => loggerConfig.ReadFrom.Configuration(builder.Configuration));
builder.Services.AddSingleton(githubSettings);
builder.Services.AddManInBlack().UseConfiguration(builder.Configuration);
// 评审只使用聊天客户端，避免启动共享配置中与评审无关的 MCP 服务。
builder.Services.PostConfigure<ManInBlackSettings>(settings => settings.McpServers.Clear());

var app = builder.Build();

app.UseMiddleware<GitHubWebhookMiddleware>();

app.MapPost(githubSettings.WebhookEndpoint, (
    HttpContext context,
    GitHubEventDispatcher dispatcher) =>
{
    var body = (string)context.Items["RawBody"]!;
    var eventType = context.Request.Headers["X-GitHub-Event"].FirstOrDefault() ?? "";

    _ = Task.Run(async () =>
    {
        try
        {
            await dispatcher.DispatchAsync(eventType, body, app.Lifetime.ApplicationStopping);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "处理 GitHub 事件失败，event: {EventType}", eventType);
        }
    });

    return Results.Ok();
});

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.Run();
