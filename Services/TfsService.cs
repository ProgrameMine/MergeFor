namespace MergeFor.Services;

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MergeFor.Models;

public class TfsService
{
    private readonly HttpClient _httpClient;
    private readonly GitService _gitService;

    /// <summary>
    /// 通过 DI 注入 <see cref="GitService"/>，便于测试 Mock 与共享实例策略（M7 修复）。
    /// </summary>
    public TfsService(GitService gitService)
    {
        _gitService = gitService;
        // 复用同一 HttpClient，并设置有限超时，避免连接泄漏与无限等待
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>
    /// 验证仓库地址与凭据是否可用。
    /// 早期版本用 `{collectionUrl}/_apis/projects` 探测，但对 dev.azure.com/{org} 而言
    /// 项目列表接口需要的是组织级地址，且用户填的多是仓库页面 URL，因此几乎必然失败。
    /// 这里改为按解析出的 cloneUrl 直接做一次只读的 `git ls-remote`，
    /// 与真正的同步路径完全一致，结论才可信。
    /// </summary>
    public async Task<(bool Success, string Message)> TestConnectionAsync(string repositoryUrl, string pat)
    {
        if (!TfsRepositoryLocation.TryParse(repositoryUrl, out var location, out var parseError))
        {
            return (false, parseError ?? "仓库地址无法解析");
        }

        try
        {
            var ok = await _gitService.LsRemoteAsync(location!.CloneUrl, pat);
            return ok
                ? (true, $"连接成功：{location.Project}/{location.Repository}")
                : (false, $"连接失败：无法访问 {location.CloneUrl}（请检查地址、项目名、仓库名与 PAT 权限）");
        }
        catch (Exception ex)
        {
            return (false, $"连接失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 同步并合并 TFS 仓库分支。
    /// 改为持久克隆目录（M5 修复）：首次 clone，后续仅 fetch，避免每次全量克隆与临时目录泄漏。
    /// 异常信息通过返回元组透传，避免静默吞掉（M2 修复）。
    /// </summary>
    public async Task<(bool Success, string? Error)> SyncAndMergeAsync(
        string repositoryUrl, string pat,
        string sourceBranch, string targetBranch,
        MergeConflictStrategy conflictStrategy)
    {
        try
        {
            if (!TfsRepositoryLocation.TryParse(repositoryUrl, out var location, out var parseError))
            {
                return (false, parseError ?? "TFS 仓库地址无法解析");
            }

            var localPath = GetPersistentClonePath(location!.CacheKey, location.Repository);
            var gitUrl = location.CloneUrl;

            // 首次或上次克隆失败：clone；已存在且为 git 仓库：fetch 增量更新
            var isRepo = await _gitService.IsGitRepositoryAsync(localPath);
            if (!isRepo)
            {
                // 残留目录（克隆中断等）需先清理
                if (Directory.Exists(localPath))
                {
                    SafeDeleteDirectory(localPath);
                }

                var cloneOk = await _gitService.CloneRepositoryAsync(gitUrl, localPath, pat, null);
                if (!cloneOk)
                {
                    return (false, $"克隆 TFS 仓库失败: {gitUrl}");
                }
            }

            var (fetchOk, fetchError) = await _gitService.FetchAsync(localPath, pat, null);
            if (!fetchOk)
            {
                // 透传 git 原始报错，便于区分认证失败 / 网络问题 / 仓库不存在
                return (false, $"fetch 失败: {fetchError ?? localPath}");
            }

            var checkoutTarget = await _gitService.CheckoutAsync(localPath, targetBranch);
            if (!checkoutTarget)
            {
                // 与 Git 路径保持一致：远端存在才创建本地跟踪分支，绝不从当前 HEAD 凭空新建
                var remoteExists = await _gitService.RemoteBranchExistsAsync(localPath, targetBranch);
                if (!remoteExists)
                {
                    return (false, $"目标分支不存在: origin/{targetBranch}（请检查分支名拼写）");
                }

                checkoutTarget = await _gitService.CheckoutTrackingBranchAsync(localPath, targetBranch);
                if (!checkoutTarget)
                {
                    return (false, $"无法创建目标分支的本地跟踪分支: {targetBranch}");
                }
            }

            var pullOk = await _gitService.PullAsync(localPath, targetBranch, pat, null);
            if (!pullOk)
            {
                return (false, $"拉取目标分支失败: {targetBranch}");
            }

            // 与 Git 路径一致：优先使用 fetch 后的远端最新源分支，避免合并陈旧本地分支
            var mergeSource = await _gitService.ResolveMergeSourceAsync(localPath, sourceBranch);
            if (mergeSource is null)
            {
                return (false, $"源分支不存在: {sourceBranch}");
            }

            var mergeOk = await _gitService.MergeBranchAsync(localPath, mergeSource, conflictStrategy);

            if (!mergeOk)
            {
                // StopOnConflict 策略下清理冲突状态
                if (conflictStrategy == MergeConflictStrategy.StopOnConflict)
                {
                    await _gitService.AbortMergeAsync(localPath);
                }
                return (false, $"合并失败: {mergeSource} -> {targetBranch}（策略: {conflictStrategy}）");
            }

            var commitMsg = $"Auto-merge {sourceBranch} into {targetBranch} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            var commitOk = await _gitService.CommitAsync(localPath, commitMsg);
            if (!commitOk)
            {
                return (false, $"提交失败: {targetBranch}");
            }

            var pushOk = await _gitService.PushAsync(localPath, targetBranch, pat, null);

            if (!pushOk)
            {
                return (false, $"推送失败: {targetBranch}");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"TFS 同步异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 基于规范化后的克隆地址哈希生成持久克隆目录，避免特殊字符问题与重复克隆。
    /// 仓库名只用于可读性前缀，目录唯一性由哈希保证。
    /// </summary>
    private static string GetPersistentClonePath(string cacheKey, string repoName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey));
        var hashStr = Convert.ToHexString(hash)[..16];
        var safeRepoName = string.Concat(repoName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(Path.GetTempPath(), "MergeFor", "tfs-clones", $"{safeRepoName}-{hashStr}");
    }

    /// <summary>
    /// 安全删除目录，处理只读文件（git objects 常为只读）。
    /// </summary>
    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                    // 忽略单个文件属性设置失败
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 清理失败不阻断主流程，下次启动可手动清理
        }
    }
}
