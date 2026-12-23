namespace MergeFor.ToolWindows;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;
using MergeFor.Services;

[VisualStudioContribution]
public class SettingsToolWindow : ToolWindow
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncScheduler _scheduler;
    private readonly TfsService _tfsService;
    private readonly GitService _gitService;
    private readonly BranchCatalog _branchCatalog;

    public SettingsToolWindow(
        SyncConfigurationService configService,
        SyncScheduler scheduler,
        TfsService tfsService,
        GitService gitService,
        BranchCatalog branchCatalog)
    {
        _configService = configService;
        _scheduler = scheduler;
        _tfsService = tfsService;
        _gitService = gitService;
        _branchCatalog = branchCatalog;
        // 直接使用字面字符串作为标题。原 "%MergeFor.SettingsToolWindow.DisplayName%" 资源引用
        // 因项目未包含 .resx 资源文件无法解析，导致 Tab 页名显示为字面 %...% 文本。
        Title = "MergeFor 同步设置";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
    };

    /// <summary>
    /// 组件实例化时（扩展首次加载）触发配置初始化，确保安装后首次打开设置窗口即自动创建配置文件。
    /// 加 try-catch 保护：即使初始化失败也允许窗口加载，避免"点击无响应"（窗口不显示无法诊断）。
    /// </summary>
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _configService.EnsureInitializedAsync();
            // 兜底启动定时调度（幂等），与扩展初始化路径互为补充
            await _scheduler.EnsureStartedAsync();
        }
        catch
        {
            // 初始化失败不阻断组件加载，配置错误会在 UI 中通过 LastLoadError 展示
        }
        await base.InitializeAsync(cancellationToken);
    }

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken)
    {
        var viewModel = new SettingsViewModel(
            _configService, _scheduler, _tfsService, _gitService, _branchCatalog);
        return Task.FromResult<IRemoteUserControl>(new SettingsControl(viewModel));
    }
}

internal class SettingsControl : RemoteUserControl
{
    public SettingsControl(SettingsViewModel viewModel)
        : base(viewModel)
    {
    }
}
