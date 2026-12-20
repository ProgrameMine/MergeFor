namespace MergeFor.Services;

using System.Collections.Concurrent;
using System.IO;

/// <summary>
/// 按工作目录路径串行化同步操作。
/// 调度器里的锁是按 Profile.Id 分配的，只能防止"同一个 Profile 重入"；
/// 两个 Profile 指向同一个本地路径（很常见：不同源分支、或 Git/TFS 混用）时，
/// 仍会并发操作同一个工作区，触发 index.lock 冲突甚至互相覆盖 HEAD。
/// 这里以规范化后的绝对路径为键，保证同一目录同一时刻只有一个同步在执行。
/// </summary>
public static class WorkingDirectoryLock
{
    /// <summary>
    /// 路径 -> 信号量。条目数量受实际仓库数量限制（通常个位数），
    /// 因此不做回收，避免引入引用计数的复杂度与竞态。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 获取指定目录的独占锁。释放返回值即解锁。
    /// </summary>
    public static async Task<IDisposable> AcquireAsync(string path)
    {
        var key = Normalize(path);
        var semaphore = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync();
        return new Releaser(semaphore);
    }

    /// <summary>
    /// 规范化路径作为锁键：转成绝对路径、去掉末尾分隔符。
    /// Windows 下大小写不敏感，字典已用 OrdinalIgnoreCase 处理。
    /// </summary>
    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            // 非法路径原样作为键，至少保证同一字符串串行化
            return path;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _released;

        public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            _semaphore.Release();
        }
    }
}
