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
        _httpClient = new HttpClient();
    }

    public async Task<bool> TestConnectionAsync(string collectionUrl, string pat)
    {
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{collectionUrl.TrimEnd('/')}/_apis/projects?api-version=7.0");
            request.Headers.Authorization = new("Basic", Convert.ToBase64String(
                Encoding.ASCII.GetBytes($":{pat}")));

            using var response = await _httpClient.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 同步并合并 TFS 仓库分支。
    /// 改为持久克隆目录（M5 修复）：首次 clone，后续仅 fetch，避免每次全量克隆与临时目录泄漏。
    /// 异常信息通过返回元组透传，避免静默吞掉（M2 修复）。
    /// </summary>
    public async Task<(bool Success, string? Error)> SyncAndMergeAsync(
        string collectionUrl, string repoName, string pat,
        string sourceBranch, string targetBranch,
        MergeConflictStrategy conflictStrategy)
    {
        try
        {
            var localPath = GetPersistentClonePath(collectionUrl, repoName);
            var gitUrl = $"{collectionUrl.TrimEnd('/')}/{repoName}/_git/{repoName}";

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

            var fetchOk = await _gitService.FetchAsync(localPath, pat, null);
            if (!fetchOk)
            {
                return (false, $"fetch 失败: {localPath}");
            }

            var checkoutTarget = await _gitService.CheckoutAsync(localPath, targetBranch);
            if (!checkoutTarget)
            {
                return (false, $"无法切换到目标分支: {targetBranch}");
            }

            await _gitService.PullAsync(localPath, targetBranch, pat, null);
            var mergeOk = await _gitService.MergeBranchAsync(localPath, sourceBranch, conflictStrategy);

            if (!mergeOk)
            {
                // StopOnConflict 策略下清理冲突状态
                if (conflictStrategy == MergeConflictStrategy.StopOnConflict)
                {
                    await _gitService.AbortMergeAsync(localPath);
                }
                return (false, $"合并失败: {sourceBranch} -> {targetBranch}（策略: {conflictStrategy}）");
            }

            var commitMsg = $"Auto-merge {sourceBranch} into {targetBranch} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            await _gitService.CommitAsync(localPath, commitMsg);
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
    /// 基于 collectionUrl + repoName 的哈希生成持久克隆目录，避免特殊字符问题与重复克隆。
    /// </summary>
    private static string GetPersistentClonePath(string collectionUrl, string repoName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{collectionUrl}/{repoName}"));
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
