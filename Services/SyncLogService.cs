namespace MergeFor.Services;

using System.IO;
using System.Text;

/// <summary>
/// 同步日志服务。将执行日志写入与配置文件相同的目录（%APPDATA%\MergeFor\logs\）。
/// 采用按天滚动文件策略：sync-YYYY-MM-DD.log。
/// 线程安全：通过 SemaphoreSlim 串行化文件写入，避免多 Profile 并发交错。
/// </summary>
public sealed class SyncLogService
{
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MergeFor", "logs");

    private static readonly string LogFilePattern = "sync-{0:yyyy-MM-dd}.log";

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>
    /// 当前日志文件路径（按天滚动）。
    /// </summary>
    public static string CurrentLogFile =>
        Path.Combine(LogDirectory, string.Format(LogFilePattern, DateTime.Today));

    /// <summary>
    /// 日志目录的绝对路径。
    /// 供界面展示真实位置，避免在提示文案里写 %APPDATA% 这类未展开的占位符。
    /// </summary>
    public static string DirectoryPath => LogDirectory;

    /// <summary>
    /// 写入信息级日志。
    /// </summary>
    public Task LogInfoAsync(string message, string? profileName = null) =>
        WriteAsync("INFO", profileName, message, null);

    /// <summary>
    /// 写入成功级日志。
    /// </summary>
    public Task LogSuccessAsync(string message, string? profileName = null) =>
        WriteAsync("SUCCESS", profileName, message, null);

    /// <summary>
    /// 写入警告级日志。
    /// </summary>
    public Task LogWarningAsync(string message, string? profileName = null) =>
        WriteAsync("WARN", profileName, message, null);

    /// <summary>
    /// 写入错误级日志（带异常详细信息，含堆栈）。
    /// </summary>
    public Task LogErrorAsync(string message, string? profileName = null, Exception? ex = null) =>
        WriteAsync("ERROR", profileName, message, ex);

    /// <summary>
    /// 确保日志目录存在。
    /// </summary>
    private static void EnsureDirectory()
    {
        if (!Directory.Exists(LogDirectory))
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
            }
            catch
            {
                // 创建失败则忽略，避免日志机制本身导致主流程崩溃
            }
        }
    }

    /// <summary>
    /// 异步写入日志。
    /// </summary>
    private async Task WriteAsync(string level, string? profileName, string message, Exception? ex)
    {
        EnsureDirectory();
        CleanupOldLogs();
        var line = FormatLine(level, profileName, message, ex);

        await _writeLock.WaitAsync();
        try
        {
            await File.AppendAllTextAsync(CurrentLogFile, line, Encoding.UTF8);
        }
        catch
        {
            // 日志写入失败不抛出，避免影响同步主流程
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// 清理超过 30 天的旧日志文件，避免日志目录无限增长。
    /// 在每次写入时触发，失败不抛出。
    /// </summary>
    private static void CleanupOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogDirectory))
            {
                return;
            }

            var cutoff = DateTime.Today.AddDays(-30);
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "sync-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // 单个文件删除失败不阻断
                    }
                }
            }
        }
        catch
        {
            // 清理失败不阻断日志写入
        }
    }

    /// <summary>
    /// 格式化日志行：[时间] [级别] [Profile] 消息 + 异常详细信息（多行）。
    /// </summary>
    private static string FormatLine(string level, string? profileName, string message, Exception? ex)
    {
        var sb = new StringBuilder();
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

        sb.Append('[').Append(timestamp).Append("] ");
        sb.Append('[').Append(level).Append("] ");

        if (!string.IsNullOrEmpty(profileName))
        {
            sb.Append('[').Append(profileName).Append("] ");
        }

        sb.AppendLine(message);

        if (ex is not null)
        {
            sb.Append("  异常类型: ").AppendLine(ex.GetType().FullName);
            sb.Append("  异常消息: ").AppendLine(ex.Message);
            if (ex.StackTrace is not null)
            {
                sb.Append("  堆栈跟踪:");
                sb.AppendLine(ex.StackTrace);
            }
            if (ex.InnerException is not null)
            {
                sb.Append("  内部异常: ").Append(ex.InnerException.GetType().FullName);
                sb.Append(": ").AppendLine(ex.InnerException.Message);
            }
        }

        return sb.ToString();
    }
}
