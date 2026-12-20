namespace MergeFor.Commands;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using MergeFor.ToolWindows;

/// <summary>
/// 打开「同步状态」窗口。
/// 此前该窗口虽然已注册为 ToolWindow，但没有任何命令能打开它，
/// 导致 README 中"通过 扩展 → MergeFor → 同步状态 查看执行结果"实际不可达。
/// </summary>
[VisualStudioContribution]
public class OpenSyncStatusCommand : Command
{
    public override CommandConfiguration CommandConfiguration => new("%MergeFor.OpenSyncStatusCommand.DisplayName%")
    {
        Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu],
        Icon = new(ImageMoniker.KnownValues.StatusInformation, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        await Extensibility.Shell().ShowToolWindowAsync<SyncStatusToolWindow>(false, cancellationToken);
    }
}
