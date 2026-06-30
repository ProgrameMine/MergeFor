namespace MergeFor.ToolWindows;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MergeFor.Models;
using MergeFor.Services;

internal class SettingsViewModel : INotifyPropertyChanged
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncScheduler _scheduler;
    private string? _errorMessage;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string ConfigPath => SyncConfigurationService.ConfigPath;
    public ObservableCollection<ProfileEditViewModel> Profiles { get; } = new();

    /// <summary>
    /// 保存操作的反馈信息（成功/失败）。N6 修复：避免 fire-and-forget 吞异常。
    /// </summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set { _errorMessage = value; OnPropertyChanged(); }
    }

    private ProfileEditViewModel? _selectedProfile;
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

    public bool HasSelection => SelectedProfile is not null;

    public ICommand AddCommand { get; }
    // 声明为 RelayCommand 以便在选中项变化时调用 RaiseCanExecuteChanged 重新启用按钮。
    public RelayCommand DeleteCommand { get; }
    public ICommand SaveCommand { get; }

    public SettingsViewModel(SyncConfigurationService configService, SyncScheduler scheduler)
    {
        _configService = configService;
        _scheduler = scheduler;

        // N8 修复：使用快照枚举，避免与并发增删竞争
        foreach (var profile in _configService.GetProfiles())
        {
            Profiles.Add(new ProfileEditViewModel(profile));
        }

        AddCommand = new RelayCommand(_ => AddProfile());
        DeleteCommand = new RelayCommand(_ => DeleteProfile(), _ => HasSelection);
        // N6 修复：保存通过反馈包装方法执行，捕获异常并展示
        SaveCommand = new RelayCommand(_ => { _ = SaveWithFeedbackAsync(); });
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

    public SyncProfile Profile { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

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

    public string RepositoryUrl
    {
        get => _repositoryUrl;
        set { _repositoryUrl = value; OnPropertyChanged(); }
    }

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

    public string? UserName
    {
        get => _userName;
        set { _userName = value; OnPropertyChanged(); }
    }

    public string SourceBranch
    {
        get => _sourceBranch;
        set { _sourceBranch = value; OnPropertyChanged(); }
    }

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

    public bool AutoCommit
    {
        get => _autoCommit;
        set { _autoCommit = value; OnPropertyChanged(); }
    }

    public bool AutoPush
    {
        get => _autoPush;
        set { _autoPush = value; OnPropertyChanged(); }
    }

    public string CommitMessageTemplate
    {
        get => _commitMessageTemplate;
        set { _commitMessageTemplate = value; OnPropertyChanged(); }
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// 是否以明文显示 Token。默认 false（掩码显示，只读），勾选后可编辑（N4 修复）。
    /// </summary>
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
    public bool IsNotTokenVisible => !_isTokenVisible;

    /// <summary>
    /// Token 的显示值：明文模式下返回真实 Token，掩码模式下返回圆点串（N4 修复）。
    /// </summary>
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

    public string TypeName
    {
        get => Type == RepositoryType.Tfs ? "TFS" : "Git";
        set
        {
            Type = value == "TFS" ? RepositoryType.Tfs : RepositoryType.Git;
            OnPropertyChanged();
        }
    }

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
        OnPropertyChanged(null);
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

internal class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    // 远程 UI（RemoteUI）下扩展进程无 WPF 消息泵，CommandManager.RequerySuggested 永远不会触发，
    // 导致 CanExecute 仅在绑定时求值一次、之后不再更新（DeleteCommand 因此永久禁用）。
    // 改为显式事件，由调用方在状态变化时主动调用 RaiseCanExecuteChanged 通知宿主进程重新求值。
    public event EventHandler? CanExecuteChanged;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);

    /// <summary>
    /// 显式触发 CanExecuteChanged，通知 RemoteUI 宿主进程重新查询 CanExecute 以刷新按钮启用状态。
    /// </summary>
    public void RaiseCanExecuteChanged()
    {
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
