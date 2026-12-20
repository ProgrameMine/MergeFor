namespace MergeFor.ToolWindows;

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
    private readonly TfsService _tfsService;
    private readonly GitService _gitService;
    private string? _errorMessage;
    private string? _testResultMessage;
    private bool _isTesting;
    private ProfileEditViewModel? _selectedProfile;

    public event PropertyChangedEventHandler? PropertyChanged;

    [DataMember]
    public string ConfigPath => SyncConfigurationService.ConfigPath;

    [DataMember]
    public ObservableList<ProfileEditViewModel> Profiles { get; } = new();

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
    /// 检测逻辑见 <see cref="ThemeDetector.IsDarkTheme"/>。
    /// </summary>
    [DataMember]
    public bool IsDarkTheme { get; } = ThemeDetector.IsDarkTheme();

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

    /// <summary>
    /// 测试连接命令：只读校验仓库地址与凭据，不产生任何合并/推送副作用。
    /// 相比"测试同步"，它更适合在填写阶段反复确认地址是否正确。
    /// </summary>
    [DataMember]
    public AsyncCommand TestConnectionCommand { get; }

    public SettingsViewModel(
        SyncConfigurationService configService,
        SyncScheduler scheduler,
        TfsService tfsService,
        GitService gitService)
    {
        _configService = configService;
        _scheduler = scheduler;
        _tfsService = tfsService;
        _gitService = gitService;

        // 换机器/换用户后 DPAPI 无法解密旧 Token：明确提示用户重新填写，
        // 避免用户看到一串乱码 Token 却不知道问题出在哪。
        if (_configService.UndecryptableTokenProfiles.Count > 0)
        {
            ErrorMessage = $"以下配置的 Token 无法在当前账户下解密，请重新填写："
                + string.Join("、", _configService.UndecryptableTokenProfiles);
        }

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

        TestConnectionCommand = new AsyncCommand(async (_, _) => await TestConnectionAsync());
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

            // 提醒：仍有配置的 Token 处于不可解密状态，未重新填写就无法使用
            var stillBroken = Profiles
                .Where(p => p.Profile.TokenState == TokenState.Undecryptable)
                .Select(p => p.Name)
                .ToList();

            ErrorMessage = stillBroken.Count == 0
                ? "保存成功"
                : $"保存成功，但以下配置的 Token 仍无法解密（已原样保留密文，请重新填写 Token）：{string.Join("、", stillBroken)}";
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

    /// <summary>
    /// 测试连接：只读校验地址与凭据，不做合并、不提交、不推送。
    /// 便于用户在填写阶段反复确认仓库地址（尤其 TFS 的项目/仓库段）是否正确。
    /// </summary>
    private async Task TestConnectionAsync()
    {
        if (SelectedProfile is null || IsTesting)
        {
            return;
        }

        IsTesting = true;
        TestResultMessage = "正在测试连接...";

        try
        {
            // 用界面上的当前值（而非已保存的配置）进行校验，方便边改边测
            SelectedProfile.ApplyToProfile();
            var profile = SelectedProfile.Profile;

            if (string.IsNullOrWhiteSpace(profile.RepositoryUrl))
            {
                TestResultMessage = "测试失败：请先填写仓库地址";
                return;
            }

            if (profile.Type == RepositoryType.Tfs)
            {
                // TFS 需要先确认地址能被正确解析，否则后续克隆必然失败
                if (!TfsRepositoryLocation.TryParse(profile.RepositoryUrl, out var location, out var parseError))
                {
                    TestResultMessage = $"地址解析失败：{parseError}";
                    return;
                }

                TestResultMessage = $"地址解析成功：{location!.Project}/{location.Repository}，正在验证访问权限...";
                var (ok, message) = await _tfsService.TestConnectionAsync(profile.RepositoryUrl, profile.Token ?? string.Empty);
                TestResultMessage = message;
                return;
            }

            // Git 模式：直接 ls-remote 验证远端可达与凭据有效
            var gitOk = await _gitService.LsRemoteAsync(profile.RepositoryUrl, profile.Token, profile.UserName);
            TestResultMessage = gitOk
                ? "连接成功：远端可访问"
                : "连接失败：无法访问远端（请检查地址、网络与凭据）";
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

        // 输入校验：检查必填字段，避免无效配置写入文件
        var validationError = ValidateProfiles(profiles);
        if (validationError is not null)
        {
            throw new InvalidOperationException(validationError);
        }

        // N1 修复：通过 ReplaceProfiles 在锁内整体替换，避免锁外 Clear/Add 与并发枚举竞争
        _configService.ReplaceProfiles(profiles);

        await _configService.SaveAsync();

        // N2 修复：保存后刷新定时器，使 IntervalMinutes/Enabled/增删 Profile 立即生效
        _scheduler.StartAllTimers();
    }

    /// <summary>
    /// 校验 Profile 列表，返回错误信息（null 表示通过）。
    /// </summary>
    private static string? ValidateProfiles(List<SyncProfile> profiles)
    {
        if (profiles.Count == 0)
        {
            return null; // 允许空配置
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Name))
            {
                return "配置名称不能为空";
            }
            if (!names.Add(p.Name))
            {
                return $"配置名称重复：{p.Name}";
            }
            if (string.IsNullOrWhiteSpace(p.RepositoryUrl))
            {
                return $"配置 [{p.Name}] 的仓库地址不能为空";
            }
            if (string.IsNullOrWhiteSpace(p.SourceBranch))
            {
                return $"配置 [{p.Name}] 的源分支不能为空";
            }
            if (p.TargetBranches.Count == 0)
            {
                return $"配置 [{p.Name}] 的目标分支不能为空";
            }
            if (p.IntervalMinutes < 1)
            {
                return $"配置 [{p.Name}] 的间隔分钟数不能小于 1";
            }
        }
        return null;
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
