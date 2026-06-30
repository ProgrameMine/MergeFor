namespace MergeFor.ToolWindows;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using MergeFor.Models;
using MergeFor.Services;

internal class SyncStatusViewModel : INotifyPropertyChanged
{
    private readonly SyncConfigurationService _configService;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string ConfigPath { get; }
    public ObservableCollection<ProfileViewModel> Profiles { get; } = new();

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

internal class ProfileViewModel : INotifyPropertyChanged
{
    private readonly SyncProfile _profile;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name => _profile.Name;
    public string Type => _profile.Type == RepositoryType.Tfs ? "TFS" : "Git";
    public string RepositoryUrl => _profile.RepositoryUrl;
    public string SourceBranch => _profile.SourceBranch;
    public string TargetBranches => string.Join(", ", _profile.TargetBranches);
    public string Schedule => $"每 {_profile.IntervalMinutes} 分钟";
    public string Enabled => _profile.Enabled ? "是" : "否";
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
