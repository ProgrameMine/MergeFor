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
    private string? _testResultMessage;
    private bool _isTesting;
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

    /// <summary>
    /// 测试同步的结果反馈。
    /// </summary>
    [DataMember]
    public string? TestResultMessage
    {
        get => _testResultMessage;
        private set { _testResultMessage = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// 是否正在执行测试同步。用于禁用按钮，避免重复触发。
    /// </summary>
    [DataMember]
    public bool IsTesting
    {
        get => _isTesting;
        private set { _isTesting = value; OnPropertyChanged(); }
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
            }
        }
    }

    [DataMember]
    public bool HasSelection => SelectedProfile is not null;

    /// <summary>
    /// 当前是否为深色主题。用于在 XAML 中通过 DataTrigger 切换文字颜色。
    /// 检测顺序：VS 注册表主题 -> Windows 系统文字颜色 -> 默认浅色。
    /// </summary>
    [DataMember]
    public bool IsDarkTheme { get; } = DetectDarkTheme();

    /// <summary>
    /// 检测当前是否为深色主题。
    /// 优先读取 VS 主题注册表键，失败则回退到 Windows 系统文字颜色判断。
    /// </summary>
    private static bool DetectDarkTheme()
    {
        try
        {
            // VS 2022 主题存储在注册表中，键值包含 "Dark" 表示深色主题
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\VisualStudio\17.0_ApplicationPrivateSettings\ColorTheme");
            var value = key?.GetValue("") as string;
            if (!string.IsNullOrEmpty(value))
            {
                return value.Contains("Dark", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // 注册表读取失败，回退到系统颜色检测
        }

        // 回退：通过 Windows 系统文字颜色判断（文字颜色亮 = 深色主题）
        var textColor = System.Windows.SystemColors.WindowTextColor;
        var brightness = (textColor.R + textColor.G + textColor.B) / 3;
        return brightness > 128;
    }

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

    /// <summary>
    /// 测试同步命令：保存当前配置并立即触发所选 Profile 的同步，用于验证配置是否正确。
    /// </summary>
    [DataMember]
    public AsyncCommand TestSyncCommand { get; }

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

        TestSyncCommand = new AsyncCommand(async (_, _) => await TestSyncAsync());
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

    /// <summary>
    /// 测试同步：先保存当前配置（应用 UI 修改），再立即触发所选 Profile 的同步。
    /// 用于在配置完成后验证仓库地址、Token、分支等是否正确。
    /// </summary>
    private async Task TestSyncAsync()
    {
        if (SelectedProfile is null || IsTesting) return;

        IsTesting = true;
        TestResultMessage = "正在测试同步...";

        try
        {
            // 先保存配置，使 UI 修改应用到 Profile 并刷新定时器
            await SaveAsync();
            ErrorMessage = "保存成功";

            // 获取保存后的最新 Profile 快照，避免使用过期引用
            var profile = _configService.GetProfile(SelectedProfile.Profile.Id);
            if (profile is null)
            {
                TestResultMessage = "测试失败：配置未找到";
                return;
            }

            // 立即触发同步（与定时回调互斥）
            var result = await _scheduler.ExecuteProfileAsync(profile);

            TestResultMessage = result.Status switch
            {
                SyncOperationStatus.Succeeded =>
                    $"测试成功：{result.CurrentMessage}",
                SyncOperationStatus.PartialSuccess =>
                    $"部分成功：{result.CurrentMessage}",
                _ =>
                    $"测试失败：{result.ErrorMessage ?? result.CurrentMessage}",
            };
        }
        catch (Exception ex)
        {
            TestResultMessage = $"测试失败：{ex.Message}";
        }
        finally
        {
            IsTesting = false;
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

    [DataMember]
    public string? Token
    {
        get => _token;
        set { _token = value; OnPropertyChanged(); }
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
        OnPropertyChanged(nameof(Token));
        OnPropertyChanged(nameof(UserName));
        OnPropertyChanged(nameof(SourceBranch));
        OnPropertyChanged(nameof(TargetBranchesText));
        OnPropertyChanged(nameof(ConflictStrategyName));
        OnPropertyChanged(nameof(IntervalMinutes));
        OnPropertyChanged(nameof(AutoCommit));
        OnPropertyChanged(nameof(AutoPush));
        OnPropertyChanged(nameof(CommitMessageTemplate));
        OnPropertyChanged(nameof(Enabled));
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
