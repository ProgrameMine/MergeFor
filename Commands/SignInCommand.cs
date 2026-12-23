namespace MergeFor.Commands;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Shell;
using MergeFor.Models;
using MergeFor.Services;

/// <summary>
/// 主动登录：为已配置的仓库调起系统凭据登录窗口。
/// 用于 PAT 过期、或希望改用系统凭据管理器托管凭据的场景。
/// </summary>
[VisualStudioContribution]
public class SignInCommand : Command
{
    private readonly SyncConfigurationService _configService;
    private readonly CredentialAssistant _credentialAssistant;

    public SignInCommand(
        SyncConfigurationService configService,
        CredentialAssistant credentialAssistant)
    {
        _configService = configService;
        _credentialAssistant = credentialAssistant;
    }

    public override CommandConfiguration CommandConfiguration =>
        new("%MergeFor.SignInCommand.DisplayName%")
        {
            Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu],
            Icon = new(ImageMoniker.KnownValues.LoginUser, IconSettings.IconAndText),
        };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        var shell = Extensibility.Shell();

        await _configService.EnsureInitializedAsync();
        var profiles = _configService.GetProfiles();

        if (profiles.Count == 0)
        {
            await shell.ShowPromptAsync(
                "尚未配置任何同步项，请先在「同步设置」中添加。",
                PromptOptions.OK,
                cancellationToken);
            return;
        }

        // 按仓库类型归类，一次登录覆盖同类仓库
        var targets = new List<(CredentialAssistant.AuthTarget Target, string Url)>();
        foreach (var profile in profiles)
        {
            var target = CredentialAssistant.DetectTarget(profile.RepositoryUrl, profile.Type);
            if (target == CredentialAssistant.AuthTarget.None)
            {
                continue;
            }

            if (targets.All(t => t.Target != target))
            {
                targets.Add((target, profile.RepositoryUrl));
            }
        }

        if (targets.Count == 0)
        {
            await shell.ShowPromptAsync(
                "没有需要交互式登录的仓库。若仓库使用自建服务，请直接在「同步设置」中填写凭据。",
                PromptOptions.OK,
                cancellationToken);
            return;
        }

        if (!CredentialAssistant.IsInteractiveHelperAvailable())
        {
            await shell.ShowPromptAsync(
                "未检测到 Git Credential Manager，无法弹出登录窗口。\n\n"
                + "请安装 Git for Windows（自带 GCM），"
                + "或直接在「同步设置」中为对应配置填写 Personal Access Token。",
                PromptOptions.OK,
                cancellationToken);
            return;
        }

        var messages = new List<string>();
        foreach (var (target, url) in targets)
        {
            var (ok, message) = await _credentialAssistant.PromptLoginAsync(
                target, url, cancellationToken);
            messages.Add($"{TargetName(target)}: {message}");
        }

        await shell.ShowPromptAsync(
            string.Join("\n", messages),
            PromptOptions.OK,
            cancellationToken);
    }

    private static string TargetName(CredentialAssistant.AuthTarget target) => target switch
    {
        CredentialAssistant.AuthTarget.GitHub => "GitHub",
        CredentialAssistant.AuthTarget.AzureDevOps => "Azure DevOps",
        _ => "凭据",
    };
}
