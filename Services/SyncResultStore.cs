namespace MergeFor.Services;

using System.Collections.Concurrent;
using MergeFor.Models;

/// <summary>
/// 保存每个 Profile 最近一次同步结果，供状态窗口展示。
/// 之所以用 Store 而非单纯的完成事件：事件是瞬时的，
/// 窗口关闭期间发生的结果会丢失；Store 保留了最近状态，
/// 窗口重新打开时能立刻看到上次执行情况。
/// </summary>
public sealed class SyncResultStore
{
    private readonly ConcurrentDictionary<string, SyncResult> _latest = new();

    /// <summary>
    /// 任一 Profile 的结果更新时触发。参数为最新的完整结果。
    /// 注意：可能在后台线程触发，UI 侧需自行切回界面线程。
    /// </summary>
    public event Action<SyncResult>? ResultUpdated;

    /// <summary>记录一次同步结果。</summary>
    public void Record(SyncResult result)
    {
        if (string.IsNullOrEmpty(result.ProfileId))
        {
            return;
        }

        _latest[result.ProfileId] = result;

        // 事件订阅者的异常不能影响同步主流程
        try
        {
            ResultUpdated?.Invoke(result);
        }
        catch
        {
            // 忽略 UI 层异常
        }
    }

    /// <summary>取出指定 Profile 的最近结果；从未执行过则返回 null。</summary>
    public SyncResult? GetLatest(string profileId)
    {
        return _latest.TryGetValue(profileId, out var result) ? result : null;
    }

    /// <summary>清空所有记录（用于配置被重置等场景）。</summary>
    public void Clear() => _latest.Clear();
}
