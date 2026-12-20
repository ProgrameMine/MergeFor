using System.Text;

namespace MergeFor.Models;

public enum RepositoryType
{
    Git,
    Tfs
}

public enum MergeConflictStrategy
{
    StopOnConflict,
    UseOurs,
    UseTheirs,
    AutoMerge
}

public class SyncProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    public RepositoryType Type { get; set; } = RepositoryType.Git;
    public string RepositoryUrl { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public string? Token { get; set; }
    public string? UserName { get; set; }

    /// <summary>
    /// Token 在磁盘上的存储状态（仅运行时使用，不写入配置文件）。
    /// 用于区分"明文 Token"与"加密但当前无法解密的 Token"：
    /// 后者在保存时必须原样写回密文，否则会被当作明文再加密一次，
    /// 导致原始 Token 被永久覆盖而无法恢复。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Services.TokenState TokenState { get; set; } = Services.TokenState.None;

    public string SourceBranch { get; set; } = "main";
    public List<string> TargetBranches { get; set; } = new();
    public MergeConflictStrategy ConflictStrategy { get; set; } = MergeConflictStrategy.StopOnConflict;

    public int IntervalMinutes { get; set; } = 60;
    public bool AutoCommit { get; set; } = true;
    public bool AutoPush { get; set; } = true;
    public string CommitMessageTemplate { get; set; } = "Auto-merge {SourceBranch} into {TargetBranch} at {Timestamp}";
}

public class SyncConfiguration
{
    public List<SyncProfile> Profiles { get; set; } = new();
}
