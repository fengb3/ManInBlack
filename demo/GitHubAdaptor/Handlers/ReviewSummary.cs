using System.Text.RegularExpressions;
using GitHubAdaptor.Models;

namespace GitHubAdaptor.Handlers;

internal sealed record ReviewSummary(string Body, IReadOnlyList<InlineComment> Comments)
{
    public static ReviewSummary Create(ReviewInput input, ReviewReport report, IReadOnlySet<string> resolved)
    {
        var comments = new List<InlineComment>();
        var added = AddedLines(input.Diff);
        var locations = input.Threads.Select(t => (t.Path, t.Line)).ToHashSet();
        var messages = input.Threads.SelectMany(t => t.Comments.Select(c => (t.Path, Normalize(c.Body)))).ToHashSet();
        var unlocated = 0;
        foreach (var finding in report.Findings)
        {
            var key = (finding.Path, Normalize(finding.Body));
            if (locations.Contains((finding.Path, finding.Line)) || messages.Contains(key))
                continue;
            if (!added.Contains((finding.Path, finding.Line)))
            {
                unlocated++;
                continue;
            }
            locations.Add((finding.Path, finding.Line));
            messages.Add(key);
            comments.Add(finding with { Body = PlainText(finding.Body) });
        }

        var summary = new StringBuilder();
        var mode = input.Action == "synchronize" ? "复审" : "初审";
        summary.AppendLine($"### {mode} · `{input.HeadSha[..7]}`").AppendLine();
        if (comments.Count > 0)
            summary.AppendLine($"发现 {comments.Count} 个新问题，具体建议见行内评论。");
        if (unlocated > 0)
            summary.AppendLine($"另有 {unlocated} 条分析结果无法定位到新增行，请人工核查。");
        if (comments.Count == 0 && unlocated == 0)
            summary.AppendLine("未发现新的可操作问题。");

        var byId = report.Assessments.ToDictionary(a => a.ThreadId);
        if (input.Threads.Count > 0)
            summary.AppendLine().AppendLine("**已有讨论**").AppendLine();
        foreach (var thread in input.Threads)
        {
            var assessment = byId[thread.Id];
            var closed = resolved.Contains(thread.Id);
            var line = closed ? assessment.Line : thread.Line;
            var position = line is null ? "" : $":{line}";
            var decision = closed ? "已解决" : assessment.Status switch
            {
                "open" => "仍需修复",
                "fixed" => "保留讨论，需人工确认",
                _ => "证据不足，需人工核查"
            };
            summary.AppendLine($"- {decision} · `{PlainText(thread.Path)}{position}` — {PlainText(assessment.Reason)}");
        }

        return new(summary.ToString(), comments);
    }

    private static string Normalize(string body) =>
        string.Concat(body.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    // 禁止借模型输出伪造评审标记、触发提及或注入额外的 Markdown 段落。
    private static string PlainText(string value) => value.ReplaceLineEndings(" ").Trim()
        .Replace("@", "@\u200b").Replace("<", "&lt;");

    /// <summary>解析统一差异中新增行在新文件的位置，只允许在这些行上提交 RIGHT 评论。</summary>
    private static HashSet<(string Path, int Line)> AddedLines(string diff)
    {
        HashSet<(string, int)> added = [];
        string? path = null;
        int? number = null;
        using var reader = new StringReader(diff);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                path = null;
                number = null;
            }
            else if (number is null && line.StartsWith("+++ b/", StringComparison.Ordinal))
                path = line[6..].TrimEnd('\t');
            else if (path is not null && line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"^@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@");
                number = int.TryParse(match.Groups[1].Value, out var start) ? start : null;
            }
            else if (path is not null && number is not null)
            {
                if (line.StartsWith('+')) added.Add((path, number.Value));
                if (line.StartsWith('+') || line.StartsWith(' ')) number++;
            }
        }
        return added;
    }
}
