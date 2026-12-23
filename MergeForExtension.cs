namespace MergeFor;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.Extensibility;
using MergeFor.Services;

[VisualStudioContribution]
public class MergeForExtension : Extension
{
    public override ExtensionConfiguration ExtensionConfiguration => new()
    {
        Metadata = new(
                id: "MergeFor.d3f8a1b2-9c4e-4f7d-9b2a-5e6f8c1d3a7b",
                version: this.ExtensionAssemblyVersion,
                publisherName: "MoYun",
                displayName: "MergeFor 自动同步合并工具",
                description: "定时自动同步TFS/GitHub代码并自动合并Git分支。配置文件位于 APPDATA\\MergeFor\\config.json（首次加载自动生成含禁用示例，Token 经 DPAPI 加密）。通过 扩展菜单 → MergeFor → 同步设置 可视化编辑。"),
    };

    protected override void InitializeServices(IServiceCollection serviceCollection)
    {
        base.InitializeServices(serviceCollection);
        serviceCollection.AddSingleton<SyncConfigurationService>();
        serviceCollection.AddSingleton<GitService>();
        serviceCollection.AddSingleton<TfsService>();
        serviceCollection.AddSingleton<SyncLogService>();
        serviceCollection.AddSingleton<SyncResultStore>();
        serviceCollection.AddSingleton<CredentialAssistant>();
        serviceCollection.AddSingleton<BranchCatalog>();
        serviceCollection.AddSingleton<SyncOrchestrator>();
        serviceCollection.AddSingleton<SyncScheduler>();
    }

    /// <summary>
    /// 扩展加载完成时启动定时调度。
    /// 这是"定时自动同步"的关键挂载点：此前 SyncScheduler.InitializeAsync 没有任何调用方，
    /// 导致只有在设置窗口点过"保存"之后定时器才会启动，重启 VS 后自动同步就失效了。
    /// 这里用幂等的 EnsureStartedAsync，与各组件 InitializeAsync 中的调用互为兜底，重复调用无副作用。
    /// </summary>
    protected override async Task OnInitializedAsync(VisualStudioExtensibility extensibility, CancellationToken cancellationToken)
    {
        await base.OnInitializedAsync(extensibility, cancellationToken);

        try
        {
            // ServiceProvider 在 OnInitializedAsync 阶段应已构建完成，但为稳妥仍做空值保护。
            var scheduler = ServiceProvider?.GetService<SyncScheduler>();
            if (scheduler is not null)
            {
                await scheduler.EnsureStartedAsync();
            }
        }
        catch
        {
            // 启动失败不能阻断扩展加载，否则命令与窗口都不可用、用户无从排查。
            // 后续任一组件初始化时会再次尝试 EnsureStartedAsync，可自愈。
        }
    }
}
