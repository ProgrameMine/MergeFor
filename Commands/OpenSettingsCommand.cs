namespace MergeFor.Commands;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using MergeFor.ToolWindows;

[VisualStudioContribution]
public class OpenSettingsCommand : Command
{
    public override CommandConfiguration CommandConfiguration => new("%MergeFor.SyncSettingsCommand.DisplayName%")
    {
        Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu],
        Icon = new(ImageMoniker.KnownValues.Settings, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        await Extensibility.Shell().ShowToolWindowAsync<SettingsToolWindow>(false, cancellationToken);
    }
}
