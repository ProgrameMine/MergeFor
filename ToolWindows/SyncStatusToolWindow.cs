namespace MergeFor.ToolWindows;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;
using MergeFor.Models;
using MergeFor.Services;

[VisualStudioContribution]
public class SyncStatusToolWindow : ToolWindow
{
    private readonly SyncConfigurationService _configService;
    private readonly SyncScheduler _scheduler;
    private readonly SyncResultStore _resultStore;

    /// <summary>
    /// 当前打开的窗口内容。结果更新时通过它刷新界面；
    /// 窗口关闭后为 null，事件到达时直接忽略。
    /// </summary>
    private SyncStatusControl? _control;

    public SyncStatusToolWindow(
        SyncConfigurationService configService,
        SyncScheduler scheduler,
        SyncResultStore resultStore)
    {
        _configService = configService;
        _scheduler = scheduler;
        _resultStore = resultStore;

        // 使用字面量标题：原 "%MergeFor.SyncStatusToolWindow.DisplayName%" 资源键
        // 在 RemoteUI 宿主中无法解析，Tab 名会显示成字面 %...%（设置窗口此前修过同样问题）。
        Title = "MergeFor 同步状态";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
    };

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
            // 初始化失败不阻断组件加载
        }
        await base.InitializeAsync(cancellationToken);
    }

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken)
    {
        var viewModel = new SyncStatusViewModel(_configService, _resultStore, _scheduler);
        var control = new SyncStatusControl(viewModel);
        _control = control;

        // 订阅结果更新：定时同步或其它入口完成后，窗口自动反映最新状态。
        _resultStore.ResultUpdated -= OnResultUpdated;
        _resultStore.ResultUpdated += OnResultUpdated;

        return Task.FromResult<IRemoteUserControl>(control);
    }

    /// <summary>
    /// 同步结果更新回调。可能发生在后台线程：RemoteUI 的数据更新需经框架代理，
    /// 这里通过 ViewModel 的公开方法重建集合，并由 RemoteUI 负责跨进程同步。
    /// </summary>
    private void OnResultUpdated(SyncResult result)
    {
        try
        {
            _control?.ViewModel?.Refresh();
        }
        catch
        {
            // 界面刷新失败不影响同步本身
        }
    }
}

internal class SyncStatusControl : RemoteUserControl
{
    /// <summary>供窗口在结果更新时触发刷新。</summary>
    public SyncStatusViewModel? ViewModel { get; }

    public SyncStatusControl(SyncStatusViewModel viewModel)
        : base(viewModel)
    {
        ViewModel = viewModel;
    }
}
