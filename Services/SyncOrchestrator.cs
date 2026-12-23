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

        await _log.LogInfoAsync($"开始执行同步：类型={profile.Type}，源分支={profile.SourceBranch}，目标分支数={profile.TargetBranches.Count}", profile.Name);

        // 按工作目录串行化：不同 Profile 指向同一本地路径时，调度器的 Profile 级锁拦不住，
        // 会并发操作同一工作区。TFS 模式使用内部派生目录，按仓库标识加锁。
        var lockKey = profile.Type == RepositoryType.Tfs
            ? $"tfs::{profile.RepositoryUrl}"
            : profile.LocalPath;

        try
        {
            using var directoryLock = await WorkingDirectoryLock.AcquireAsync(lockKey);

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
                await _log.LogSuccessAsync($"同步完成：{result.CurrentMessage}（耗时 {duration:F1}s）", profile.Name);
            }
            else if (result.Status == SyncOperationStatus.PartialSuccess)
            {
                await _log.LogWarningAsync($"同步部分成功：{result.CurrentMessage}", profile.Name);
            }
            else
            {
                await _log.LogErrorAsync($"同步失败：{result.CurrentMessage}", profile.Name);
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
            await _log.LogErrorAsync($"同步执行异常：{ex.Message}", profile.Name, ex);
        }

        return result;
    }

    /// <summary>
    /// 把 git 的原始报错翻译成可操作的提示。
    /// 用户最容易踩的是 PAT 过期/撤销，而 git 的英文报错并不直观。
    /// </summary>
    private static string DescribeGitFailure(string? gitError)
    {
        if (string.IsNullOrWhiteSpace(gitError))
        {
            return "未知原因（git 未返回错误信息）";
        }

        var text = gitError;

        if (text.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Invalid username or token", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("could not read Username", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return "认证失败，Token 无效或已过期，请在「同步设置」中重新填写 Token";
        }

        if (text.Contains("Repository not found", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return "仓库不存在或无权访问，请检查仓库地址与 Token 权限";
        }

        if (text.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unable to access", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Connection", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return "无法连接远端，请检查网络或代理设置";
        }

        if (text.Contains("超时", StringComparison.Ordinal))
        {
            return "git 命令超时，请检查网络状况";
        }

        // 未匹配到已知模式时，保留 git 原始首行，避免丢失线索
        var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0);
        return string.IsNullOrEmpty(firstLine) ? text : firstLine;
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
            await _log.LogInfoAsync($"克隆仓库：{profile.RepositoryUrl} -> {localPath}", profile.Name);
            var cloneOk = await _gitService.CloneRepositoryAsync(
                profile.RepositoryUrl, localPath, profile.Token, profile.UserName);
            if (!cloneOk)
            {
                await _log.LogErrorAsync($"克隆仓库失败：{profile.RepositoryUrl}", profile.Name);
                throw new InvalidOperationException("克隆仓库失败");
            }
            await _log.LogInfoAsync("克隆仓库成功", profile.Name);
        }
        else
        {
            if (!await _gitService.IsGitRepositoryAsync(localPath))
            {
                await _log.LogErrorAsync($"本地路径不是有效的 Git 仓库：{localPath}", profile.Name);
                throw new InvalidOperationException("本地路径不是一个有效的Git仓库");
            }

            result.Logs.Add("拉取最新代码...");
            await _log.LogInfoAsync($"拉取最新代码：{localPath}", profile.Name);
            // fetch 失败必须中止：否则会用旧代码继续合并，最终以"冲突"或"推送失败"
            // 这类误导性理由失败，掩盖真实的网络/凭据问题。
            var (fetchOk, fetchError) = await _gitService.FetchAsync(
                localPath, profile.Token, profile.UserName);
            if (!fetchOk)
            {
                var reason = DescribeGitFailure(fetchError);
                await _log.LogErrorAsync(
                    $"拉取远端更新失败：{reason}（git: {fetchError}）", profile.Name);
                throw new InvalidOperationException(
                    $"拉取远端更新失败：{reason}");
            }
        }

        result.TotalBranches = profile.TargetBranches.Count;

        // 解析合并源：优先使用 fetch 后的 origin/<source>，避免合并陈旧的本地分支
        var mergeSource = await _gitService.ResolveMergeSourceAsync(localPath, profile.SourceBranch);
        if (mergeSource is null)
        {
            await _log.LogErrorAsync(
                $"源分支不存在：{profile.SourceBranch}（本地与远端均未找到）", profile.Name);
            throw new InvalidOperationException($"源分支不存在: {profile.SourceBranch}");
        }

        if (mergeSource != profile.SourceBranch)
        {
            await _log.LogInfoAsync(
                $"合并源解析为 {mergeSource}（使用远端最新提交，避免合并陈旧的本地分支）", profile.Name);
        }

        foreach (var targetBranch in profile.TargetBranches)
        {
            result.Logs.Add($"处理目标分支: {targetBranch}");

            var checkoutOk = await _gitService.CheckoutAsync(localPath, targetBranch);
            if (!checkoutOk)
            {
                // 本地没有该分支：只有确认远端存在时才创建本地跟踪分支。
                // 旧实现在这里直接 `checkout -b`（从当前 HEAD 新建），分支名写错会在远端
                // 凭空多出一个内容错误的分支并推送上去，因此必须显式校验远端引用。
                var remoteExists = await _gitService.RemoteBranchExistsAsync(localPath, targetBranch);
                if (!remoteExists)
                {
                    result.Logs.Add($"  跳过分支 {targetBranch}：远端不存在该分支（请检查分支名拼写）");
                    await _log.LogWarningAsync(
                        $"跳过分支 {targetBranch}：origin/{targetBranch} 不存在，未创建任何分支", profile.Name);
                    result.SkippedBranches++;
                    continue;
                }

                result.Logs.Add($"  本地无分支 {targetBranch}，从 origin/{targetBranch} 创建跟踪分支...");
                await _log.LogInfoAsync(
                    $"从 origin/{targetBranch} 创建本地跟踪分支", profile.Name);
                checkoutOk = await _gitService.CheckoutTrackingBranchAsync(localPath, targetBranch);
                if (!checkoutOk)
                {
                    result.Logs.Add($"  跳过分支 {targetBranch}：创建跟踪分支失败");
                    await _log.LogWarningAsync($"跳过分支 {targetBranch}（创建跟踪分支失败）", profile.Name);
                    result.SkippedBranches++;
                    continue;
                }
            }

            // pull 失败同样不能忽略：拉不到目标分支最新状态就合并，
            // 会在落后于远端的基线上产生错误结果并推送上去。
            var pullOk = await _gitService.PullAsync(localPath, targetBranch, profile.Token, profile.UserName);
            if (!pullOk)
            {
                result.Logs.Add($"  警告: 拉取分支 {targetBranch} 失败，跳过该分支");
                await _log.LogWarningAsync(
                    $"拉取分支失败，跳过 {targetBranch}（请检查网络与凭据）", profile.Name);
                result.FailedBranches++;
                continue;
            }

            result.Logs.Add($"  合并 {mergeSource} -> {targetBranch}...");
            await _log.LogInfoAsync($"合并：{mergeSource} -> {targetBranch}", profile.Name);
            var mergeOk = await _gitService.MergeBranchAsync(localPath, mergeSource, profile.ConflictStrategy);

            if (!mergeOk)
            {
                result.Logs.Add($"  合并冲突，策略: {profile.ConflictStrategy}");
                await _log.LogWarningAsync($"合并冲突：{profile.SourceBranch} -> {targetBranch}，策略={profile.ConflictStrategy}", profile.Name);
                if (profile.ConflictStrategy == MergeConflictStrategy.StopOnConflict)
                {
                    // 中止合并，清理冲突状态，避免仓库残留冲突标记导致后续操作失败
                    await _gitService.AbortMergeAsync(localPath);
                    result.FailedBranches++;
                    await _log.LogErrorAsync($"合并冲突中止：{profile.SourceBranch} -> {targetBranch}", profile.Name);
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
                // 提交失败必须计入失败：否则会带着未提交的合并状态继续 push，
                // 推送内容与报告的成功状态不一致。
                var commitOk = await _gitService.CommitAsync(localPath, commitMsg);
                if (!commitOk)
                {
                    result.Logs.Add($"  警告: 提交失败，跳过分支 {targetBranch}");
                    await _log.LogErrorAsync($"提交失败，跳过分支 {targetBranch}", profile.Name);
                    result.FailedBranches++;
                    continue;
                }
            }

            if (profile.AutoPush)
            {
                result.Logs.Add("  推送更改...");
                await _log.LogInfoAsync($"推送分支：{targetBranch}", profile.Name);
                var pushOk = await _gitService.PushAsync(localPath, targetBranch, profile.Token, profile.UserName);
                if (!pushOk)
                {
                    result.Logs.Add("  推送失败");
                    await _log.LogErrorAsync($"推送失败：{targetBranch}", profile.Name);
                    result.FailedBranches++;
                    continue;
                }
            }

            result.SucceededBranches++;
            await _log.LogSuccessAsync($"分支处理完成：{targetBranch}", profile.Name);
            result.Logs.Add($"  分支 {targetBranch} 处理完成");
        }
    }

    private async Task HandleTfsProfileAsync(SyncProfile profile, SyncResult result)
    {
        if (string.IsNullOrEmpty(profile.Token))
        {
            await _log.LogErrorAsync("TFS 需要 Personal Access Token，当前为空", profile.Name);
            throw new InvalidOperationException("TFS需要设置Personal Access Token");
        }

        result.Logs.Add("使用TFS同步模式...");
        await _log.LogInfoAsync("使用 TFS 同步模式", profile.Name);

        // 地址解析集中交给 TfsRepositoryLocation：旧实现按 '/' 取最后一段当仓库名，
        // 对 https://dev.azure.com/org/project/_git/repo 只会得到 repo，
        // 拼出的 {collection}/{repo}/_git/{repo} 并非合法地址，导致 TFS 模式实际不可用。
        if (!TfsRepositoryLocation.TryParse(profile.RepositoryUrl, out var location, out var parseError))
        {
            await _log.LogErrorAsync($"TFS 仓库地址无效：{parseError}", profile.Name);
            throw new InvalidOperationException($"TFS仓库地址无效：{parseError}");
        }

        result.Logs.Add($"TFS 仓库：{location!.Project}/{location.Repository}");
        await _log.LogInfoAsync(
            $"TFS 仓库解析：项目={location.Project}，仓库={location.Repository}，克隆地址={location.CloneUrl}",
            profile.Name);

        result.TotalBranches = profile.TargetBranches.Count;

        foreach (var targetBranch in profile.TargetBranches)
        {
            result.Logs.Add($"TFS: 合并 {profile.SourceBranch} -> {targetBranch}");
            await _log.LogInfoAsync($"TFS 合并：{profile.SourceBranch} -> {targetBranch}", profile.Name);

            var (tfsOk, error) = await _tfsService.SyncAndMergeAsync(
                profile.RepositoryUrl, profile.Token,
                profile.SourceBranch, targetBranch, profile.ConflictStrategy);

            if (!tfsOk)
            {
                result.Logs.Add($"  TFS合并失败: {profile.SourceBranch} -> {targetBranch}（{error}）");
                await _log.LogErrorAsync($"TFS 合并失败：{profile.SourceBranch} -> {targetBranch}（{error}）", profile.Name);
                result.FailedBranches++;
                continue;
            }

            result.SucceededBranches++;
            await _log.LogSuccessAsync($"TFS 合并成功：{targetBranch}", profile.Name);
            result.Logs.Add($"  TFS合并成功");
        }
    }
}
