namespace MergeFor.Services;

using System.IO;
using System.Text.Json;
using MergeFor.Models;

/// <summary>
/// 保存同步执行历史（每一次执行一条记录），供状态窗口查看。
///
/// 早期实现每个 Profile 只保留"最近一次"结果，历史被不断覆盖，
/// 用户无法回溯某次同步到底做了什么。
/// 现在改为追加式历史，并持久化到磁盘，重启 VS 后仍可查看。
///
/// 持久化位置：%APPDATA%\MergeFor\history.json
/// </summary>
public sealed class SyncResultStore
{
    /// <summary>历史记录保留上限。超出后丢弃最旧的记录，避免文件无限增长。</summary>
    private const int MaxRecords = 500;

    /// <summary>持久化路径，与配置文件同目录。</summary>
    public static readonly string HistoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MergeFor", "history.json");

    private readonly object _lock = new();
    private readonly List<SyncResult> _history = new();

    /// <summary>
    /// 新增一条执行记录时触发。注意可能在后台线程触发。
    /// </summary>
    public event Action<SyncResult>? ResultUpdated;

    public SyncResultStore()
    {
        Load();
    }

    /// <summary>
    /// 记录一次同步结果（追加而非覆盖），并异步落盘。
    /// </summary>
    public void Record(SyncResult result)
    {
        if (string.IsNullOrEmpty(result.ProfileId))
        {
            return;
        }

        lock (_lock)
        {
            _history.Add(result);

            // 超出上限时移除最旧的记录
            if (_history.Count > MaxRecords)
            {
                _history.RemoveRange(0, _history.Count - MaxRecords);
            }
        }

        // 事件订阅者的异常不能影响同步主流程
        try
        {
            ResultUpdated?.Invoke(result);
        }
        catch
        {
            // 忽略 UI 层异常
        }

        Save();
    }

    /// <summary>取出指定 Profile 的最近一次结果；从未执行过则返回 null。</summary>
    public SyncResult? GetLatest(string profileId)
    {
        lock (_lock)
        {
            return _history.LastOrDefault(r =>
                string.Equals(r.ProfileId, profileId, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// 取出指定 Profile 的历史记录，按时间倒序（最新在前）。
    /// <paramref name="profileId"/> 为 null 时返回全部记录。
    /// </summary>
    public List<SyncResult> GetHistory(string? profileId = null, int maxCount = MaxRecords)
    {
        lock (_lock)
        {
            var query = profileId is null
                ? _history
                : _history.Where(r => string.Equals(r.ProfileId, profileId, StringComparison.Ordinal));

            return query
                .OrderByDescending(r => r.StartedAt)
                .Take(maxCount)
                .ToList();
        }
    }

    /// <summary>记录总条数。</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _history.Count;
            }
        }
    }

    /// <summary>清空全部历史（含磁盘文件）。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _history.Clear();
        }

        Save();
    }

    /// <summary>
    /// 从磁盘加载历史。文件损坏时静默回退为空历史，
    /// 不能让历史数据问题阻断插件启动。
    /// </summary>
    private void Load()
    {
        try
        {
            if (!File.Exists(HistoryPath))
            {
                return;
            }

            var json = File.ReadAllText(HistoryPath);
            var records = JsonSerializer.Deserialize<List<SyncResult>>(json);
            if (records is null || records.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                _history.Clear();
                _history.AddRange(records.TakeLast(MaxRecords));
            }
        }
        catch
        {
            // 历史损坏不影响主流程
        }
    }

    /// <summary>
    /// 写盘。失败不影响同步主流程（历史只是辅助信息）。
    /// 先写临时文件再替换，避免写入中断导致文件损坏。
    /// </summary>
    private void Save()
    {
        try
        {
            List<SyncResult> snapshot;
            lock (_lock)
            {
                snapshot = _history.ToList();
            }

            var dir = Path.GetDirectoryName(HistoryPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
            {
                WriteIndented = false,
            });

            var tempPath = HistoryPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Copy(tempPath, HistoryPath, overwrite: true);
            File.Delete(tempPath);
        }
        catch
        {
            // 历史落盘失败不影响同步
        }
    }
}
