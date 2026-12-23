namespace MergeFor.ToolWindows;

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Microsoft.VisualStudio.Extensibility.UI;
using MergeFor.Models;
using MergeFor.Services;

/// <summary>
/// 同步状态窗口的 ViewModel。RemoteUI 要求数据上下文类型必须标注 <see cref="DataContractAttribute"/>，
/// 且每个需要绑定到 XAML 的属性必须标注 <see cref="DataMemberAttribute"/>，
/// 否则属性值/集合变更不会被代理到 VS 宿主进程，导致 UI 不刷新。
/// </summary>
[DataContract]
internal class SyncStatusViewModel : INotifyPropertyChanged
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncResultStore _resultStore;
    private readonly SyncScheduler _scheduler;

    private string _summary = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    [DataMember]
    public string ConfigPath { get; }

    /// <summary>
    /// 日志目录提示文案，含真实绝对路径（已展开，不是 %APPDATA% 占位符）。
    /// </summary>
    [DataMember]
    public string LogDirectoryText => $"完整日志目录：{SyncLogService.DirectoryPath}";

    /// <summary>
    /// 当天日志文件的提示文案，含真实绝对路径。
    /// </summary>
    [DataMember]
    public string CurrentLogFileText => $"今日日志文件：{SyncLogService.CurrentLogFile}";

    [DataMember]
    public ObservableList<ProfileStatusViewModel> Profiles { get; } = new();

    /// <summary>
    /// 顶部汇总文案，例如"共 3 项，成功 2，失败 1"。
    /// </summary>
    [DataMember]
    public string Summary
    {
        get => _summary;
        private set { _summary = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// 当前是否为深色主题。用于在 XAML 中通过 DataTrigger 切换文字颜色。
    /// </summary>
    [DataMember]
    public bool IsDarkTheme { get; } = ThemeDetector.IsDarkTheme();

    /// <summary>刷新：重新读取配置与最近一次结果。</summary>
    [DataMember]
    public AsyncCommand RefreshCommand { get; }

    /// <summary>立即同步全部启用的配置。</summary>
    [DataMember]
    public AsyncCommand SyncAllCommand { get; }

    /// <summary>清空当前展示的结果（不影响配置文件与日志）。</summary>
    [DataMember]
    public AsyncCommand ClearCommand { get; }

    public SyncStatusViewModel(
        SyncConfigurationService configService,
        SyncResultStore resultStore,
        SyncScheduler scheduler)
    {
        _configService = configService;
        _resultStore = resultStore;
        _scheduler = scheduler;
        ConfigPath = SyncConfigurationService.ConfigPath;

        RefreshCommand = new AsyncCommand((_, _) =>
        {
            Refresh();
            return Task.CompletedTask;
        });

        SyncAllCommand = new AsyncCommand(async (_, _) => await SyncAllAsync());

        ClearCommand = new AsyncCommand((_, _) =>
        {
            _resultStore.Clear();
            Refresh();
            return Task.CompletedTask;
        });

        Refresh();
    }

    /// <summary>
    /// 重建列表：展示每一次执行的记录（最新在前），而不是只显示最近一次。
    /// 配置从未执行过的项也会以"未执行"占位出现，避免看起来像"配置丢了"。
    /// </summary>
    public void Refresh()
    {
        Profiles.Clear();

        var profiles = _configService.GetProfiles();
        var profileById = profiles.ToDictionary(p => p.Id, p => p);

        // 1) 先按执行时间倒序展开全部历史记录
        var history = _resultStore.GetHistory();
        foreach (var record in history)
        {
            // 配置可能已被删除；此时仍展示历史，名称取记录里的快照
            profileById.TryGetValue(record.ProfileId, out var profile);
            Profiles.Add(new ProfileStatusViewModel(profile, record));
        }

        // 2) 从未执行过的配置补一条占位，放在末尾
        var executedIds = history.Select(r => r.ProfileId).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in profiles.Where(p => !executedIds.Contains(p.Id)))
        {
            Profiles.Add(new ProfileStatusViewModel(profile, null));
        }

        var succeeded = history.Count(r => r.Status == SyncOperationStatus.Succeeded);
        var partial = history.Count(r => r.Status == SyncOperationStatus.PartialSuccess);
        var failed = history.Count(r => r.Status == SyncOperationStatus.Failed);
        var running = history.Count(r => r.Status == SyncOperationStatus.Running);

        Summary = profiles.Count == 0
            ? "尚未配置任何同步项"
            : history.Count == 0
                ? $"共 {profiles.Count} 项配置，尚无执行记录"
                : $"共 {profiles.Count} 项配置，{history.Count} 条执行记录："
                  + $"成功 {succeeded}，部分成功 {partial}，失败 {failed}"
                  + (running > 0 ? $"，执行中 {running}" : "");

        OnPropertyChanged(nameof(Profiles));
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>
    /// 立即同步所有启用的配置，并在完成后刷新列表。
    /// 与"立即同步合并"命令的区别：这里在窗口内执行并直接回显结果。
    /// </summary>
    private async Task SyncAllAsync()
    {
        var enabled = _configService.GetProfiles().Where(p => p.Enabled).ToList();
        if (enabled.Count == 0)
        {
            Summary = "没有启用的同步项，请先在「同步设置」中启用";
            return;
        }

        Summary = $"正在同步 {enabled.Count} 项...";

        foreach (var profile in enabled)
        {
            try
            {
                await _scheduler.ExecuteProfileAsync(profile);
            }
            catch (Exception ex)
            {
                // 单项异常不应中断其余项
                Summary = $"同步 {profile.Name} 时出错：{ex.Message}";
            }
        }

        Refresh();
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// 单个同步项的展示 ViewModel：配置信息 + 最近一次执行结果。
/// 同样需要 <see cref="DataContractAttribute"/> 以支持 RemoteUI 代理。
/// </summary>
[DataContract]
internal class ProfileStatusViewModel
{
    private readonly SyncProfile? _profile;
    private readonly SyncResult? _result;

    [DataMember]
    public string Name => _profile?.Name ?? _result?.ProfileName ?? "(已删除的配置)";

    [DataMember]
    public string Type => _profile is null
        ? "-"
        : (_profile.Type == RepositoryType.Tfs ? "TFS" : "Git");

    [DataMember]
    public string SourceBranch => _profile?.SourceBranch ?? "-";

    [DataMember]
    public string TargetBranches => _profile is null
        ? "-"
        : (_profile.TargetBranches.Count > 0
            ? string.Join(", ", _profile.TargetBranches)
            : "(未设置)");

    [DataMember]
    public string Schedule => _profile is null
        ? "-"
        : (_profile.Enabled ? $"每 {_profile.IntervalMinutes} 分钟" : "已禁用");

    /// <summary>是否已经执行过（决定状态列显示"未执行"还是真实结果）。</summary>
    public bool HasResult => _result is not null;

    public SyncOperationStatus StatusKind => _result?.Status ?? SyncOperationStatus.Pending;

    [DataMember]
    public string StatusText => _result?.Status switch
    {
        SyncOperationStatus.Running => "执行中",
        SyncOperationStatus.Succeeded => "成功",
        SyncOperationStatus.PartialSuccess => "部分成功",
        SyncOperationStatus.Failed => "失败",
        null => "未执行",
        _ => "等待中",
    };

    [DataMember]
    public string BranchStats => _result is null || _result.TotalBranches == 0
        ? "-"
        : $"成功 {_result.SucceededBranches} / 失败 {_result.FailedBranches} / 跳过 {_result.SkippedBranches}";

    [DataMember]
    public string LastRunAt => _result is null
        ? "-"
        : _result.StartedAt.ToLocalTime().ToString("MM-dd HH:mm:ss");

    [DataMember]
    public string Duration => _result?.CompletedAt is { } completed
        ? $"{(completed - _result.StartedAt).TotalSeconds:F1}s"
        : "-";

    /// <summary>
    /// 本次执行的目标分支（取自执行记录，反映当时实际处理的分支）。
    /// </summary>
    [DataMember]
    public string ExecutedBranches => _result is null || _result.TotalBranches == 0
        ? "-"
        : $"{_result.TotalBranches} 个";

    /// <summary>最近一次的结论/错误信息。</summary>
    [DataMember]
    public string Message => _result is null
        ? "尚未执行"
        : (string.IsNullOrWhiteSpace(_result.ErrorMessage) ? _result.CurrentMessage : _result.ErrorMessage);

    /// <summary>
    /// 用于 UI 着色：成功=绿、部分成功=橙、失败=红、其他=默认。
    /// </summary>
    [DataMember]
    public string StatusColor => _result?.Status switch
    {
        SyncOperationStatus.Succeeded => "#2E7D32",
        SyncOperationStatus.PartialSuccess => "#E65100",
        SyncOperationStatus.Failed => "#C62828",
        SyncOperationStatus.Running => "#1565C0",
        _ => "#808080",
    };

    /// <summary>本次执行的明细（逐行日志）。</summary>
    [DataMember]
    public string Detail => _result is null || _result.Logs.Count == 0
        ? string.Empty
        : string.Join(Environment.NewLine, _result.Logs);

    /// <summary>
    /// <paramref name="profile"/> 可为 null：配置被删除后，历史记录仍需展示。
    /// </summary>
    public ProfileStatusViewModel(SyncProfile? profile, SyncResult? result)
    {
        _profile = profile;
        _result = result;
    }
}
