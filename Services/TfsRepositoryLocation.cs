namespace MergeFor.Services;

using System.Text;

/// <summary>
/// Azure DevOps / TFS 仓库地址的解析结果。
/// 用于替代早期"按 '/' 切分取最后一段当仓库名"的做法——那样无法识别 project 段，
/// 拼出的 `{collection}/{repo}/_git/{repo}` 并不是合法的 Azure DevOps Git 地址。
/// </summary>
public sealed class TfsRepositoryLocation
{
    private TfsRepositoryLocation(
        string cloneUrl,
        string collectionUrl,
        string project,
        string repository,
        string cacheKey)
    {
        CloneUrl = cloneUrl;
        CollectionUrl = collectionUrl;
        Project = project;
        Repository = repository;
        CacheKey = cacheKey;
    }

    /// <summary>
    /// 可直接用于 git clone 的 HTTPS 地址，形如
    /// https://dev.azure.com/{org}/{project}/_git/{repo}。
    /// </summary>
    public string CloneUrl { get; }

    /// <summary>
    /// 集合（organization / collection）根地址，用于调用 REST API，
    /// 例如 {CollectionUrl}/_apis/projects。
    /// </summary>
    public string CollectionUrl { get; }

    /// <summary>项目名（已 URL 解码，便于展示）。</summary>
    public string Project { get; }

    /// <summary>仓库名（已 URL 解码，便于展示）。</summary>
    public string Repository { get; }

    /// <summary>用于派生本地缓存目录的稳定标识。</summary>
    public string CacheKey { get; }

    /// <summary>
    /// 解析用户填写的仓库地址。支持以下常见形式：
    /// - https://dev.azure.com/{org}/{project}/_git/{repo}
    /// - https://{org}.visualstudio.com/{project}/_git/{repo}            （旧版）
    /// - https://{org}.visualstudio.com/DefaultCollection/{project}/_git/{repo}
    /// - https://{server}/{collection}/{project}/_git/{repo}             （本地 TFS）
    /// - git@ssh.dev.azure.com:v3/{org}/{project}/{repo}                 （SSH）
    /// 地址中可带查询串（如 ?path=...）、结尾斜杠或 .git 后缀。
    /// </summary>
    public static bool TryParse(string? rawUrl, out TfsRepositoryLocation? location, out string? error)
    {
        location = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "仓库地址为空";
            return false;
        }

        var raw = rawUrl.Trim();

        // 去掉查询串与片段：用户经常直接粘贴浏览器地址栏里的仓库页面链接
        var cut = raw.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            raw = raw[..cut];
        }

        // SSH 形式：git@ssh.dev.azure.com:v3/{org}/{project}/{repo}
        if (raw.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseSsh(raw, out location, out error);
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            error = "仓库地址必须是 http/https URL（或 git@ssh 形式）";
            return false;
        }

        // 保留原始编码的分段用于重建 URL，同时保留解码值用于展示
        var encoded = SplitSegments(uri.AbsolutePath);
        if (encoded.Count == 0)
        {
            error = "仓库地址缺少路径部分";
            return false;
        }

        // 定位 _git 段：它的前一段是 project，后一段是 repo
        var gitIndex = encoded.FindIndex(s => string.Equals(s, "_git", StringComparison.OrdinalIgnoreCase));
        if (gitIndex < 0)
        {
            error = "地址中未找到 _git 段，请填写仓库地址（形如 https://dev.azure.com/{组织}/{项目}/_git/{仓库}）";
            return false;
        }

        if (gitIndex == 0)
        {
            error = "_git 之前缺少项目名";
            return false;
        }

        if (gitIndex + 1 >= encoded.Count)
        {
            error = "_git 之后缺少仓库名";
            return false;
        }

        var projectSegment = encoded[gitIndex - 1];
        var repoSegment = encoded[gitIndex + 1];

        // 仓库名可能带 .git 后缀
        if (repoSegment.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repoSegment = repoSegment[..^4];
        }

        if (repoSegment.Length == 0)
        {
            error = "_git 之后缺少仓库名";
            return false;
        }

        // 集合地址 = scheme://host[:port] + project 之前的所有路径段
        var collectionPath = string.Join('/', encoded.Take(gitIndex - 1));
        var origin = $"{uri.Scheme}://{uri.Authority}";
        var collectionUrl = collectionPath.Length == 0 ? origin : $"{origin}/{collectionPath}";

        // 克隆地址 = 集合地址 + /project/_git/repo
        var cloneUrl = $"{collectionUrl}/{projectSegment}/_git/{repoSegment}";

        var projectName = SafeUnescape(projectSegment);
        var repoName = SafeUnescape(repoSegment);

        location = new TfsRepositoryLocation(
            cloneUrl,
            collectionUrl,
            projectName,
            repoName,
            // 缓存键统一小写，避免大小写差异产生重复克隆
            cloneUrl.ToLowerInvariant());

        return true;
    }

    /// <summary>
    /// 解析 Azure DevOps SSH 地址：git@ssh.dev.azure.com:v3/{org}/{project}/{repo}
    /// 同时给出对应的 HTTPS 克隆地址，便于统一走 PAT 认证。
    /// </summary>
    private static bool TryParseSsh(string raw, out TfsRepositoryLocation? location, out string? error)
    {
        location = null;
        error = null;

        var colon = raw.IndexOf(':');
        if (colon <= 0 || colon + 1 >= raw.Length)
        {
            error = "SSH 地址格式不正确";
            return false;
        }

        var path = raw[(colon + 1)..];
        var segments = SplitSegments(path);

        // 期望 v3/{org}/{project}/{repo}
        var v3Index = segments.FindIndex(s => string.Equals(s, "v3", StringComparison.OrdinalIgnoreCase));
        if (v3Index < 0 || segments.Count < v3Index + 4)
        {
            error = "SSH 地址应形如 git@ssh.dev.azure.com:v3/{组织}/{项目}/{仓库}";
            return false;
        }

        var org = segments[v3Index + 1];
        var project = segments[v3Index + 2];
        var repo = segments[v3Index + 3];
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repo = repo[..^4];
        }

        var collectionUrl = $"https://dev.azure.com/{org}";
        var cloneUrl = $"{collectionUrl}/{project}/_git/{repo}";

        location = new TfsRepositoryLocation(
            cloneUrl,
            collectionUrl,
            SafeUnescape(project),
            SafeUnescape(repo),
            cloneUrl.ToLowerInvariant());

        return true;
    }

    /// <summary>
    /// 按 '/' 切分并去掉空段（处理结尾斜杠与重复斜杠）。
    /// 保留原始编码形式，避免重建 URL 时把 %20 变成空格。
    /// </summary>
    private static List<string> SplitSegments(string path)
    {
        return path
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .ToList();
    }

    private static string SafeUnescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch
        {
            return value;
        }
    }
}
