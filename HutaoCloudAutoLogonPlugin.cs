// Copyright (c) 2026 AzhC
// Licensed under the MIT license.

using System.IO;
using System.Reflection;
using Snap.Hutao.Remastered.API.Annotation;
using Snap.Hutao.Remastered.API.Model;

namespace HutaoCloudAutoLogon;

/// <summary>
/// 胡桃云自动登录插件入口。插件自身不做任何联网，登录完全委托给宿主的 <c>HutaoUserOptions.LoginAsync</c>。
/// </summary>
[PluginMain]
public sealed class HutaoCloudAutoLogonPlugin : HutaoPlugin
{
    private AutoLogonWorker? worker;

    public override void OnInstall()
    {
        // 刚安装时还没有任何设置，等待用户在插件设置页填写账号与密码。
    }

    public override void OnLoad(PluginContext context)
    {
        worker = new AutoLogonWorker(context.ServiceProvider, context.PluginService, ResolveRuntimeId());
        worker.RegisterSettings();
    }

    public override void OnEnable()
    {
        SettingsPageCustomizer.Apply();
        worker?.Start();
    }

    public override void OnDisable()
    {
        worker?.Stop();
        SettingsPageCustomizer.Remove();
    }

    public override void OnUninstall()
    {
        worker?.Stop();
        SettingsPageCustomizer.Remove();

        // 卸载时一并删除保存在 Windows 凭据管理器中的密码。
        SecretStore.TryDelete();
    }

    // 运行时插件 ID = .hutao 文件名（不含扩展名）= 主 DLL 文件名；宿主用它作为设置页和设置目录的键。
    private static string ResolveRuntimeId()
    {
        string name = Path.GetFileNameWithoutExtension(Assembly.GetExecutingAssembly().Location);
        return name.Length > 0 ? name : nameof(HutaoCloudAutoLogon);
    }
}
