namespace MergeFor.Services;

using System.Diagnostics;
using System.Text;
using MergeFor.Models;

public class GitService
{
    /// <summary>
    /// 单条 git 命令的超时上限。网络半开、凭据缺失、远端无响应等情况下
    /// git 可能长时间不返回；若不设上限，该 Profile 的信号量将永不释放，
    /// 之后每次定时触发都只会被"上次仍在执行"挡掉，表现为该配置永久静默失效。
    /// 取值需覆盖大型仓库的首次克隆/拉取，同时又不至于让一次卡死拖住数小时。
    /// </summary>
    private static readonly TimeSpan GitCommandTimeout = TimeSpan.FromMinutes(15);

    private readonly SyncLogService? _log;

    /// <summary>
    /// 通过 DI 构造。SyncLogService 可选，便于测试时不依赖日志。
    /// </summary>
    public GitService(SyncLogService? log = null)
    {
        _log = log;
    }

    /// <summary>
    /// 克隆仓库。认证信息经环境变量注入（见 <see cref="BuildAuthEnvironment"/>），
    /// 不进入命令行参数、URL 或 .git/config。
    /// </summary>
    public async Task<bool> CloneRepositoryAsync(string repoUrl, string localPath, string? token, string? userName)
    {
        var args = new List<string> { "clone", repoUrl, localPath };
        return await RunGitCommandAsync(args, env: BuildAuthEnvironment(token, userName));
    }

    /// <summary>
    /// 拉取远程更新。需要 Token 才能访问私有仓库。
    /// </summary>
    /// <returns>
    /// 成功返回 true；失败时 <paramref name="error"/> 携带 git 的原始报错，
    /// 便于上层把「认证失败 / 网络不通 / 仓库不存在」等真实原因呈现给用户。
    /// </returns>
    public async Task<(bool Success, string? Error)> FetchAsync(
        string localPath,
        string? token = null,
        string? userName = null)
    {
        var args = new List<string> { "fetch", "--all", "--prune" };
        return await RunGitCommandWithErrorAsync(args, localPath, BuildAuthEnvironment(token, userName));
    }

    /// <summary>
    /// 拉取并合并指定分支。
    /// </summary>
    public async Task<bool> PullAsync(string localPath, string branch, string? token = null, string? userName = null)
    {
        var args = new List<string> { "pull", "origin", branch };
        return await RunGitCommandAsync(args, localPath, env: BuildAuthEnvironment(token, userName));
    }

    public async Task<bool> CheckoutAsync(string localPath, string branch)
    {
        return await RunGitCommandAsync(new List<string> { "checkout", branch }, localPath);
    }

    /// <summary>
    /// 判断远端是否存在指定分支（基于已 fetch 的 origin/* 引用）。
    /// 用于区分"本地未检出但远端存在"与"分支根本不存在"两种情况。
    /// </summary>
    public async Task<bool> RemoteBranchExistsAsync(string localPath, string branch)
    {
        var (exitCode, _) = await RunGitCommandWithExitCodeAsync(
            new List<string> { "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{branch}" }, localPath);
        return exitCode == 0;
    }

    /// <summary>
    /// 解析出应当作为合并源的提交引用。
    /// fetch --all 只更新 origin/* 引用，不会移动本地分支；若源分支不在目标分支列表里，
    /// 本地源分支可能停留在很久以前的提交，直接 merge 本地分支名会合并陈旧代码。
    /// 因此优先使用 origin/&lt;source&gt;（fetch 后的远端最新状态），
    /// 远端不存在时才退回本地分支名。
    /// </summary>
    public async Task<string?> ResolveMergeSourceAsync(string localPath, string sourceBranch)
    {
        if (await RemoteBranchExistsAsync(localPath, sourceBranch))
        {
            return $"origin/{sourceBranch}";
        }

        // 远端没有同名分支：可能是仅存在于本地的分支，退回本地引用。
        var (exitCode, _) = await RunGitCommandWithExitCodeAsync(
            new List<string> { "rev-parse", "--verify", "--quiet", $"refs/heads/{sourceBranch}" }, localPath);
        return exitCode == 0 ? sourceBranch : null;
    }

    /// <summary>
    /// 只读探测远端是否可访问且凭据有效（git ls-remote）。
    /// 不需要本地克隆，因此适合用来做"测试连接"。
    /// </summary>
    public async Task<bool> LsRemoteAsync(string repoUrl, string? token = null, string? userName = null)
    {
        var args = new List<string> { "ls-remote", "--heads", repoUrl };
        return await RunGitCommandAsync(args, env: BuildAuthEnvironment(token, userName));
    }

    /// <summary>
    /// 列出远端的所有分支名（不含 refs/heads/ 前缀），按名称排序。
    /// 用于让用户在配置界面从真实分支列表中选择，避免手填不存在的分支。
    /// </summary>
    /// <returns>
    /// 成功时 Success=true 且 Branches 为分支列表（可能为空库）；
    /// 失败时 Success=false，Error 携带 git 原始报错。
    /// </returns>
    public async Task<(bool Success, List<string> Branches, string? Error)> ListRemoteBranchesAsync(
        string repoUrl,
        string? token = null,
        string? userName = null)
    {
        var args = new List<string> { "ls-remote", "--heads", repoUrl };
        var (exitCode, stdout, stderr) = await RunGitProcessAsync(
            args, workingDir: null, throwOnError: true, stdinInput: null, env: BuildAuthEnvironment(token, userName));

        if (exitCode != 0)
        {
            return (false, new List<string>(), string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim());
        }

        var branches = new List<string>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // 每行形如：<sha>\trefs/heads/<branch>
            var tab = line.IndexOf('\t');
            if (tab < 0)
            {
                continue;
            }

            var refName = line[(tab + 1)..].Trim();
            const string prefix = "refs/heads/";
            if (refName.StartsWith(prefix, StringComparison.Ordinal))
            {
                var name = refName[prefix.Length..];
                if (name.Length > 0)
                {
                    branches.Add(name);
                }
            }
        }

        branches.Sort(StringComparer.OrdinalIgnoreCase);
        return (true, branches, null);
    }

    /// <summary>
    /// 列出本地仓库的本地分支 + 远端分支（去重排序）。
    /// 用于无法访问远端时（离线/凭据失效）仍能基于现有克隆提供候选。
    /// </summary>
    public async Task<List<string>> ListLocalAndRemoteBranchesAsync(string localPath)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 先取远端分支：refs/remotes/origin/*，去掉 origin/ 前缀和 HEAD
        var (remoteExit, remoteOut, _) = await RunGitProcessAsync(
            new List<string> { "for-each-ref", "--format=%(refname:short)", "refs/remotes/origin" },
            localPath, throwOnError: false, stdinInput: null, env: null);

        if (remoteExit == 0)
        {
            foreach (var line in remoteOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim();
                if (name.StartsWith("origin/", StringComparison.OrdinalIgnoreCase))
                {
                    name = name["origin/".Length..];
                }

                if (name.Length > 0 && !string.Equals(name, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(name);
                }
            }
        }

        // 再取本地分支：refs/heads/*
        var (localExit, localOut, _) = await RunGitProcessAsync(
            new List<string> { "for-each-ref", "--format=%(refname:short)", "refs/heads" },
            localPath, throwOnError: false, stdinInput: null, env: null);

        if (localExit == 0)
        {
            foreach (var line in localOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim();
                if (name.Length > 0)
                {
                    result.Add(name);
                }
            }
        }

        return result.OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 从远端分支创建本地跟踪分支并切换。仅在确认 origin/&lt;branch&gt; 存在时调用。
    /// 刻意不做"从当前 HEAD 新建分支"：分支名写错时那样会在远端凭空多出一个内容错误的分支。
    /// </summary>
    public async Task<bool> CheckoutTrackingBranchAsync(string localPath, string branch)
    {
        return await RunGitCommandAsync(
            new List<string> { "checkout", "-B", branch, "--track", $"origin/{branch}" }, localPath);
    }

    public async Task<bool> MergeBranchAsync(string localPath, string sourceBranch, MergeConflictStrategy conflictStrategy)
    {
        var args = new List<string> { "merge" };
        switch (conflictStrategy)
        {
            case MergeConflictStrategy.UseOurs:
                args.Add("-X");
                args.Add("ours");
                break;
            case MergeConflictStrategy.UseTheirs:
                args.Add("-X");
                args.Add("theirs");
                break;
            case MergeConflictStrategy.AutoMerge:
                args.Add("--no-edit");
                break;
            default: // StopOnConflict
                args.Add("--no-commit");
                args.Add("--no-ff");
                break;
        }
        args.Add(sourceBranch);
        return await RunGitCommandAsync(args, localPath);
    }

    /// <summary>
    /// 中止正在进行的合并，清理冲突状态。用于 StopOnConflict 失败后恢复工作区。
    /// </summary>
    public async Task<bool> AbortMergeAsync(string localPath)
    {
        return await RunGitCommandAsync(new List<string> { "merge", "--abort" }, localPath, throwOnError: false);
    }

    /// <summary>
    /// 提交合并结果。提交消息通过 stdin 传入（commit -F -），避免消息中特殊字符引发命令注入。
    /// 注意：这里刻意不使用 `git add -A`。合并完成后 index 中已经包含本次合并引入的全部改动，
    /// 直接 commit 只会提交合并结果；若先执行 add -A，则会把用户在合并期间未提交的本地改动
    /// 一并卷入自动提交（开启 AutoPush 时还会被推送到远端），属于静默破坏用户工作区的行为。
    /// </summary>
    public async Task<bool> CommitAsync(string localPath, string message)
    {
        // 仅当 index 中确实有合并带来的改动时才创建提交，避免 "nothing to commit" 被当作失败。
        if (!await HasStagedChangesAsync(localPath))
        {
            // 无暂存改动（例如 Already up to date，或 merge 已自行完成提交）：无需提交，视为成功。
            return true;
        }

        return await RunGitCommandAsync(new List<string> { "commit", "-F", "-" }, localPath, stdinInput: message);
    }

    /// <summary>
    /// 判断 index 相对 HEAD 是否存在改动。
    /// `git diff --cached --quiet` 的退出码语义与常规命令相反：
    /// 0 = 无差异，1 = 有差异，其它值 = 出错。因此不能直接复用 RunGitCommandAsync 的布尔结果。
    /// </summary>
    private async Task<bool> HasStagedChangesAsync(string localPath)
    {
        var (exitCode, _) = await RunGitCommandWithExitCodeAsync(
            new List<string> { "diff", "--cached", "--quiet" }, localPath);

        // 只有明确拿到 0（无差异）才跳过提交；出错等异常退出码一律继续尝试提交，
        // 让 commit 自己暴露真实错误，避免把故障伪装成"没有改动"而静默放过。
        return exitCode != 0;
    }

    public async Task<bool> PushAsync(string localPath, string branch, string? token = null, string? userName = null)
    {
        var args = new List<string> { "push", "origin", branch };
        return await RunGitCommandAsync(args, localPath, env: BuildAuthEnvironment(token, userName));
    }

    public async Task<bool> IsGitRepositoryAsync(string localPath)
    {
        return await RunGitCommandAsync(new List<string> { "rev-parse", "--git-dir" }, localPath, throwOnError: false);
    }

    /// <summary>
    /// 构造认证用的环境变量。认证头通过 git 的 GIT_CONFIG_COUNT/KEY/VALUE 机制注入，
    /// 不再出现在命令行参数里：
    /// - 命令行参数对同机其它进程可见（Windows 上可通过 WMI 读取），Token 等于公开；
    /// - 异常日志会记录参数，Token 会以明文落盘到日志文件。
    /// 环境变量只存在于子进程内，父进程命令行与日志都不再包含凭据。
    /// 另外设置 GIT_TERMINAL_PROMPT=0，避免凭据缺失时 git 弹窗等待导致进程永久挂起。
    /// </summary>
    private static Dictionary<string, string> BuildAuthEnvironment(string? token, string? userName)
    {
        var env = new Dictionary<string, string>
        {
            // 禁止交互式凭据提示：Token 无效时应当快速失败，而不是静默挂住直到超时。
            ["GIT_TERMINAL_PROMPT"] = "0",
            // 禁用 askpass 图形对话框，避免进程外扩展弹出无人处理的窗口。
            ["GIT_ASKPASS"] = "echo",
        };

        if (!string.IsNullOrEmpty(token))
        {
            var user = string.IsNullOrEmpty(userName) ? string.Empty : userName;
            var cred = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{user}:{token}"));

            env["GIT_CONFIG_COUNT"] = "1";
            env["GIT_CONFIG_KEY_0"] = "http.extraheader";
            env["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {cred}";
        }

        return env;
    }

    private async Task<bool> RunGitCommandAsync(
        List<string> args,
        string? workingDir = null,
        bool throwOnError = true,
        string? stdinInput = null,
        Dictionary<string, string>? env = null)
    {
        var (success, _) = await RunGitCommandWithOutputAsync(args, workingDir, throwOnError, stdinInput, env);
        return success;
    }

    /// <summary>
    /// 执行 git 命令，并在失败时返回 git 的原始错误输出。
    /// 用于需要把失败原因透传给用户的场景（如 fetch 的认证失败）。
    /// </summary>
    private async Task<(bool Success, string? Error)> RunGitCommandWithErrorAsync(
        List<string> args,
        string? workingDir,
        Dictionary<string, string>? env)
    {
        var (exitCode, _, stderr) = await RunGitProcessAsync(args, workingDir, throwOnError: true, stdinInput: null, env);

        if (exitCode == 0)
        {
            return (true, null);
        }

        // exitCode == -1 表示进程启动/超时，stderr 中已是诊断信息
        return (false, string.IsNullOrWhiteSpace(stderr) ? null : stderr.Trim());
    }

    /// <summary>
    /// 执行 git 命令并返回原始退出码。供需要区分多种退出码语义的命令使用
    /// （如 `diff --cached --quiet` 的 0/1 表示有无差异，而非成功/失败）。
    /// 进程启动失败时返回 -1。
    /// </summary>
    private async Task<(int ExitCode, string Output)> RunGitCommandWithExitCodeAsync(List<string> args, string? workingDir = null)
    {
        var (exitCode, output, _) = await RunGitProcessAsync(args, workingDir, throwOnError: false, stdinInput: null, env: null);
        return (exitCode, output);
    }

    /// <summary>
    /// 执行 git 命令。使用 ArgumentList 逐参数追加，由 .NET 负责转义，杜绝命令注入。
    /// stdout/stderr 并行读取，避免大输出时缓冲区死锁。
    /// </summary>
    private async Task<(bool Success, string Output)> RunGitCommandWithOutputAsync(
        List<string> args,
        string? workingDir = null,
        bool throwOnError = true,
        string? stdinInput = null,
        Dictionary<string, string>? env = null)
    {
        var (exitCode, output, error) = await RunGitProcessAsync(args, workingDir, throwOnError, stdinInput, env);

        if (exitCode == -1)
        {
            // 进程未能启动，error 中是异常信息
            return (false, error);
        }

        if (exitCode != 0 && throwOnError)
        {
            return (false, error);
        }

        return (exitCode == 0, output + error);
    }

    /// <summary>
    /// 启动 git 进程并读取输出。返回 (退出码, stdout, stderr)。
    /// 进程启动或执行异常时退出码为 -1，异常信息放在 stderr 返回值中。
    /// </summary>
    private async Task<(int ExitCode, string StdOut, string StdErr)> RunGitProcessAsync(
        List<string> args,
        string? workingDir,
        bool throwOnError,
        string? stdinInput,
        Dictionary<string, string>? env)
    {
        using var timeoutCts = new CancellationTokenSource(GitCommandTimeout);
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdinInput is not null,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            if (env is not null)
            {
                foreach (var pair in env)
                {
                    // 环境变量不会出现在命令行与进程参数中，凭据只存在于子进程内存里
                    psi.Environment[pair.Key] = pair.Value;
                }
            }

            if (!string.IsNullOrEmpty(workingDir))
            {
                psi.WorkingDirectory = workingDir;
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, string.Empty, "Failed to start git process");
            }

            // 进程可能在超时/取消时被强杀，需保证退出后不再访问其流
            using var registration = timeoutCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // 进程可能正好自行退出，忽略
                }
            });

            // 并行读取 stdout/stderr，防止缓冲区满导致死锁
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (stdinInput is not null)
            {
                await process.StandardInput.WriteAsync(stdinInput);
                process.StandardInput.Close();
            }

            // 终止条件：进程退出 或 超时。
            // 仅等待进程退出是不够的：git 可能派生子进程（hook、credential helper、
            // ssh 等），这些孙进程会继承 stdout/stderr 句柄。父进程被杀死后管道仍未关闭，
            // ReadToEndAsync 会一直等待，导致超时形同虚设。因此这里让读取与退出等待
            // 一起受同一个取消令牌约束。
            var exitTask = process.WaitForExitAsync(timeoutCts.Token);

            try
            {
                await exitTask;
            }
            catch (OperationCanceledException)
            {
                // 超时：给强杀后的管道读取留出短暂回收时间，但不无限等待
                await WaitForStreamsToDrainAsync(stdoutTask, stderrTask);
                var timeoutError =
                    $"git 命令超时（{GitCommandTimeout.TotalMinutes:F1} 分钟）已终止：{RedactArguments(args)}";
                if (_log is not null)
                {
                    await _log.LogErrorAsync(timeoutError);
                }
                return (-1, string.Empty, timeoutError);
            }

            var output = await AwaitOrEmptyAsync(stdoutTask);
            var error = await AwaitOrEmptyAsync(stderrTask);

            if (timeoutCts.IsCancellationRequested)
            {
                var timeoutError = $"git 命令超时（{GitCommandTimeout.TotalMinutes:F0} 分钟）已终止：{RedactArguments(args)}";
                if (_log is not null)
                {
                    await _log.LogErrorAsync(timeoutError);
                }
                return (-1, output, timeoutError);
            }

            return (process.ExitCode, output, error);
        }
        catch (OperationCanceledException)
        {
            return (-1, string.Empty, $"git 命令超时（{GitCommandTimeout.TotalMinutes:F0} 分钟）已终止：{RedactArguments(args)}");
        }
        catch (Exception ex)
        {
            // 记录异常便于诊断，不再静默吞掉（Catch 不抛出，避免破坏主流程）
            if (_log is not null)
            {
                // 只记录参数本身；凭据已通过环境变量传递，不在 args 中，因此日志天然不含 Token
                await _log.LogErrorAsync($"git 命令执行异常：{RedactArguments(args)}", null, ex);
            }
            return (-1, string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// 对将要写入日志的 git 参数做兜底脱敏。
    /// 正常情况下凭据已通过环境变量传递、不会进入 args；此处额外防御
    /// 未来有人重新引入 `-c http.extraheader=...` 或 URL 内嵌凭据的写法。
    /// </summary>
    private static string RedactArguments(IReadOnlyList<string> args)
    {
        var redacted = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (arg.StartsWith("http.extraheader=", StringComparison.OrdinalIgnoreCase))
            {
                redacted.Add("http.extraheader=<redacted>");
            }
            else if (arg.Contains("Authorization:", StringComparison.OrdinalIgnoreCase))
            {
                redacted.Add("<redacted-authorization>");
            }
            else if (arg.Contains("://", StringComparison.Ordinal) && arg.Contains('@'))
            {
                // 形如 https://user:token@host/repo.git，保留协议与主机，抹掉凭据
                redacted.Add(System.Text.RegularExpressions.Regex.Replace(
                    arg, @"://[^/@]*@", "://<redacted>@"));
            }
            else
            {
                redacted.Add(arg);
            }
        }

        return string.Join(' ', redacted);
    }

    /// <summary>
    /// 等待输出流读取完成，但最多等一小段时间。
    /// 用于超时场景：此时父进程已被强杀，可能仍有孙进程持有管道，
    /// 不能让读取任务无限阻塞。
    /// </summary>
    private static async Task WaitForStreamsToDrainAsync(params Task<string>[] streams)
    {
        var drain = Task.WhenAll(streams);
        var completed = await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(2)));
        // 无论是否读完都不再等待；未完成的读取任务交给 GC，不影响主流程
        _ = completed;
    }

    /// <summary>
    /// 等待读取任务完成；若已因管道未关闭而挂住，返回空串而不是继续阻塞。
    /// </summary>
    private static async Task<string> AwaitOrEmptyAsync(Task<string> readTask)
    {
        try
        {
            // WaitAsync 不阻塞线程，也不会在同步上下文里死锁
            return await readTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            // 孙进程仍持有管道：放弃等待，返回空串，避免拖住整个同步流程
            return string.Empty;
        }
        catch (Exception)
        {
            // 进程被强杀时读取可能抛异常，视作无输出
            return string.Empty;
        }
    }

}
