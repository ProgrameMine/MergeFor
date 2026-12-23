namespace MergeFor.Services;

using System.Diagnostics;
using System.IO;
using System.Text;
using MergeFor.Models;

/// <summary>
/// 交互式凭据助手：识别同步因认证失败时，主动调起系统统一的登录窗口。
///
/// 设计要点：
/// - 只由用户显式触发（命令/按钮），绝不在后台定时任务中自动弹窗。
///   定时同步可能无人值守，弹窗会堆积且无法关闭。
/// - 凭据最终写入系统凭据管理器（Git Credential Manager），
///   由 git 自己读取；本工具不接触、不保存凭据。
/// - GCM 不可用时给出明确指引，而不是静默失败。
/// </summary>
public sealed class CredentialAssistant
{
    /// <summary>识别到的认证失败类型。</summary>
    public enum AuthTarget
    {
        /// <summary>不是认证问题，无需登录。</summary>
        None,

        /// <summary>GitHub（含 GitHub Enterprise）。</summary>
        GitHub,

        /// <summary>Azure DevOps / TFS。</summary>
        AzureDevOps,
    }

    private readonly SyncLogService _log;

    /// <summary>
    /// 登录窗口的最长等待时间。用户可能停留很久，但不能无限等待——
    /// 否则 GCM 挂起时调用方（UI 命令）会一直被占住。
    /// </summary>
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(5);

    public CredentialAssistant(SyncLogService log)
    {
        _log = log;
    }

    /// <summary>
    /// 根据仓库地址判断该用哪套登录流程。
    /// </summary>
    public static AuthTarget DetectTarget(string? repositoryUrl, RepositoryType type)
    {
        if (type == RepositoryType.Tfs)
        {
            return AuthTarget.AzureDevOps;
        }

        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            return AuthTarget.None;
        }

        var url = repositoryUrl.ToLowerInvariant();

        if (url.Contains("dev.azure.com") ||
            url.Contains("visualstudio.com") ||
            url.Contains("/_git/"))
        {
            return AuthTarget.AzureDevOps;
        }

        if (url.Contains("github.com"))
        {
            return AuthTarget.GitHub;
        }

        // 其它托管（GitLab / Bitbucket / 自建）：仍可用通用凭据弹窗
        return AuthTarget.None;
    }

    /// <summary>
    /// 判断当前机器是否具备可用的交互式凭据助手（Git Credential Manager）。
    /// 仅"文件存在"不够：GCM 启动时还需要能找到 git.exe，
    /// 否则会以异常退出（且报错信息本身也可能打印失败）。
    /// 这里通过执行 `--version` 实测，确保后续登录窗口真的能弹出来。
    /// </summary>
    public static bool IsInteractiveHelperAvailable()
    {
        var gcm = FindGcm();
        if (gcm is null)
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(gcm)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--version");

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 主动调起登录窗口。返回 (是否成功, 给用户的说明)。
    /// 此方法会阻塞直到用户完成或关闭登录窗口，调用方需在工作线程中执行。
    /// </summary>
    public async Task<(bool Success, string Message)> PromptLoginAsync(
        AuthTarget target,
        string? repositoryUrl,
        CancellationToken cancellationToken = default)
    {
        var gcm = FindGcm();
        if (gcm is null)
        {
            var hint = target == AuthTarget.AzureDevOps
                ? "未检测到 Git Credential Manager。请安装 Git for Windows（含 GCM），或在「同步设置」中直接填写 PAT。"
                : "未检测到 Git Credential Manager。请安装 Git for Windows（含 GCM），或在「同步设置」中直接填写 Token。";

            await _log.LogWarningAsync($"无法弹出登录窗口：{hint}");
            return (false, hint);
        }

        // GCM 存在但无法正常运行（最常见是 PATH 中找不到 git.exe），
        // 此时指引应是修复环境，而不是"去装 GCM"。
        if (!IsInteractiveHelperAvailable())
        {
            var hint =
                "检测到 Git Credential Manager，但它无法正常运行（通常是环境变量 PATH 中缺少 git.exe）。\n\n"
                + "请在「同步设置」中直接填写 Personal Access Token，"
                + "或修复 Git 安装后重试。";

            await _log.LogWarningAsync($"无法弹出登录窗口：{hint}");
            return (false, hint);
        }

        var args = new List<string>();
        switch (target)
        {
            case AuthTarget.GitHub:
                args.Add("github");
                args.Add("login");
                args.Add("--force");
                // 带上具体租户地址，GitHub Enterprise 也能正确定向
                if (!string.IsNullOrWhiteSpace(repositoryUrl) &&
                    Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var ghUri) &&
                    !ghUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("--url");
                    args.Add($"{ghUri.Scheme}://{ghUri.Host}");
                }
                break;

            case AuthTarget.AzureDevOps:
                // Azure DevOps 走通用凭据获取：GCM 会弹浏览器完成 OAuth
                args.Add("get");
                break;

            default:
                // 通用托管：用 git 自身的凭据填充触发 GCM 弹窗
                args.Clear();
                break;
        }

        await _log.LogInfoAsync(
            $"正在调起登录窗口：目标={target}，地址={repositoryUrl}，命令={gcm} {string.Join(' ', args)}");

        try
        {
            var psi = new ProcessStartInfo(gcm)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = target == AuthTarget.AzureDevOps,
                // GCM 输出为 UTF-8；不指定编码时进程按系统代码页读取，中文会变成乱码
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            // Azure DevOps 的 `get` 从 stdin 读取协议信息
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (false, "无法启动凭据助手进程");
            }

            if (target == AuthTarget.AzureDevOps && repositoryUrl is not null)
            {
                await process.StandardInput.WriteLineAsync("protocol=https");
                await process.StandardInput.WriteLineAsync($"host={new Uri(repositoryUrl).Host}");
                await process.StandardInput.WriteLineAsync();
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            // 登录窗口由用户操作，可能停留较久；但仍要设上限，
            // 避免窗口被关闭或 GCM 自身挂起时无限等待、卡住调用方。
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(LoginTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);

                if (cancellationToken.IsCancellationRequested)
                {
                    return (false, "已取消登录");
                }

                var timeoutMessage =
                    $"登录窗口等待超时（{LoginTimeout.TotalMinutes:F0} 分钟）。"
                    + "若未看到弹窗，请改用「同步设置」直接填写凭据。";
                await _log.LogWarningAsync(timeoutMessage);
                return (false, timeoutMessage);
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (process.ExitCode == 0)
            {
                await _log.LogSuccessAsync($"登录流程已完成：{target}");
                return (true, target switch
                {
                    AuthTarget.GitHub => "GitHub 登录已完成，凭据已保存到系统凭据管理器",
                    AuthTarget.AzureDevOps => "Azure DevOps 登录已完成，凭据已保存到系统凭据管理器",
                    _ => "登录已完成，凭据已保存到系统凭据管理器",
                });
            }

            // 用户主动取消时 GCM 返回非零，这不是错误
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            var cancelled = detail.Contains("cancel", StringComparison.OrdinalIgnoreCase);

            await _log.LogInfoAsync($"登录流程未完成（exit={process.ExitCode}）：{detail.Trim()}");

            return (false, cancelled
                ? "已取消登录"
                : $"登录未能完成：{FirstLine(detail)}");
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消登录");
        }
        catch (Exception ex)
        {
            await _log.LogErrorAsync($"调起登录窗口失败：{ex.Message}", null, ex);
            return (false, $"调起登录窗口失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 查找 Git Credential Manager 可执行文件。
    /// 优先从 PATH 找，其次探测 Git for Windows 的常见安装位置。
    /// </summary>
    private static string? FindGcm()
    {
        // 1) PATH
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, "git-credential-manager.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 非法路径段则跳过
            }
        }

        // 2) Git for Windows 默认安装位置
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Git", "mingw64", "bin", "git-credential-manager.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Git", "mingw64", "libexec", "git-core", "git-credential-manager.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Git", "mingw32", "bin", "git-credential-manager.exe"),
            // 随 git 分发的旧版命名
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Git", "mingw64", "bin", "git-credential-manager-core.exe"),
        };

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 忽略单个候选的探测异常
            }
        }

        return null;
    }

    private static string FirstLine(string text)
    {
        return text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0) ?? text;
    }

    /// <summary>
    /// 尽力结束进程树；失败不影响主流程（进程可能已自行退出）。
    /// </summary>
    private static void TryKill(Process process)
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
            // 忽略：进程可能正好退出
        }
    }
}
