namespace MergeFor.Services;

using System.Diagnostics;
using System.Text;
using MergeFor.Models;

public class GitService
{
    /// <summary>
    /// 克隆仓库。认证信息通过 http.extraheader 传入，不嵌入 URL，避免 Token 泄露到进程参数或 .git/config。
    /// </summary>
    public async Task<bool> CloneRepositoryAsync(string repoUrl, string localPath, string? token, string? userName)
    {
        var args = BuildAuthArgs(token, userName);
        args.Add("clone");
        args.Add(repoUrl);
        args.Add(localPath);
        return await RunGitCommandAsync(args);
    }

    /// <summary>
    /// 拉取远程更新。需要 Token 才能访问私有仓库。
    /// </summary>
    public async Task<bool> FetchAsync(string localPath, string? token = null, string? userName = null)
    {
        var args = BuildAuthArgs(token, userName);
        args.Add("fetch");
        args.Add("--all");
        return await RunGitCommandAsync(args, localPath);
    }

    /// <summary>
    /// 拉取并合并指定分支。
    /// </summary>
    public async Task<bool> PullAsync(string localPath, string branch, string? token = null, string? userName = null)
    {
        var args = BuildAuthArgs(token, userName);
        args.Add("pull");
        args.Add("origin");
        args.Add(branch);
        return await RunGitCommandAsync(args, localPath);
    }

    public async Task<bool> CheckoutAsync(string localPath, string branch)
    {
        return await RunGitCommandAsync(new List<string> { "checkout", branch }, localPath);
    }

    public async Task<bool> CreateAndCheckoutBranchAsync(string localPath, string branch)
    {
        return await RunGitCommandAsync(new List<string> { "checkout", "-b", branch }, localPath);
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
    /// 提交更改。提交消息通过 stdin 传入（commit -F -），避免消息中特殊字符引发命令注入。
    /// </summary>
    public async Task<bool> CommitAsync(string localPath, string message)
    {
        await RunGitCommandAsync(new List<string> { "add", "-A" }, localPath);
        return await RunGitCommandAsync(new List<string> { "commit", "-F", "-" }, localPath, stdinInput: message);
    }

    public async Task<bool> PushAsync(string localPath, string branch, string? token = null, string? userName = null)
    {
        var args = BuildAuthArgs(token, userName);
        args.Add("push");
        args.Add("origin");
        args.Add(branch);
        return await RunGitCommandAsync(args, localPath);
    }

    public async Task<bool> IsGitRepositoryAsync(string localPath)
    {
        return await RunGitCommandAsync(new List<string> { "rev-parse", "--git-dir" }, localPath, throwOnError: false);
    }

    public async Task<string> GetCurrentBranchAsync(string localPath)
    {
        var (success, output) = await RunGitCommandWithOutputAsync(
            new List<string> { "rev-parse", "--abbrev-ref", "HEAD" }, localPath);
        return success ? output.Trim() : string.Empty;
    }

    /// <summary>
    /// 构造 http.extraheader 认证参数。Token 不再嵌入 URL，避免泄露到进程命令行、.git/config 或日志。
    /// </summary>
    private static List<string> BuildAuthArgs(string? token, string? userName)
    {
        var args = new List<string>();
        if (!string.IsNullOrEmpty(token))
        {
            var user = string.IsNullOrEmpty(userName) ? string.Empty : userName;
            var cred = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{user}:{token}"));
            args.Add("-c");
            args.Add($"http.extraheader=Authorization: Basic {cred}");
        }
        return args;
    }

    private static async Task<bool> RunGitCommandAsync(List<string> args, string? workingDir = null, bool throwOnError = true, string? stdinInput = null)
    {
        var (success, _) = await RunGitCommandWithOutputAsync(args, workingDir, throwOnError, stdinInput);
        return success;
    }

    /// <summary>
    /// 执行 git 命令。使用 ArgumentList 逐参数追加，由 .NET 负责转义，杜绝命令注入。
    /// stdout/stderr 并行读取，避免大输出时缓冲区死锁。
    /// </summary>
    private static async Task<(bool Success, string Output)> RunGitCommandWithOutputAsync(
        List<string> args, string? workingDir = null, bool throwOnError = true, string? stdinInput = null)
    {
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

            if (!string.IsNullOrEmpty(workingDir))
            {
                psi.WorkingDirectory = workingDir;
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return (false, "Failed to start git process");
            }

            // 并行读取 stdout/stderr，防止缓冲区满导致死锁
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (stdinInput is not null)
            {
                await process.StandardInput.WriteAsync(stdinInput);
                process.StandardInput.Close();
            }

            var output = await stdoutTask;
            var error = await stderrTask;
            await process.WaitForExitAsync();

            if (process.ExitCode != 0 && throwOnError)
            {
                return (false, error);
            }

            return (process.ExitCode == 0, output + error);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
