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
                description: "定时自动同步TFS/GitHub代码并自动合并Git分支。配置文件位于 %APPDATA%\\MergeFor\\config.json（首次加载自动生成含禁用示例，Token 经 DPAPI 加密）。通过 扩展菜单 → MergeFor → 同步设置 可视化编辑。"),
    };

    protected override void InitializeServices(IServiceCollection serviceCollection)
    {
        base.InitializeServices(serviceCollection);
        serviceCollection.AddSingleton<SyncConfigurationService>();
        serviceCollection.AddSingleton<GitService>();
        serviceCollection.AddSingleton<TfsService>();
        serviceCollection.AddSingleton<SyncLogService>();
        serviceCollection.AddSingleton<SyncOrchestrator>();
        serviceCollection.AddSingleton<SyncScheduler>();
    }
}
