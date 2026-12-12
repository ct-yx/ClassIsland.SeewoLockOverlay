using System.Security.Principal;
using Avalonia;
using Avalonia.Threading;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SeewoLockOverlay.Services;
using SeewoLockOverlay.Views.SettingsPages;

namespace SeewoLockOverlay;

/// <summary>
/// 插件入口：注册设置页，等宿主启动完成后拉起覆盖控制器。
/// </summary>
[PluginEntrance]
public class Plugin : PluginBase
{
    internal static OverlayService? Overlay { get; private set; }

    internal static BurstKiller? Burst { get; private set; }

    internal static PluginSettings Settings { get; private set; } = new();

    internal static string ConfigFolder { get; private set; } = ".";

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        services.AddSettingsPage<OverlaySettingsPage>();

        ConfigFolder = string.IsNullOrEmpty(PluginConfigFolder) ? "." : PluginConfigFolder;
        Settings = PluginSettings.Load(ConfigFolder);

        if (Application.Current is AppBase app)
        {
            app.AppStarted += OnAppStarted;
            app.AppStopping += OnAppStopping;
        }
    }

    private static void OnAppStarted(object? sender, EventArgs e)
    {
        // AppStarted 触发时主界面还不一定建好，等一轮消息循环
        Dispatcher.UIThread.Post(() =>
        {
            Overlay = new OverlayService();
            Overlay.Start();

            SetBurstEnabled(Settings.EnableBurstKill);
        }, DispatcherPriority.Background);
    }

    private static void OnAppStopping(object? sender, EventArgs e)
    {
        Overlay?.Stop();

        Burst?.Dispose();
        Burst = null;
    }

    internal static void SetBurstEnabled(bool enabled)
    {
        if (enabled && Burst is null)
        {
            Burst = new BurstKiller();
            Burst.Start();
        }
        else if (!enabled && Burst is not null)
        {
            Burst.Dispose();
            Burst = null;
        }
    }

    internal static void SaveSettings() => Settings.Save(ConfigFolder);

    internal static bool IsRunningAsAdmin()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
