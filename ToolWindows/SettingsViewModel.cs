namespace MergeFor.ToolWindows;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using Microsoft.VisualStudio.Extensibility.UI;
using MergeFor.Models;
using MergeFor.Services;

/// <summary>
/// 设置窗口的 ViewModel。RemoteUI 要求数据上下文类型必须标注 <see cref="DataContractAttribute"/>，
/// 且每个需要绑定到 XAML 的属性必须标注 <see cref="DataMemberAttribute"/>，
/// 否则属性值/集合变更/命令调用均不会被代理到 VS 宿主进程，导致 UI 无响应。
/// </summary>
[DataContract]
internal class SettingsViewModel : INotifyPropertyChanged
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncScheduler _scheduler;
    private string? _errorMessage;
    private ProfileEditViewModel? _selectedProfile;

    public event PropertyChangedEventHandler? PropertyChanged;

    [DataMember]
    public string ConfigPath => SyncConfigurationService.ConfigPath;

    [DataMember]
    public ObservableCollection<ProfileEditViewModel> Profiles { get; } = new();

    /// <summary>
    /// 保存操作的反馈信息（成功/失败）。N6 修复：避免 fire-and-forget 吞异常。
    /// </summary>
    [DataMember]
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set { _errorMessage = value; OnPropertyChanged(); }
    }

    [DataMember]
    public ProfileEditViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (_selectedProfile != value)
            {
                _selectedProfile = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelection));
                // 选中项变化后主动通知 RemoteUI 宿主重新求值 CanExecute，
                // 使删除按钮在选中/未选中之间正确切换启用状态。
                DeleteCommand.RaiseCanExecuteChanged();
            }
        }
    }

    [DataMember]
    public bool HasSelection => SelectedProfile is not null;

    /// <summary>
    /// 使用 RemoteUI 官方 <see cref="AsyncCommand"/> 替代自定义 RelayCommand。
/// 自定义 ICommand 实现持有的委托不可序列化，RemoteUI 无法正确代理；
/// AsyncCommand 由框架提供，内置跨进程代理支持。
    /// </summary>
    [DataMember]
    public AsyncCommand AddCommand { get; }

    [DataMember]
    public AsyncCommand DeleteCommand { get; }

    [DataMember]
    public AsyncCommand SaveCommand { get; }

    public SettingsViewModel(SyncConfigurationService configService, SyncScheduler scheduler)
    {
        _configService = configService;
        _scheduler = scheduler;

        // N8 修复：使用快照枚举，避免与并发增删竞争
        foreach (var profile in _configService.GetProfiles())
        {
            Profiles.Add(new ProfileEditViewModel(profile));
        }

        AddCommand = new AsyncCommand((_, _) =>
        {
            AddProfile();
            return Task.CompletedTask;
        });

        DeleteCommand = new AsyncCommand((_, _) =>
        {
            DeleteProfile();
            return Task.CompletedTask;
        });

        SaveCommand = new AsyncCommand(async (_, _) => await SaveWithFeedbackAsync());
    }

    private void AddProfile()
    {
        var profile = new SyncProfile
        {
            Name = $"新配置 {Profiles.Count + 1}",
            Enabled = true,
            Type = RepositoryType.Git,
            SourceBranch = "main",
            ConflictStrategy = MergeConflictStrategy.StopOnConflict,
            IntervalMinutes = 60,
            AutoCommit = true,
            AutoPush = true,
            CommitMessageTemplate = "Auto-merge {SourceBranch} into {TargetBranch} at {Timestamp}",
        };

        var vm = new ProfileEditViewModel(profile);
        Profiles.Add(vm);
        SelectedProfile = vm;
    }

    private void DeleteProfile()
    {
        if (SelectedProfile is null) return;
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.LastOrDefault();
    }

    /// <summary>
    /// 保存并展示结果反馈（N6 修复）。
    /// </summary>
    private async Task SaveWithFeedbackAsync()
    {
        try
        {
            await SaveAsync();
            ErrorMessage = "保存成功";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"保存失败: {ex.Message}";
        }
    }

    private async Task SaveAsync()
    {
        // 先在 VM 侧收集 Profile 列表（含 ApplyToProfile 后的状态）
        var profiles = new List<SyncProfile>();
        foreach (var vm in Profiles)
        {
            vm.ApplyToProfile();
            profiles.Add(vm.Profile);
        }

        // N1 修复：通过 ReplaceProfiles 在锁内整体替换，避免锁外 Clear/Add 与并发枚举竞争
        _configService.ReplaceProfiles(profiles);

        await _configService.SaveAsync();

        // N2 修复：保存后刷新定时器，使 IntervalMinutes/Enabled/增删 Profile 立即生效
        _scheduler.StartAllTimers();
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// 单个同步配置的编辑 ViewModel。同样需要 <see cref="DataContractAttribute"/> 以支持 RemoteUI 代理。
/// </summary>
[DataContract]
internal class ProfileEditViewModel : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private RepositoryType _type;
    private string _repositoryUrl = string.Empty;
    private string _localPath = string.Empty;
    private string? _token;
    private string? _userName;
    private string _sourceBranch = "main";
    private string _targetBranchesText = string.Empty;
    private MergeConflictStrategy _conflictStrategy;
    private int _intervalMinutes = 60;
    private bool _autoCommit = true;
    private bool _autoPush = true;
    private string _commitMessageTemplate = "Auto-merge {SourceBranch} into {TargetBranch} at {Timestamp}";
    private bool _enabled = true;
    private bool _isTokenVisible;

    /// <summary>
    /// 原始 Profile 引用，仅在扩展进程内使用，不标注 [DataMember]（SyncProfile 非 DataContract 类型）。
    /// </summary>
    public SyncProfile Profile { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    [DataMember]
    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public RepositoryType Type
    {
        get => _type;
        set { _type = value; OnPropertyChanged(); OnPropertyChanged(nameof(TypeName)); }
    }

    [DataMember]
    public string RepositoryUrl
    {
        get => _repositoryUrl;
        set { _repositoryUrl = value; OnPropertyChanged(); }
    }

    [DataMember]
    public string LocalPath
    {
        get => _localPath;
        set { _localPath = value; OnPropertyChanged(); }
    }

    public string? Token
    {
        get => _token;
        set { _token = value; OnPropertyChanged(); OnPropertyChanged(nameof(TokenDisplay)); }
    }

    [DataMember]
    public string? UserName
    {
        get => _userName;
        set { _userName = value; OnPropertyChanged(); }
    }

    [DataMember]
    public string SourceBranch
    {
        get => _sourceBranch;
        set { _sourceBranch = value; OnPropertyChanged(); }
    }

    [DataMember]
    public string TargetBranchesText
    {
        get => _targetBranchesText;
        set { _targetBranchesText = value; OnPropertyChanged(); }
    }

    public MergeConflictStrategy ConflictStrategy
    {
        get => _conflictStrategy;
        set { _conflictStrategy = value; OnPropertyChanged(); OnPropertyChanged(nameof(ConflictStrategyName)); }
    }

    /// <summary>
    /// 定时间隔（分钟）。N5 修复：限制最小为 1，防止 0/负数导致 Timer 异常或空转。
    /// </summary>
    [DataMember]
    public int IntervalMinutes
    {
        get => _intervalMinutes;
        set
        {
            if (value < 1) value = 1;
            _intervalMinutes = value;
            OnPropertyChanged();
        }
    }

    [DataMember]
    public bool AutoCommit
    {
        get => _autoCommit;
        set { _autoCommit = value; OnPropertyChanged(); }
    }

    [DataMember]
    public bool AutoPush
    {
        get => _autoPush;
        set { _autoPush = value; OnPropertyChanged(); }
    }

    [DataMember]
    public string CommitMessageTemplate
    {
        get => _commitMessageTemplate;
        set { _commitMessageTemplate = value; OnPropertyChanged(); }
    }

    [DataMember]
    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// 是否以明文显示 Token。默认 false（掩码显示，只读），勾选后可编辑（N4 修复）。
    /// </summary>
    [DataMember]
    public bool IsTokenVisible
    {
        get => _isTokenVisible;
        set
        {
            _isTokenVisible = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotTokenVisible));
            OnPropertyChanged(nameof(TokenDisplay));
        }
    }

    /// <summary>
    /// IsTokenVisible 的反值，用于绑定 TextBox.IsReadOnly。
    /// </summary>
    [DataMember]
    public bool IsNotTokenVisible => !_isTokenVisible;

    /// <summary>
    /// Token 的显示值：明文模式下返回真实 Token，掩码模式下返回圆点串（N4 修复）。
    /// </summary>
    [DataMember]
    public string TokenDisplay
    {
        get => _isTokenVisible
            ? (_token ?? string.Empty)
            : (string.IsNullOrEmpty(_token) ? string.Empty : new string('•', _token.Length));
        set
        {
            // 仅明文模式下接受编辑写入
            if (_isTokenVisible)
            {
                _token = value;
                OnPropertyChanged();
            }
        }
    }

    [DataMember]
    public string TypeName
    {
        get => Type == RepositoryType.Tfs ? "TFS" : "Git";
        set
        {
            Type = value == "TFS" ? RepositoryType.Tfs : RepositoryType.Git;
            OnPropertyChanged();
        }
    }

    [DataMember]
    public string ConflictStrategyName
    {
        get => ConflictStrategy switch
        {
            MergeConflictStrategy.StopOnConflict => "遇冲突停止",
            MergeConflictStrategy.UseOurs => "使用本地",
            MergeConflictStrategy.UseTheirs => "使用远程",
            MergeConflictStrategy.AutoMerge => "自动合并",
            _ => "遇冲突停止"
        };
        set
        {
            ConflictStrategy = value switch
            {
                "使用本地" => MergeConflictStrategy.UseOurs,
                "使用远程" => MergeConflictStrategy.UseTheirs,
                "自动合并" => MergeConflictStrategy.AutoMerge,
                _ => MergeConflictStrategy.StopOnConflict
            };
            OnPropertyChanged();
        }
    }

    public ProfileEditViewModel(SyncProfile profile)
    {
        Profile = profile;
        LoadFromProfile();
    }

    public void LoadFromProfile()
    {
        _name = Profile.Name;
        _type = Profile.Type;
        _repositoryUrl = Profile.RepositoryUrl;
        _localPath = Profile.LocalPath;
        _token = Profile.Token;
        _userName = Profile.UserName;
        _sourceBranch = Profile.SourceBranch;
        _targetBranchesText = string.Join(", ", Profile.TargetBranches);
        _conflictStrategy = Profile.ConflictStrategy;
        _intervalMinutes = Profile.IntervalMinutes;
        _autoCommit = Profile.AutoCommit;
        _autoPush = Profile.AutoPush;
        _commitMessageTemplate = Profile.CommitMessageTemplate;
        _enabled = Profile.Enabled;

        // 逐个通知 [DataMember] 属性，确保 RemoteUI 刷新所有绑定
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(TypeName));
        OnPropertyChanged(nameof(RepositoryUrl));
        OnPropertyChanged(nameof(LocalPath));
        OnPropertyChanged(nameof(UserName));
        OnPropertyChanged(nameof(SourceBranch));
        OnPropertyChanged(nameof(TargetBranchesText));
        OnPropertyChanged(nameof(ConflictStrategyName));
        OnPropertyChanged(nameof(IntervalMinutes));
        OnPropertyChanged(nameof(AutoCommit));
        OnPropertyChanged(nameof(AutoPush));
        OnPropertyChanged(nameof(CommitMessageTemplate));
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(IsTokenVisible));
        OnPropertyChanged(nameof(IsNotTokenVisible));
        OnPropertyChanged(nameof(TokenDisplay));
    }

    public void ApplyToProfile()
    {
        Profile.Name = _name;
        Profile.Type = _type;
        Profile.RepositoryUrl = _repositoryUrl;
        Profile.LocalPath = _localPath;
        Profile.Token = _token;
        Profile.UserName = _userName;
        Profile.SourceBranch = _sourceBranch;
        Profile.TargetBranches = _targetBranchesText
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        Profile.ConflictStrategy = _conflictStrategy;
        Profile.IntervalMinutes = _intervalMinutes;
        Profile.AutoCommit = _autoCommit;
        Profile.AutoPush = _autoPush;
        Profile.CommitMessageTemplate = _commitMessageTemplate;
        Profile.Enabled = _enabled;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
