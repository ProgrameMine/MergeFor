namespace MergeFor.Services;

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MergeFor.Models;

public class SyncConfigurationService
{
    /// <summary>
    /// 配置文件路径。集中定义，避免多处硬编码（OpenSettingsCommand/SyncStatusViewModel 引用此字段）。
    /// </summary>
    public static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MergeFor", "config.json");

    /// <summary>
    /// 配置文件所在目录。
    /// </summary>
    public static readonly string ConfigDirectory =
        Path.GetDirectoryName(ConfigPath) ?? string.Empty;

    private readonly object _lock = new();
    private SyncConfiguration _config = new();

    /// <summary>
    /// 一次性初始化同步原语。使用 SemaphoreSlim（而非 lock + async，避免 VSTHRD003 违规），
    /// 配合 <see cref="_initialized"/> 标志实现"仅首次调用执行 LoadAsync"。
    /// 不依赖 IServiceProvider/JoinableTaskFactory，避免进程外扩展 DI 解析与 JTF 死锁风险。
    /// </summary>
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    /// <summary>
    /// 确保配置已加载（含首次自动创建默认配置文件）。线程安全，多次调用只执行一次加载。
    /// 供 Command/ToolWindow 的 InitializeAsync 调用，使扩展首次加载即初始化配置。
    /// </summary>
    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        await _initLock.WaitAsync();
        try
        {
            if (_initialized) return;
            await LoadAsync();
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// 最近一次加载配置时发生的错误信息（null 表示无错误或尚未加载）。
    /// 配置文件损坏时会回退到空配置并记录错误，避免静默吞异常。
    /// </summary>
    public string? LastLoadError { get; private set; }

    /// <summary>
    /// 当前配置引用。注意：返回引用后调用方枚举 Profiles 可能与其他线程的增删操作竞争，
    /// 需要稳定快照请使用 <see cref="GetProfiles"/>。
    /// </summary>
    public SyncConfiguration Config
    {
        get
        {
            lock (_lock)
            {
                return _config;
            }
        }
    }

    /// <summary>
    /// 返回 Profiles 列表的浅拷贝快照，调用方可安全枚举而不受并发增删影响。
    /// </summary>
    public List<SyncProfile> GetProfiles()
    {
        lock (_lock)
        {
            return _config.Profiles.ToList();
        }
    }

    public async Task LoadAsync()
    {
        try
        {
            EnsureDirectory();

            bool fileExists = File.Exists(ConfigPath);
            string? json = null;
            if (fileExists)
            {
                json = await File.ReadAllTextAsync(ConfigPath);
            }

            lock (_lock)
            {
                if (json is not null)
                {
                    _config = JsonSerializer.Deserialize<SyncConfiguration>(json) ?? CreateDefaultConfiguration();
                    // 解密所有 Profile 的 Token（DPAPI 保护，仅当前用户可解密）
                    foreach (var profile in _config.Profiles)
                    {
                        profile.Token = TokenProtector.Unprotect(profile.Token);
                    }
                }
                else
                {
                    // 首次运行：配置文件不存在，创建默认配置（含禁用的示例 Profile）
                    _config = CreateDefaultConfiguration();
                }
                LastLoadError = null;
            }

            // 首次运行时将默认配置持久化到磁盘，实现"安装后自动初始化配置文件"
            if (!fileExists)
            {
                await SaveAsync();
            }
        }
        catch (Exception ex)
        {
            // 配置损坏时回退到空配置，但记录错误供 UI 展示，避免静默吞异常
            lock (_lock)
            {
                _config = new SyncConfiguration();
                LastLoadError = $"加载配置失败: {ex.Message}";
            }
        }
    }

    /// <summary>
    /// 创建默认配置。包含一个禁用的示例 Profile，演示字段填写方式，供用户参考修改后启用。
    /// </summary>
    private static SyncConfiguration CreateDefaultConfiguration()
    {
        return new SyncConfiguration
        {
            Profiles = new List<SyncProfile>
            {
                new SyncProfile
                {
                    Name = "示例配置（请修改后启用）",
                    Enabled = false, // 默认禁用，避免定时器误触发
                    Type = RepositoryType.Git,
                    RepositoryUrl = "https://github.com/your-org/your-repo.git",
                    LocalPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "MergeForRepos", "your-repo"),
                    Token = null,
                    UserName = null,
                    SourceBranch = "main",
                    TargetBranches = new List<string> { "develop" },
                    ConflictStrategy = MergeConflictStrategy.StopOnConflict,
                    IntervalMinutes = 60,
                    AutoCommit = true,
                    AutoPush = true,
                    CommitMessageTemplate = "Auto-merge {SourceBranch} into {TargetBranch} at {Timestamp}",
                }
            }
        };
    }

    public async Task SaveAsync()
    {
        EnsureDirectory();

        // 在锁内构造加密后的副本，避免长时间持锁进行文件 I/O
        string json;
        lock (_lock)
        {
            // 创建深拷贝并对 Token 加密，避免修改内存中的明文 Token
            var snapshot = new SyncConfiguration
            {
                Profiles = _config.Profiles.Select(p => new SyncProfile
                {
                    Id = p.Id,
                    Name = p.Name,
                    Enabled = p.Enabled,
                    Type = p.Type,
                    RepositoryUrl = p.RepositoryUrl,
                    LocalPath = p.LocalPath,
                    Token = TokenProtector.Protect(p.Token),
                    UserName = p.UserName,
                    SourceBranch = p.SourceBranch,
                    TargetBranches = p.TargetBranches.ToList(),
                    ConflictStrategy = p.ConflictStrategy,
                    IntervalMinutes = p.IntervalMinutes,
                    AutoCommit = p.AutoCommit,
                    AutoPush = p.AutoPush,
                    CommitMessageTemplate = p.CommitMessageTemplate,
                    Status = p.Status,
                }).ToList()
            };
            json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        }

        await File.WriteAllTextAsync(ConfigPath, json);
    }

    public void AddProfile(SyncProfile profile)
    {
        lock (_lock)
        {
            _config.Profiles.Add(profile);
        }
    }

    /// <summary>
    /// 在锁内整体替换 Profiles 列表。供设置窗口保存时调用，避免在锁外 Clear/Add
    /// 引发与 GetProfiles 枚举的并发竞争（N1 修复）。
    /// </summary>
    public void ReplaceProfiles(List<SyncProfile> profiles)
    {
        lock (_lock)
        {
            _config.Profiles.Clear();
            foreach (var p in profiles)
            {
                _config.Profiles.Add(p);
            }
        }
    }

    public void RemoveProfile(string id)
    {
        lock (_lock)
        {
            _config.Profiles.RemoveAll(p => p.Id == id);
        }
    }

    public SyncProfile? GetProfile(string id)
    {
        lock (_lock)
        {
            return _config.Profiles.FirstOrDefault(p => p.Id == id);
        }
    }

    private static void EnsureDirectory()
    {
        if (!string.IsNullOrEmpty(ConfigDirectory) && !Directory.Exists(ConfigDirectory))
        {
            Directory.CreateDirectory(ConfigDirectory);
        }
    }
}

/// <summary>
/// 使用 DPAPI（CurrentUser 范围）加解密 Token，避免明文存储到配置文件。
/// </summary>
public static class TokenProtector
{
    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return plain;
        }

        var data = Encoding.UTF8.GetBytes(plain);
        var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    public static string? Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher))
        {
            return cipher;
        }

        try
        {
            var data = Convert.FromBase64String(cipher);
            var plain = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            // 解密失败说明是明文 Token（旧版本配置或手动编辑），直接返回原值
            return cipher;
        }
    }
}
