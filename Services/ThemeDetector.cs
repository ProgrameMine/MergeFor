namespace MergeFor.Services;

using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// VS 主题检测工具。
///
/// 检测顺序（逐级回退，任一环节失败都不抛异常）：
/// 1. VS 统一设置中的 environment.visualExperience.colorTheme（VS 17.10+ / 18.x 的权威来源）
/// 2. 旧的 HKCU\...\{版本}_ApplicationPrivateSettings\ColorTheme 注册表键（旧版 VS）
/// 3. Windows 系统文字颜色（兜底猜测）
///
/// 为什么不能只读 HKCU 注册表：VS 2022 起大多使用进程内私有注册表，
/// 主题实际存放在 %LOCALAPPDATA%\Microsoft\VisualStudio\{实例}\privateregistry.bin，
/// 且实例目录名带随机后缀（如 18.0_0b5835f8）。早期实现硬编码
/// "17.0_ApplicationPrivateSettings\ColorTheme"，在 VS 18 上永远命中不了，
/// 于是整套界面只能靠系统颜色猜主题，深浅色判断经常出错（文字与背景同色）。
/// </summary>
public static class ThemeDetector
{
    /// <summary>VS 统一设置里记录主题的键名。</summary>
    private const string UnifiedThemeKey = "environment.visualExperience.colorTheme";

    /// <summary>统一设置值后缀：最近一次已知的统一值。</summary>
    private const string UnifiedValueSuffix = "+LastKnownUnifiedValue";

    /// <summary>
    /// 检测当前是否为深色主题。
    /// </summary>
    public static bool IsDarkTheme()
    {
        // 1) VS 统一设置（最可靠）
        var fromUnified = TryReadUnifiedSetting();
        if (!string.IsNullOrEmpty(fromUnified))
        {
            return IsDarkName(fromUnified);
        }

        // 2) 旧版 HKCU 私有设置
        var fromRegistry = TryReadLegacyRegistry();
        if (!string.IsNullOrEmpty(fromRegistry))
        {
            return IsDarkName(fromRegistry);
        }

        // 3) 兜底：系统文字颜色亮 => 深色背景
        try
        {
            var textColor = SystemColors.WindowTextColor;
            var brightness = (textColor.R + textColor.G + textColor.B) / 3;
            return brightness > 128;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断主题名是否为深色。VS 的主题标识为 light / dark / highContrastLight 等，
    /// 自定义主题则可能是 DisplayName，因此同时匹配常见深色关键词。
    /// </summary>
    private static bool IsDarkName(string? themeName)
    {
        if (string.IsNullOrWhiteSpace(themeName))
        {
            return false;
        }

        var value = themeName.Trim();

        // 高对比度主题在深浅之外，但 VS 的深色高对比度命名为 dark 变体；
        // 这里只关心"背景是否深"，因此 highContrast 需进一步看是否含 light。
        if (value.Contains("light", StringComparison.OrdinalIgnoreCase) &&
            !value.Contains("dark", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return value.Contains("dark", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 读取 VS 统一设置中的主题值。
    /// 数据位于 {APPDATA}\Microsoft\VisualStudio\{实例}\ 下的 settings 数据库，
    /// 但该库为 SQLite/自定义格式，直接解析风险高；这里改为读取
    /// {LOCALAPPDATA}\...\{实例}\privateregistry.bin 中迁移后的统一设置映像。
    /// </summary>
    private static string? TryReadUnifiedSetting()
    {
        try
        {
            foreach (var hivePath in EnumeratePrivateRegistryFiles())
            {
                var value = ReadFromHive(hivePath);
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
        }
        catch
        {
            // 任何异常都回退到下一级探测
        }

        return null;
    }

    /// <summary>
    /// 枚举所有 VS 实例的 privateregistry.bin，按修改时间倒序（最近使用的优先）。
    /// </summary>
    private static IEnumerable<string> EnumeratePrivateRegistryFiles()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(localAppData, "Microsoft", "VisualStudio");
        if (!Directory.Exists(root))
        {
            return [];
        }

        try
        {
            return Directory
                .EnumerateFiles(root, "privateregistry.bin", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .Where(f => f.Exists)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.FullName)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 加载 hive 并查找统一设置里的主题值。
    /// 使用 RegLoadAppKey 以只读方式挂载，卸载由句柄释放完成。
    /// </summary>
    private static string? ReadFromHive(string hivePath)
    {
        IntPtr handle;

        // KEY_READ = 0x20019；REG_OPTION_... = 0
        var rc = RegLoadAppKey(hivePath, out handle, 0x20019, 0, 0);
        if (rc != 0 || handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            using var root = RegistryKey.FromHandle(new SafeRegistryHandle(handle, ownsHandle: true));
            return SearchForThemeValue(root, 0);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 递归查找主题值。限制深度与访问异常，避免在异常 hive 上耗时过久。
    /// </summary>
    private static string? SearchForThemeValue(RegistryKey key, int depth)
    {
        if (depth > 6)
        {
            return null;
        }

        try
        {
            foreach (var valueName in key.GetValueNames())
            {
                if (valueName.StartsWith(UnifiedThemeKey, StringComparison.OrdinalIgnoreCase) &&
                    valueName.EndsWith(UnifiedValueSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (key.GetValue(valueName) is string value && !string.IsNullOrWhiteSpace(value))
                    {
                        return value;
                    }
                }
            }

            foreach (var subKeyName in key.GetSubKeyNames())
            {
                try
                {
                    using var subKey = key.OpenSubKey(subKeyName);
                    if (subKey is null)
                    {
                        continue;
                    }

                    var found = SearchForThemeValue(subKey, depth + 1);
                    if (found is not null)
                    {
                        return found;
                    }
                }
                catch
                {
                    // 单个子键不可读则跳过
                }
            }
        }
        catch
        {
            // 键不可读则跳过
        }

        return null;
    }

    /// <summary>
    /// 读取旧版 VS 的 HKCU 主题键。
    /// 同时尝试多个版本号，避免只认 17.0 而漏掉 16.0 / 18.0。
    /// </summary>
    private static string? TryReadLegacyRegistry()
    {
        foreach (var version in new[] { "18.0", "17.0", "16.0" })
        {
            foreach (var suffix in new[] { "_ApplicationPrivateSettings", "" })
            {
                try
                {
                    var path = $@"Software\Microsoft\VisualStudio\{version}{suffix}\ColorTheme";
                    using var key = Registry.CurrentUser.OpenSubKey(path);
                    if (key?.GetValue("") is string value && !string.IsNullOrWhiteSpace(value))
                    {
                        return value;
                    }
                }
                catch
                {
                    // 继续尝试下一个
                }
            }
        }

        return null;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegLoadAppKey(
        string hiveFile,
        out IntPtr phkResult,
        int samDesired,
        int dwOptions,
        int reserved);
}
