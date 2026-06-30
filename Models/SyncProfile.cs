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

    public string SourceBranch { get; set; } = "main";
    public List<string> TargetBranches { get; set; } = new();
    public MergeConflictStrategy ConflictStrategy { get; set; } = MergeConflictStrategy.StopOnConflict;

    public int IntervalMinutes { get; set; } = 60;
    public bool AutoCommit { get; set; } = true;
    public bool AutoPush { get; set; } = true;
    public string CommitMessageTemplate { get; set; } = "Auto-merge {SourceBranch} into {TargetBranch} at {Timestamp}";

    public string TargetBranchesSummary => TargetBranches.Count > 0
        ? string.Join(", ", TargetBranches)
        : "(未设置)";

    public string Status { get; set; } = "等待中";
}

public class SyncConfiguration
{
    public List<SyncProfile> Profiles { get; set; } = new();
}
