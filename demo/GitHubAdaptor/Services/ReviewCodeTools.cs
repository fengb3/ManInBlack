using GitHubAdaptor.Models;
using Microsoft.Extensions.AI;

namespace GitHubAdaptor.Services;

/// <summary>每次评审单独创建。工具参数不包含安装实例、仓库、提交或任意 URL。</summary>
internal sealed class ReviewCodeTools(IGitHubReviewClient github, ReviewInput input)
{
    private const int MaxFiles = 32;
    private const int MaxChars = 8000;
    private const int SearchPageSize = 12;
    private readonly Dictionary<string, string?> _files = new(StringComparer.Ordinal);
    private RepositoryTree? _tree;

    public int FileRequests => _files.Count;

    public IList<AITool> CreateTools() =>
    [
        AIFunctionFactory.Create(ListFilesAsync, "list_files",
            "列出当前提交的普通文件。filter 是路径中的任意片段，忽略大小写；offset 从 0 开始，按匹配路径分页。"),
        AIFunctionFactory.Create(ReadFileAsync, "read_file",
            "按仓库相对路径读取当前提交的代码。startLine 从 1 开始，lineCount 最多 200。返回 行号|内容。"),
        AIFunctionFactory.Create(SearchCodeAsync, "search_code",
            "在当前提交查找 query 字面量，区分大小写。用 pathFilter 路径片段限定目录、文件名或扩展名。每页最多查 12 个文件，offset 为匹配路径偏移。")
    ];

    private async Task<RepositoryTree> TreeAsync(CancellationToken ct) =>
        _tree ??= await github.GetTreeAsync(input.Target, ct);

    private async Task<string?> LoadAsync(string path, CancellationToken ct)
    {
        if (input.Files.TryGetValue(path, out var known)) return known;
        if (_files.TryGetValue(path, out var cached)) return cached;
        if (_files.Count >= MaxFiles) return null;
        return _files[path] = await github.GetFileAsync(input.Target, path, ct);
    }

    private Task<string> ListFilesAsync(CancellationToken ct, string filter = "", int offset = 0) =>
        BrowseAsync(filter, offset, null, ct);

    private async Task<string> ReadFileAsync(string path, CancellationToken ct, int startLine = 1, int lineCount = 120)
    {
        if (startLine < 1 || lineCount < 1)
            return "行号和行数应从 1 开始。";

        var tree = await TreeAsync(ct);
        if (!tree.Paths.Contains(path, StringComparer.Ordinal))
            return tree.Truncated ? "文件树已截断，未找到该普通文件。" : "当前提交未找到该普通文件。";
        if (await LoadAsync(path, ct) is not { } file)
            return "无法读取文件，可能超出文件大小或查询上限、为二进制文件或缺少权限。";

        using var reader = new StringReader(file);
        var result = new StringBuilder();
        for (var n = 1; reader.ReadLine() is { } line; n++)
        {
            if (n < startLine) continue;
            if (n - startLine >= Math.Min(lineCount, 200) || result.Length >= MaxChars)
            {
                result.Append($"后续行未显示，可从第 {n} 行继续读取。");
                break;
            }
            result.Append(n).Append('|').AppendLine(line);
        }
        return result.Length == 0 ? "文件为空或起始行超出文件范围。" : result.ToString();
    }

    private Task<string> SearchCodeAsync(string query, CancellationToken ct, string pathFilter = "", int offset = 0) =>
        string.IsNullOrWhiteSpace(query)
            ? Task.FromResult("请提供要查找的代码或符号名。")
            : BrowseAsync(pathFilter, offset, query, ct);

    private async Task<string> BrowseAsync(string? filter, int offset, string? query, CancellationToken ct)
    {
        if (offset < 0) return "offset 不能为负数。";
        var tree = await TreeAsync(ct);
        var limit = query is null ? 100 : SearchPageSize;
        var paths = tree.Paths.Where(p => p.Contains(filter ?? "", StringComparison.OrdinalIgnoreCase))
            .Skip(offset).Take(limit + 1).ToArray();
        var result = new StringBuilder();
        var count = 0;
        foreach (var path in paths.Take(limit))
        {
            var previous = result.Length;
            if (query is null)
                result.AppendLine(path);
            else if (await LoadAsync(path, ct) is { } file)
                AppendMatches(result, path, file, query);
            else
                result.AppendLine($"无法读取 {path}，未检查此文件。");

            // 留出分页提示的位置。整条路径或匹配结果放不下时，下一页从该文件开始。
            // 单个文件就占满一页时仍需前进，并明确提示输出截断。
            if (previous > 0 && result.Length > MaxChars - 100)
            {
                result.Length = previous;
                break;
            }
            count++;
            if (result.Length >= MaxChars - 100) break;
        }

        var more = count < paths.Length ? $"下一页 offset={offset + count}。" : "";
        var partial = tree.Truncated ? "文件树已截断，未列入的文件无法检查。" : "";
        var scope = $"本页范围为 {count} 个文件。{more}{partial}\n";
        return scope + (result.Length == 0 ? "本页没有匹配结果。" : result.ToString());
    }

    private static void AppendMatches(StringBuilder result, string path, string file, string query)
    {
        using var reader = new StringReader(file);
        for (var n = 1; reader.ReadLine() is { } line; n++)
        {
            if (!line.Contains(query, StringComparison.Ordinal)) continue;
            result.Append(path).Append(':').Append(n).Append('|').AppendLine(line);
            if (result.Length >= MaxChars) break;
        }
    }

    public static async Task<string> InvokeAsync(AIFunction function, FunctionCallContent request, CancellationToken ct)
    {
        try
        {
            var value = await function.InvokeAsync(new AIFunctionArguments(request.Arguments), ct);
            return LimitResult(value?.ToString() ?? "没有结果。");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException or ArgumentException)
        {
            return "本次查询失败，请检查参数或在评审中说明未核查的范围。";
        }
    }

    private static string LimitResult(string text)
    {
        if (text.Length <= MaxChars) return text;
        var end = char.IsHighSurrogate(text[MaxChars - 1]) ? MaxChars - 1 : MaxChars;
        return text[..end] + "\n结果已截断，请缩小范围。";
    }
}
