namespace MergeFor.Services;

using System.Collections.Concurrent;
using System.Diagnostics;
using MergeFor.Models;

public class SyncScheduler : IDisposable
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncOrchestrator _orchestrator;
    private readonly SyncLogService _log;
    private readonly SyncResultStore _resultStore;
    private readonly Dictionary<string, Timer> _timers = new();
    /// <summary>
    /// 每个 Profile 一把信号量，防止同一 Profile 的定时回调重入执行（M1 修复）。
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileLocks = new();

    /// <summary>
    /// 保护 <see cref="_timers"/> 的读写。启动路径可能同时来自扩展初始化与设置窗口保存，
    /// 而 Dictionary 不是线程安全的，必须串行化。
    /// </summary>
    private readonly object _timersLock = new();

    /// <summary>
    /// 串行化"启动定时器"这一次性动作，避免扩展初始化的多个入口并发重复启动。
    /// </summary>
    private readonly SemaphoreSlim _startLock = new(1, 1);

    private volatile bool _started;
    private bool _disposed;

    public SyncScheduler(
        SyncConfigurationService configService,
        SyncOrchestrator orchestrator,
        SyncLogService log,
        SyncResultStore resultStore)
    {
        _configService = configService;
        _orchestrator = orchestrator;
        _log = log;
        _resultStore = resultStore;
    }

    /// <summary>
    /// 幂等的启动入口：确保配置已加载，并在首次调用时按配置启动全部定时器。
    /// 供扩展初始化（OnInitializedAsync）和各组件 InitializeAsync 共同调用，
    /// 保证即使某个组件未被实例化，定时同步依然会在扩展加载后自动运行。
    /// </summary>
    public async Task EnsureStartedAsync()
    {
        if (_started || _disposed)
        {
            return;
        }

        await _startLock.WaitAsync();
        try
        {
            if (_started || _disposed)
            {
                return;
            }

            await _configService.EnsureInitializedAsync();
            StartAllTimers();
            _started = true;
            await _log.LogInfoAsync($"定时调度已启动，已启用配置数={_configService.GetProfiles().Count(p => p.Enabled)}");
        }
        finally
        {
            _startLock.Release();
        }
    }

    public void StartAllTimers()
    {
        StopAllTimers();

        // 使用快照枚举，避免与设置窗口的整体替换（ReplaceProfiles）并发修改导致枚举异常
        foreach (var profile in _configService.GetProfiles())
        {
            if (profile.Enabled)
            {
                StartTimerForProfile(profile);
            }
        }

        // 即使当前没有任何启用的 Profile，也标记为已启动：配置加载动作已完成，
        // 后续启用 Profile 会通过设置窗口保存时的 StartAllTimers 生效，
        // 这样可避免 EnsureStartedAsync 反复重建定时器把计时重置。
        _started = true;
    }

    public void StopAllTimers()
    {
        lock (_timersLock)
        {
            foreach (var timer in _timers.Values)
            {
                timer.Dispose();
            }
            _timers.Clear();
        }
    }

    public void StartTimerForProfile(SyncProfile profile)
    {
        lock (_timersLock)
        {
            if (_timers.TryGetValue(profile.Id, out var existing))
            {
                existing.Dispose();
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
            await _log.LogWarningAsync($"定时触发跳过：上次同步仍在执行", profile.Name);
            return;
        }

        try
        {
            await _log.LogInfoAsync("定时触发同步", profile.Name);
            var result = await _orchestrator.ExecuteProfileAsync(profile);
            _resultStore.Record(result);
        }
        catch (Exception ex)
        {
            // ExecuteProfileAsync 内部已 try-catch，此处仅作兜底，观察异常避免被吞
            Debug.WriteLine($"[MergeFor] 同步任务异常: {ex}");
            await _log.LogErrorAsync($"同步任务异常（调度器兜底）：{ex.Message}", profile.Name, ex);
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
            await _log.LogInfoAsync("手动触发同步", profile.Name);
            var result = await _orchestrator.ExecuteProfileAsync(profile);
            _resultStore.Record(result);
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
            _startLock.Dispose();
            _disposed = true;
        }
    }
}
