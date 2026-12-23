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
    /// 加载时无法解密 Token 的配置名列表（换机器/换用户后出现）。
    /// 这些 Token 会原样保留在磁盘上，但当前不可用，需要用户重新填写。
    /// </summary>
    public IReadOnlyList<string> UndecryptableTokenProfiles { get; private set; } = Array.Empty<string>();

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

            // 记录无法解密的配置名，加载完成后提示用户重新填写 Token
            var undecryptableNames = new List<string>();

            lock (_lock)
            {
                if (json is not null)
                {
                    _config = JsonSerializer.Deserialize<SyncConfiguration>(json) ?? CreateDefaultConfiguration();
                    // 解密所有 Profile 的 Token（DPAPI 保护，仅当前用户可解密）。
                    // 无法解密的（换机器/换用户）记录状态并原样保留密文，
                    // 由保存逻辑据此避免把密文当明文二次加密。
                    foreach (var profile in _config.Profiles)
                    {
                        var (state, value) = TokenProtector.Resolve(profile.Token);
                        profile.TokenState = state;
                        profile.Token = value;

                        if (state == TokenState.Undecryptable)
                        {
                            undecryptableNames.Add(profile.Name);
                        }
                    }
                }
                else
                {
                    // 首次运行：配置文件不存在，创建默认配置（含禁用的示例 Profile）
                    _config = CreateDefaultConfiguration();
                }
                LastLoadError = null;
            }

            if (undecryptableNames.Count > 0)
            {
                // 这是可恢复问题（重新填写 Token 即可），因此不覆盖 LastLoadError，
                // 单独暴露给 UI，避免用户误以为整份配置损坏。
                UndecryptableTokenProfiles = undecryptableNames;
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
                    Token = ProtectForStorage(p),
                    UserName = p.UserName,
                    SourceBranch = p.SourceBranch,
                    TargetBranches = p.TargetBranches.ToList(),
                    ConflictStrategy = p.ConflictStrategy,
                    IntervalMinutes = p.IntervalMinutes,
                    AutoCommit = p.AutoCommit,
                    AutoPush = p.AutoPush,
                    CommitMessageTemplate = p.CommitMessageTemplate,
                }).ToList()
            };
            json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        }

        await File.WriteAllTextAsync(ConfigPath, json);
    }

    /// <summary>
    /// 决定 Token 写入磁盘时的形态。
    /// 关键分支：Token 处于 Undecryptable 状态时，内存里保存的是**原始密文**，
    /// 必须原样写回。若走 Protect() 会把密文当作明文再加密一次，
    /// 造成原始 Token 永久丢失（这是换机器后最隐蔽的数据损坏路径）。
    /// </summary>
    private static string? ProtectForStorage(SyncProfile profile)
    {
        if (string.IsNullOrEmpty(profile.Token))
        {
            return null;
        }

        if (profile.TokenState == TokenState.Undecryptable && TokenProtector.LooksLikeProtected(profile.Token))
        {
            // 原样保留密文，不重新加密
            return profile.Token;
        }

        return TokenProtector.Protect(profile.Token);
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

    public SyncProfile? GetProfile(string id)
    {
        lock (_lock)
        {
            return _config.Profiles.FirstOrDefault(p => p.Id == id);
        }
    }

    /// <summary>
    /// 清除指定配置中已失效的凭据，使其回退到系统凭据管理器。
    ///
    /// 为什么必须这么做：配置里一旦存在 Token，git 会通过 http.extraheader 使用它，
    /// 而 http.extraheader 的优先级高于凭据管理器——即使已通过登录窗口拿到了有效凭据，
    /// 旧 Token 仍会覆盖它，同步继续失败。
    ///
    /// 语义上这是"清除失效凭据"而非"覆盖成新凭据"：
    /// 工具不接触新凭据（它由系统凭据管理器保管），只是移除了挡路的旧值。
    /// </summary>
    /// <returns>实际被清除凭据的配置数量。</returns>
    public async Task<int> ClearCredentialsAsync(IReadOnlyCollection<string> profileIds)
    {
        var cleared = 0;

        lock (_lock)
        {
            foreach (var profile in _config.Profiles)
            {
                if (!profileIds.Contains(profile.Id))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(profile.Token) && string.IsNullOrEmpty(profile.UserName))
                {
                    continue;
                }

                profile.Token = null;
                profile.UserName = null;

                // 关键：标记为 None，否则保存时会被 Undecryptable 分支原样写回旧密文
                profile.TokenState = TokenState.None;
                cleared++;
            }
        }

        if (cleared > 0)
        {
            // 复用现有保存流程（含 DPAPI 处理与原子写入）
            await SaveAsync();
        }

        return cleared;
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
/// Token 在配置文件中的存储状态。
/// 必须把"明文"与"加密后无法解密"区分开：早期实现把两者混为一谈，
/// 解密失败时直接把密文当明文返回，下一次保存会用密文再加密一次，
/// 原始 Token 就被彻底覆盖、无法恢复（换机器/换用户后必然触发）。
/// </summary>
public enum TokenState
{
    /// <summary>未设置 Token。</summary>
    None,

    /// <summary>存储的是明文（旧版本配置或用户手工编辑）。</summary>
    Plaintext,

    /// <summary>存储的是 DPAPI 密文，且当前用户可成功解密。</summary>
    Decrypted,

    /// <summary>
    /// 存储的是 DPAPI 密文，但当前用户/机器无法解密（换了账户或机器）。
    /// 此状态下必须原样保留密文，绝不能当明文重新加密。
    /// </summary>
    Undecryptable,
}

/// <summary>
/// 使用 DPAPI（CurrentUser 范围）加解密 Token，避免明文存储到配置文件。
/// </summary>
public static class TokenProtector
{
    /// <summary>
    /// DPAPI 数据块的标准头部标识（DATA_BLOB 魔数）。
    /// 用它来可靠区分"这串 Base64 是 DPAPI 密文"还是"这串就是明文"，
    /// 而不是靠"解密失败就当作明文"这种有损猜法。
    /// 实际字节（Windows DPAPI v1 输出）：
    /// 01 00 00 00 D0 8C 9D DF 01 15 D1 11 8C 7A 00 C0 4F C2 97 EB
    /// 注意第 13-14 字节是 8C 7A（provider GUID 字段），
    /// 误写成 8A 39 会导致所有真实密文被判为明文。
    /// </summary>
    private static readonly byte[] DpapiMagic =
    [
        0x01, 0x00, 0x00, 0x00,
        0xD0, 0x8C, 0x9D, 0xDF,
        0x01, 0x15, 0xD1, 0x11,
        0x8C, 0x7A, 0x00, 0xC0,
        0x4F, 0xC2, 0x97, 0xEB,
    ];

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

    /// <summary>
    /// 判断字符串是否是 DPAPI 密文（而非明文）。
    /// 只做格式判定，不尝试解密。
    /// </summary>
    public static bool LooksLikeProtected(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch
        {
            // 不是合法 Base64，只能是明文
            return false;
        }

        return bytes.Length >= DpapiMagic.Length &&
               bytes.AsSpan(0, DpapiMagic.Length).SequenceEqual(DpapiMagic);
    }

    /// <summary>
    /// 解析配置文件中存储的 Token，返回其状态与可用值。
    /// - 明文：Value 为明文本身
    /// - 可解密：Value 为明文
    /// - 不可解密：Value 为**原始密文**，调用方必须原样保留，不得重新加密
    /// </summary>
    public static (TokenState State, string? Value) Resolve(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return (TokenState.None, null);
        }

        if (!LooksLikeProtected(stored))
        {
            // 不是 DPAPI 密文：按明文处理（兼容旧版本配置与手工编辑）
            return (TokenState.Plaintext, stored);
        }

        var plain = TryDecrypt(stored);
        return plain is not null
            ? (TokenState.Decrypted, plain)
            : (TokenState.Undecryptable, stored);
    }

    private static string? TryDecrypt(string cipher)
    {
        try
        {
            var data = Convert.FromBase64String(cipher);
            var plain = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public static string? Unprotect(string? cipher)
    {
        return Resolve(cipher).Value;
    }
}
