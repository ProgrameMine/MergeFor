namespace MergeFor.ToolWindows;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;
using MergeFor.Services;

[VisualStudioContribution]
public class SyncStatusToolWindow : ToolWindow
{
    private readonly SyncConfigurationService _configService;

    public SyncStatusToolWindow(SyncConfigurationService configService)
    {
        _configService = configService;
        Title = "%MergeFor.SyncStatusToolWindow.DisplayName%";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
    };

    /// <summary>
    /// 组件实例化时（扩展首次加载）触发配置初始化，确保安装后首次打开状态窗口即自动创建配置文件。
    /// 加 try-catch 保护：即使初始化失败也允许窗口加载。
    /// </summary>
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _configService.EnsureInitializedAsync();
        }
        catch
        {
            // 初始化失败不阻断组件加载
        }
        await base.InitializeAsync(cancellationToken);
    }

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken)
    {
        var viewModel = new SyncStatusViewModel(_configService);
        return Task.FromResult<IRemoteUserControl>(new SyncStatusControl(viewModel));
    }
}

internal class SyncStatusControl : RemoteUserControl
{
    public SyncStatusControl(SyncStatusViewModel viewModel)
        : base(viewModel)
    {
    }
}
