namespace MergeFor.Commands;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Shell;
using MergeFor.Services;
using MergeFor.Models;

[VisualStudioContribution]
public class SyncNowCommand : Command
{
    private readonly SyncScheduler _scheduler;
    private readonly SyncConfigurationService _configService;

    public SyncNowCommand(SyncScheduler scheduler, SyncConfigurationService configService)
    {
        _scheduler = scheduler;
        _configService = configService;
    }

    public override CommandConfiguration CommandConfiguration => new("%MergeFor.SyncNowCommand.DisplayName%")
    {
        Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu],
        Icon = new(ImageMoniker.KnownValues.Sync, IconSettings.IconAndText),
    };

    /// <summary>
    /// 组件实例化时（扩展首次加载）触发配置初始化，确保安装后首次使用即自动创建配置文件。
    /// 加 try-catch 保护：即使初始化失败也允许命令加载。
    /// </summary>
    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _configService.EnsureInitializedAsync();

            // 兜底启动定时调度：即使扩展级 OnInitializedAsync 因时序原因未生效，
            // 命令被注册时也会把定时器拉起来，保证"定时自动同步"真正成立。
            await _scheduler.EnsureStartedAsync();
        }
        catch
        {
            // 初始化失败不阻断命令加载
        }
        await base.InitializeAsync(cancellationToken);
    }

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        var shell = Extensibility.Shell();
        var enabledProfiles = _configService.GetProfiles().Where(p => p.Enabled).ToList();

        if (enabledProfiles.Count == 0)
        {
            await shell.ShowPromptAsync(
                "没有启用的同步配置文件，请先在设置中添加配置。",
                PromptOptions.OK,
                cancellationToken);
            return;
        }

        var results = new List<SyncResult>();
        foreach (var profile in enabledProfiles)
        {
            var result = await _scheduler.ExecuteProfileAsync(profile);
            results.Add(result);
        }

        var successCount = results.Count(r => r.Status == SyncOperationStatus.Succeeded);
        var partialCount = results.Count(r => r.Status == SyncOperationStatus.PartialSuccess);
        var failCount = results.Count(r => r.Status == SyncOperationStatus.Failed);

        var message = $"同步完成！\n成功: {successCount}\n部分成功: {partialCount}\n失败: {failCount}";

        if (failCount > 0 || partialCount > 0)
        {
            var errors = string.Join("\n", results
                .Where(r => r.Status == SyncOperationStatus.Failed || r.Status == SyncOperationStatus.PartialSuccess)
                .Select(r => $"  [{r.ProfileName}] {r.CurrentMessage}"));
            message += $"\n详情:\n{errors}";
        }

        await shell.ShowPromptAsync(message, PromptOptions.OK, cancellationToken);
    }
}
