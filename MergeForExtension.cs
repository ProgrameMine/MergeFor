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
                displayName: "MergeFor",
                description: "%MergeFor.Extension.Description%"),
    };

    protected override void InitializeServices(IServiceCollection serviceCollection)
    {
        base.InitializeServices(serviceCollection);
        serviceCollection.AddSingleton<SyncConfigurationService>();
        serviceCollection.AddSingleton<GitService>();
        serviceCollection.AddSingleton<TfsService>();
        serviceCollection.AddSingleton<SyncOrchestrator>();
        serviceCollection.AddSingleton<SyncScheduler>();
    }
}
