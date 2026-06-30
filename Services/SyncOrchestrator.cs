namespace MergeFor.Services;

using System.IO;
using MergeFor.Models;

public class SyncOrchestrator
{
    private readonly GitService _gitService;
    private readonly TfsService _tfsService;

    public SyncOrchestrator(GitService gitService, TfsService tfsService)
    {
        _gitService = gitService;
        _tfsService = tfsService;
    }

    public async Task<SyncResult> ExecuteProfileAsync(SyncProfile profile)
    {
        var result = new SyncResult
        {
            ProfileId = profile.Id,
            ProfileName = profile.Name,
            StartedAt = DateTime.UtcNow,
            Status = SyncOperationStatus.Running,
        };

        try
        {
            result.Logs.Add($"[{DateTime.Now:HH:mm:ss}] 开始处理配置文件: {profile.Name}");

            if (profile.Type == RepositoryType.Tfs)
            {
                await HandleTfsProfileAsync(profile, result);
            }
            else
            {
                await HandleGitProfileAsync(profile, result);
            }

            // 根据分支执行结果决定最终状态（M3 修复：避免部分失败仍报成功）
            result.CompletedAt = DateTime.UtcNow;
            result.Status = ResolveFinalStatus(result);
            result.CurrentMessage = result.Status switch
            {
                SyncOperationStatus.Succeeded => "同步合并完成",
                SyncOperationStatus.PartialSuccess => $"部分成功：成功 {result.SucceededBranches}，失败 {result.FailedBranches}，跳过 {result.SkippedBranches}",
                _ => $"失败：成功 {result.SucceededBranches}，失败 {result.FailedBranches}，跳过 {result.SkippedBranches}",
            };
            result.Logs.Add($"[{DateTime.Now:HH:mm:ss}] {result.CurrentMessage}");
        }
        catch (Exception ex)
        {
            result.Status = SyncOperationStatus.Failed;
            result.ErrorMessage = ex.Message;
            result.CurrentMessage = $"失败: {ex.Message}";
            result.CompletedAt = DateTime.UtcNow;
            result.Logs.Add($"[{DateTime.Now:HH:mm:ss}] 错误: {ex.Message}");
        }

        return result;
    }

    /// <summary>
    /// 根据分支统计推断最终状态：
    /// - 全部成功 → Succeeded
    /// - 至少一个成功 → PartialSuccess
    /// - 全部失败/跳过 → Failed
    /// </summary>
    private static SyncOperationStatus ResolveFinalStatus(SyncResult result)
    {
        if (result.TotalBranches == 0)
        {
            return SyncOperationStatus.Succeeded;
        }

        if (result.SucceededBranches == result.TotalBranches)
        {
            return SyncOperationStatus.Succeeded;
        }

        if (result.SucceededBranches > 0)
        {
            return SyncOperationStatus.PartialSuccess;
        }

        return SyncOperationStatus.Failed;
    }

    private async Task HandleGitProfileAsync(SyncProfile profile, SyncResult result)
    {
        var localPath = profile.LocalPath;

        if (!Directory.Exists(localPath))
        {
            result.Logs.Add($"克隆仓库 {profile.RepositoryUrl}...");
            var cloneOk = await _gitService.CloneRepositoryAsync(
                profile.RepositoryUrl, localPath, profile.Token, profile.UserName);
            if (!cloneOk)
            {
                throw new InvalidOperationException("克隆仓库失败");
            }
        }
        else
        {
            if (!await _gitService.IsGitRepositoryAsync(localPath))
            {
                throw new InvalidOperationException("本地路径不是一个有效的Git仓库");
            }

            result.Logs.Add("拉取最新代码...");
            await _gitService.FetchAsync(localPath, profile.Token, profile.UserName);
        }

        result.TotalBranches = profile.TargetBranches.Count;

        foreach (var targetBranch in profile.TargetBranches)
        {
            result.Logs.Add($"处理目标分支: {targetBranch}");

            var checkoutOk = await _gitService.CheckoutAsync(localPath, targetBranch);
            if (!checkoutOk)
            {
                result.Logs.Add($"  警告: 无法切换到分支 {targetBranch}，尝试创建...");
                checkoutOk = await _gitService.CreateAndCheckoutBranchAsync(localPath, targetBranch);
                if (!checkoutOk)
                {
                    result.Logs.Add($"  跳过分支 {targetBranch}");
                    result.SkippedBranches++;
                    continue;
                }
            }

            await _gitService.PullAsync(localPath, targetBranch, profile.Token, profile.UserName);

            result.Logs.Add($"  合并 {profile.SourceBranch} -> {targetBranch}...");
            var mergeOk = await _gitService.MergeBranchAsync(localPath, profile.SourceBranch, profile.ConflictStrategy);

            if (!mergeOk)
            {
                result.Logs.Add($"  合并冲突，策略: {profile.ConflictStrategy}");
                if (profile.ConflictStrategy == MergeConflictStrategy.StopOnConflict)
                {
                    // 中止合并，清理冲突状态，避免仓库残留冲突标记导致后续操作失败
                    await _gitService.AbortMergeAsync(localPath);
                    result.FailedBranches++;
                    throw new InvalidOperationException($"合并 {profile.SourceBranch} -> {targetBranch} 时发生冲突");
                }
                // 其他策略理论上不会失败（ours/theirs/auto），失败则计入
                result.FailedBranches++;
                continue;
            }

            if (profile.AutoCommit)
            {
                var commitMsg = profile.CommitMessageTemplate
                    .Replace("{SourceBranch}", profile.SourceBranch)
                    .Replace("{TargetBranch}", targetBranch)
                    .Replace("{Timestamp}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

                result.Logs.Add("  提交更改...");
                await _gitService.CommitAsync(localPath, commitMsg);
            }

            if (profile.AutoPush)
            {
                result.Logs.Add("  推送更改...");
                var pushOk = await _gitService.PushAsync(localPath, targetBranch, profile.Token, profile.UserName);
                if (!pushOk)
                {
                    result.Logs.Add("  推送失败");
                    result.FailedBranches++;
                    continue;
                }
            }

            result.SucceededBranches++;
            result.Logs.Add($"  分支 {targetBranch} 处理完成");
        }
    }

    private async Task HandleTfsProfileAsync(SyncProfile profile, SyncResult result)
    {
        if (string.IsNullOrEmpty(profile.Token))
        {
            throw new InvalidOperationException("TFS需要设置Personal Access Token");
        }

        result.Logs.Add("使用TFS同步模式...");
        var parts = profile.RepositoryUrl.Split('/');
        var repoName = parts.Length > 0 ? parts[^1] : profile.RepositoryUrl;

        result.TotalBranches = profile.TargetBranches.Count;

        foreach (var targetBranch in profile.TargetBranches)
        {
            result.Logs.Add($"TFS: 合并 {profile.SourceBranch} -> {targetBranch}");

            var (tfsOk, error) = await _tfsService.SyncAndMergeAsync(
                profile.RepositoryUrl, repoName, profile.Token,
                profile.SourceBranch, targetBranch, profile.ConflictStrategy);

            if (!tfsOk)
            {
                result.Logs.Add($"  TFS合并失败: {profile.SourceBranch} -> {targetBranch}（{error}）");
                result.FailedBranches++;
                continue;
            }

            result.SucceededBranches++;
            result.Logs.Add($"  TFS合并成功");
        }
    }
}
