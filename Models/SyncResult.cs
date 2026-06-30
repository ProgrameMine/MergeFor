namespace MergeFor.Models;

public enum SyncOperationStatus
{
    Pending,
    Running,
    Succeeded,
    PartialSuccess,
    Failed
}

public class SyncResult
{
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public SyncOperationStatus Status { get; set; } = SyncOperationStatus.Pending;
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string CurrentMessage { get; set; } = string.Empty;
    public List<string> Logs { get; set; } = new();
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 本次同步涉及的目标分支总数。
    /// </summary>
    public int TotalBranches { get; set; }

    /// <summary>
    /// 成功合并的目标分支数。
    /// </summary>
    public int SucceededBranches { get; set; }

    /// <summary>
    /// 合并或推送失败的目标分支数。
    /// </summary>
    public int FailedBranches { get; set; }

    /// <summary>
    /// 因切换分支失败等原因被跳过的目标分支数。
    /// </summary>
    public int SkippedBranches { get; set; }
}
