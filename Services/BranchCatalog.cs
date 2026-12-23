namespace MergeFor.Services;

using MergeFor.Models;

/// <summary>
/// 分支目录：为配置界面提供可选分支列表。
/// 目标是让用户从真实分支中选择，而不是手写容易拼错的分支名。
///
/// 取数的优先级：
/// 1. 远端实时列表（ls-remote）——最准确，能反映刚新建的分支
/// 2. 本地克隆里已知的分支引用——远端不可达（离线/凭据失效）时仍可用
/// </summary>
public sealed class BranchCatalog
{
    private readonly GitService _gitService;
    private readonly SyncLogService _log;

    public BranchCatalog(GitService gitService, SyncLogService log)
    {
        _gitService = gitService;
        _log = log;
    }

    /// <summary>
    /// 获取分支列表。
    /// </summary>
    /// <param name="profile">当前配置（提供仓库地址、凭据、本地路径）。</param>
    /// <returns>
    /// Success 表示是否至少拿到一份可信来源；
    /// Branches 为排序后的分支名列表；
    /// Source 说明数据来自远端还是本地缓存，便于界面提示用户。
    /// </returns>
    public async Task<(bool Success, List<string> Branches, string Source, string? Error)> GetBranchesAsync(
        SyncProfile profile)
    {
        // TFS 需要先把地址解析成可克隆的 URL
        string? repoUrl = profile.RepositoryUrl;
        if (profile.Type == RepositoryType.Tfs)
        {
            if (!TfsRepositoryLocation.TryParse(profile.RepositoryUrl, out var location, out var parseError))
            {
                return (false, new List<string>(), string.Empty, parseError ?? "TFS 仓库地址无法解析");
            }

            repoUrl = location!.CloneUrl;
        }

        // 1) 优先远端实时列表
        if (!string.IsNullOrWhiteSpace(repoUrl))
        {
            var (ok, branches, error) = await _gitService.ListRemoteBranchesAsync(
                repoUrl, profile.Token, profile.UserName);

            if (ok && branches.Count > 0)
            {
                return (true, branches, "远端", null);
            }

            // 远端可达但没有分支（空仓库）：也视为成功，只是列表为空
            if (ok)
            {
                return (true, branches, "远端", null);
            }

            await _log.LogInfoAsync(
                $"获取远端分支列表失败，改用本地缓存：{error}", profile.Name);
        }

        // 2) 回退到本地克隆已知的分支
        if (profile.Type == RepositoryType.Git && !string.IsNullOrWhiteSpace(profile.LocalPath))
        {
            var local = await _gitService.ListLocalAndRemoteBranchesAsync(profile.LocalPath);
            if (local.Count > 0)
            {
                return (true, local, "本地缓存", null);
            }
        }

        return (false, new List<string>(), string.Empty,
            "无法获取分支列表。请检查仓库地址与凭据，或在「同步设置」中先点「测试连接」。");
    }
}
