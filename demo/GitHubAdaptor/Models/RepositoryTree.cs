namespace GitHubAdaptor.Models;

/// <summary>指定提交的普通文件路径。GitHub 截断列表时，未列出的路径仍可能存在。</summary>
public record RepositoryTree(IReadOnlyList<string> Paths, bool Truncated);
