namespace MergeFor.ToolWindows;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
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

    public event PropertyChangedEventHandler? PropertyChanged;

    [DataMember]
    public string ConfigPath { get; }

    [DataMember]
    public ObservableCollection<ProfileViewModel> Profiles { get; } = new();

    /// <summary>
    /// 当前是否为深色主题。用于在 XAML 中通过 DataTrigger 切换文字颜色。
    /// </summary>
    [DataMember]
    public bool IsDarkTheme { get; } = DetectDarkTheme();

    /// <summary>
    /// 检测当前是否为深色主题。优先读取 VS 注册表主题，失败则回退到 Windows 系统文字颜色。
    /// </summary>
    private static bool DetectDarkTheme()
    {
        try
        {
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
        }
        var textColor = System.Windows.SystemColors.WindowTextColor;
        var brightness = (textColor.R + textColor.G + textColor.B) / 3;
        return brightness > 128;
    }

    public SyncStatusViewModel(SyncConfigurationService configService)
    {
        _configService = configService;
        ConfigPath = SyncConfigurationService.ConfigPath;

        foreach (var profile in _configService.GetProfiles())
        {
            Profiles.Add(new ProfileViewModel(profile));
        }
    }

    public void Refresh()
    {
        Profiles.Clear();
        foreach (var profile in _configService.GetProfiles())
        {
            Profiles.Add(new ProfileViewModel(profile));
        }
        OnPropertyChanged(nameof(Profiles));
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// 单个同步配置的只读展示 ViewModel。同样需要 <see cref="DataContractAttribute"/> 以支持 RemoteUI 代理。
/// </summary>
[DataContract]
internal class ProfileViewModel : INotifyPropertyChanged
{
    private readonly SyncProfile _profile;

    public event PropertyChangedEventHandler? PropertyChanged;

    [DataMember]
    public string Name => _profile.Name;

    [DataMember]
    public string Type => _profile.Type == RepositoryType.Tfs ? "TFS" : "Git";

    [DataMember]
    public string RepositoryUrl => _profile.RepositoryUrl;

    [DataMember]
    public string SourceBranch => _profile.SourceBranch;

    [DataMember]
    public string TargetBranches => string.Join(", ", _profile.TargetBranches);

    [DataMember]
    public string Schedule => $"每 {_profile.IntervalMinutes} 分钟";

    [DataMember]
    public string Enabled => _profile.Enabled ? "是" : "否";

    [DataMember]
    public string ConflictStrategy => _profile.ConflictStrategy switch
    {
        MergeConflictStrategy.StopOnConflict => "遇冲突停止",
        MergeConflictStrategy.UseOurs => "使用本地",
        MergeConflictStrategy.UseTheirs => "使用远程",
        MergeConflictStrategy.AutoMerge => "自动合并",
        _ => "未知"
    };

    public ProfileViewModel(SyncProfile profile)
    {
        _profile = profile;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
