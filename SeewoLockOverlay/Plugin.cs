using System.Diagnostics;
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

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        services.AddSettingsPage<OverlaySettingsPage>();

        if (Application.Current is AppBase app)
        {
            app.AppStarted += OnAppStarted;
        }
    }

    private static void OnAppStarted(object? sender, EventArgs e)
    {
        // AppStarted 触发时主界面还不一定建好，等一轮消息循环
        Dispatcher.UIThread.Post(() =>
        {
            Overlay = new OverlayService(TimeSpan.FromMilliseconds(50));
            Overlay.Start();

            var burst = new BurstKiller(killed =>
                Console.WriteLine($"[SeewoLockOverlay] burst triggered, killed {killed} process(es)"));
            burst.Start();
        }, DispatcherPriority.Background);
    }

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
