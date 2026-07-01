namespace MergeFor.Services;

using System.Collections.Concurrent;
using System.Diagnostics;
using MergeFor.Models;

public class SyncScheduler : IDisposable
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncOrchestrator _orchestrator;
    private readonly SyncLogService _log;
    private readonly Dictionary<string, Timer> _timers = new();
    /// <summary>
    /// 每个 Profile 一把信号量，防止同一 Profile 的定时回调重入执行（M1 修复）。
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileLocks = new();
    private bool _disposed;

    public event Action<SyncResult>? OnSyncCompleted;

    public SyncScheduler(SyncConfigurationService configService, SyncOrchestrator orchestrator, SyncLogService log)
    {
        _configService = configService;
        _orchestrator = orchestrator;
        _log = log;
    }

    public async Task InitializeAsync()
    {
        await _configService.EnsureInitializedAsync();
        StartAllTimers();
    }

    public void StartAllTimers()
    {
        StopAllTimers();

        // 使用快照枚举，避免与 AddProfile/RemoveProfile 并发修改导致枚举异常（M6 配套）
        foreach (var profile in _configService.GetProfiles())
        {
            if (profile.Enabled)
            {
                StartTimerForProfile(profile);
            }
        }
    }

    public void StopAllTimers()
    {
        foreach (var timer in _timers.Values)
        {
            timer.Dispose();
        }
        _timers.Clear();
    }

    public void StartTimerForProfile(SyncProfile profile)
    {
        if (_timers.ContainsKey(profile.Id))
        {
            _timers[profile.Id].Dispose();
        }

        // 防御 0/负数配置导致 Timer 抛 ArgumentOutOfRangeException 或空转（N5 配套）
        var minutes = profile.IntervalMinutes > 0 ? profile.IntervalMinutes : 60;
        var interval = TimeSpan.FromMinutes(minutes);
        var timer = new Timer(
            _ => _ = SafeExecuteAsync(profile),
            null,
            interval,
            interval);
        _timers[profile.Id] = timer;
    }

    public void StopTimerForProfile(string profileId)
    {
        if (_timers.TryGetValue(profileId, out var timer))
        {
            timer.Dispose();
            _timers.Remove(profileId);
        }
    }

    /// <summary>
    /// 定时回调入口。通过信号量保证同一 Profile 不会重入执行（M1 修复），
    /// 并观察任务异常避免 UnobservedTaskException（M2 修复）。
    /// </summary>
    private async Task SafeExecuteAsync(SyncProfile profile)
    {
        var semaphore = _profileLocks.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1, 1));

        // 上一次同步未完成则跳过本次触发，避免并发操作同一工作目录引发 index.lock 冲突
        if (!await semaphore.WaitAsync(0))
        {
            Debug.WriteLine($"[MergeFor] Profile {profile.Name} 上次同步仍在执行，跳过本次触发");
            _log.LogWarning($"定时触发跳过：上次同步仍在执行", profile.Name);
            return;
        }

        try
        {
            _log.LogInfo("定时触发同步", profile.Name);
            var result = await _orchestrator.ExecuteProfileAsync(profile);
            OnSyncCompleted?.Invoke(result);
        }
        catch (Exception ex)
        {
            // ExecuteProfileAsync 内部已 try-catch，此处仅作兜底，观察异常避免被吞
            Debug.WriteLine($"[MergeFor] 同步任务异常: {ex}");
            _log.LogError($"同步任务异常（调度器兜底）：{ex.Message}", profile.Name, ex);
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>
    /// 手动触发同步（命令行入口）。会等待获取信号量，与定时回调互斥。
    /// </summary>
    public async Task<SyncResult> ExecuteProfileAsync(SyncProfile profile)
    {
        var semaphore = _profileLocks.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync();
        try
        {
            _log.LogInfo("手动触发同步", profile.Name);
            var result = await _orchestrator.ExecuteProfileAsync(profile);
            OnSyncCompleted?.Invoke(result);
            return result;
        }
        finally
        {
            semaphore.Release();
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            StopAllTimers();
            foreach (var semaphore in _profileLocks.Values)
            {
                semaphore.Dispose();
            }
            _profileLocks.Clear();
            _disposed = true;
        }
    }
}
