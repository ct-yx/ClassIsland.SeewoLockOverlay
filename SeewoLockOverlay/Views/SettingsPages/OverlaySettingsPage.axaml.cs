using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Views.SettingsPages;

[SettingsPageInfo("classisland.seewoLockOverlay", "希沃锁屏覆盖")]
public partial class OverlaySettingsPage : SettingsPageBase
{
    public OverlaySettingsPage()
    {
        InitializeComponent();
        Refresh();
    }

    private void RefreshButton_OnClick(object? sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (StatusText == null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            StatusText.Text = "当前平台不是 Windows，覆盖功能不会生效。";
            return;
        }

        var lockWindow = SeewoLockDetector.FindLockWindow();
        var active = Plugin.Overlay?.IsActive ?? false;
        var admin = Plugin.IsRunningAsAdmin() ? "是" : "否";

        StatusText.Text = string.Join(Environment.NewLine,
            $"希沃锁屏窗口：{(lockWindow != IntPtr.Zero ? "已检测到" : "未检测到")}",
            $"覆盖模式：{(active ? "运行中" : "未激活")}",
            $"管理员权限：{admin}");
    }
}
