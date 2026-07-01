namespace MergeFor.Services;

using System.IO;
using MergeFor.Models;

public class SyncOrchestrator
{
    private readonly GitService _gitService;
    private readonly TfsService _tfsService;
    private readonly SyncLogService _log;

    public SyncOrchestrator(GitService gitService, TfsService tfsService, SyncLogService log)
    {
        _gitService = gitService;
        _tfsService = tfsService;
        _log = log;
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

        _log.LogInfo($"开始执行同步：类型={profile.Type}，源分支={profile.SourceBranch}，目标分支数={profile.TargetBranches.Count}", profile.Name);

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

            // 记录最终结果
            var duration = result.CompletedAt.HasValue
                ? (result.CompletedAt.Value - result.StartedAt).TotalSeconds
                : 0;
            if (result.Status == SyncOperationStatus.Succeeded)
            {
                _log.LogSuccess($"同步完成：{result.CurrentMessage}（耗时 {duration:F1}s）", profile.Name);
            }
            else if (result.Status == SyncOperationStatus.PartialSuccess)
            {
                _log.LogWarning($"同步部分成功：{result.CurrentMessage}", profile.Name);
            }
            else
            {
                _log.LogError($"同步失败：{result.CurrentMessage}", profile.Name);
            }
        }
        catch (Exception ex)
        {
            result.Status = SyncOperationStatus.Failed;
            result.ErrorMessage = ex.Message;
            result.CurrentMessage = $"失败: {ex.Message}";
            result.CompletedAt = DateTime.UtcNow;
            result.Logs.Add($"[{DateTime.Now:HH:mm:ss}] 错误: {ex.Message}");

            // 失败时记录详细异常信息（含堆栈）
            _log.LogError($"同步执行异常：{ex.Message}", profile.Name, ex);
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
            _log.LogInfo($"克隆仓库：{profile.RepositoryUrl} -> {localPath}", profile.Name);
            var cloneOk = await _gitService.CloneRepositoryAsync(
                profile.RepositoryUrl, localPath, profile.Token, profile.UserName);
            if (!cloneOk)
            {
                _log.LogError($"克隆仓库失败：{profile.RepositoryUrl}", profile.Name);
                throw new InvalidOperationException("克隆仓库失败");
            }
            _log.LogInfo("克隆仓库成功", profile.Name);
        }
        else
        {
            if (!await _gitService.IsGitRepositoryAsync(localPath))
            {
                _log.LogError($"本地路径不是有效的 Git 仓库：{localPath}", profile.Name);
                throw new InvalidOperationException("本地路径不是一个有效的Git仓库");
            }

            result.Logs.Add("拉取最新代码...");
            _log.LogInfo($"拉取最新代码：{localPath}", profile.Name);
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
                _log.LogWarning($"无法切换到分支 {targetBranch}，尝试创建", profile.Name);
                checkoutOk = await _gitService.CreateAndCheckoutBranchAsync(localPath, targetBranch);
                if (!checkoutOk)
                {
                    result.Logs.Add($"  跳过分支 {targetBranch}");
                    _log.LogWarning($"跳过分支 {targetBranch}（无法切换/创建）", profile.Name);
                    result.SkippedBranches++;
                    continue;
                }
            }

            await _gitService.PullAsync(localPath, targetBranch, profile.Token, profile.UserName);

            result.Logs.Add($"  合并 {profile.SourceBranch} -> {targetBranch}...");
            _log.LogInfo($"合并：{profile.SourceBranch} -> {targetBranch}", profile.Name);
            var mergeOk = await _gitService.MergeBranchAsync(localPath, profile.SourceBranch, profile.ConflictStrategy);

            if (!mergeOk)
            {
                result.Logs.Add($"  合并冲突，策略: {profile.ConflictStrategy}");
                _log.LogWarning($"合并冲突：{profile.SourceBranch} -> {targetBranch}，策略={profile.ConflictStrategy}", profile.Name);
                if (profile.ConflictStrategy == MergeConflictStrategy.StopOnConflict)
                {
                    // 中止合并，清理冲突状态，避免仓库残留冲突标记导致后续操作失败
                    await _gitService.AbortMergeAsync(localPath);
                    result.FailedBranches++;
                    _log.LogError($"合并冲突中止：{profile.SourceBranch} -> {targetBranch}", profile.Name);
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
                _log.LogInfo($"推送分支：{targetBranch}", profile.Name);
                var pushOk = await _gitService.PushAsync(localPath, targetBranch, profile.Token, profile.UserName);
                if (!pushOk)
                {
                    result.Logs.Add("  推送失败");
                    _log.LogError($"推送失败：{targetBranch}", profile.Name);
                    result.FailedBranches++;
                    continue;
                }
            }

            result.SucceededBranches++;
            _log.LogSuccess($"分支处理完成：{targetBranch}", profile.Name);
            result.Logs.Add($"  分支 {targetBranch} 处理完成");
        }
    }

    private async Task HandleTfsProfileAsync(SyncProfile profile, SyncResult result)
    {
        if (string.IsNullOrEmpty(profile.Token))
        {
            _log.LogError("TFS 需要 Personal Access Token，当前为空", profile.Name);
            throw new InvalidOperationException("TFS需要设置Personal Access Token");
        }

        result.Logs.Add("使用TFS同步模式...");
        _log.LogInfo("使用 TFS 同步模式", profile.Name);
        var parts = profile.RepositoryUrl.Split('/');
        var repoName = parts.Length > 0 ? parts[^1] : profile.RepositoryUrl;

        result.TotalBranches = profile.TargetBranches.Count;

        foreach (var targetBranch in profile.TargetBranches)
        {
            result.Logs.Add($"TFS: 合并 {profile.SourceBranch} -> {targetBranch}");
            _log.LogInfo($"TFS 合并：{profile.SourceBranch} -> {targetBranch}", profile.Name);

            var (tfsOk, error) = await _tfsService.SyncAndMergeAsync(
                profile.RepositoryUrl, repoName, profile.Token,
                profile.SourceBranch, targetBranch, profile.ConflictStrategy);

            if (!tfsOk)
            {
                result.Logs.Add($"  TFS合并失败: {profile.SourceBranch} -> {targetBranch}（{error}）");
                _log.LogError($"TFS 合并失败：{profile.SourceBranch} -> {targetBranch}（{error}）", profile.Name);
                result.FailedBranches++;
                continue;
            }

            result.SucceededBranches++;
            _log.LogSuccess($"TFS 合并成功：{targetBranch}", profile.Name);
            result.Logs.Add($"  TFS合并成功");
        }
    }
}
