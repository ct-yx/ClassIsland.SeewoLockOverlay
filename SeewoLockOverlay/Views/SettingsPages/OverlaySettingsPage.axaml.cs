using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using SeewoLockOverlay.Native;
using SeewoLockOverlay.Services;

namespace SeewoLockOverlay.Views.SettingsPages;

[SettingsPageInfo("classisland.seewoLockOverlay", "希沃锁屏覆盖")]
public partial class OverlaySettingsPage : SettingsPageBase
{
    private readonly DispatcherTimer _timer;
    private bool _ready;
    private bool _serviceBusy;

    public OverlaySettingsPage()
    {
        InitializeComponent();

        // 先落值再挂事件，避免初始化时把默认值写回配置
        UntopmostRadio.IsChecked = !Plugin.Settings.HideLockScreen;
        HideRadio.IsChecked = Plugin.Settings.HideLockScreen;
        UntopmostRadio.IsCheckedChanged += OnModeChanged;
        HideRadio.IsCheckedChanged += OnModeChanged;

        _ready = true;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();

        RefreshStatus();
        RefreshDiagnostics();

        DetachedFromVisualTree += (_, _) => _timer.Stop();
    }

    private void OnModeChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var hide = HideRadio.IsChecked == true;
        if (Plugin.Settings.HideLockScreen == hide)
        {
            return;
        }

        Plugin.Settings.HideLockScreen = hide;
        Plugin.SaveSettings();
    }

    private void RefreshButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RefreshStatus();
        RefreshDiagnostics();
    }

    private void RefreshStatus()
    {
        if (StatusHeadline is null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            StatusHeadline.Text = "当前平台不受支持";
            StatusDetail.Text = "此插件只在 Windows 上运行。";
            return;
        }

        var overlay = Plugin.Overlay;

        var lockPresent = overlay?.LockScreenPresent == true;
        var active = overlay?.IsActive == true;
        var helperConnected = overlay?.HelperConnected == true;
        var nativeHealthy = overlay?.NativeHealthy == true;
        var fallbackActive = overlay?.FallbackActive == true;

        StatusHeadline.Text = nativeHealthy
            ? "原生链路已接管"
            : fallbackActive
                ? "插件兜底保护中"
                : active
                    ? "正在初始化原生链路"
                    : "等待希沃锁屏";
        StatusDetail.Text = nativeHealthy
            ? "helper、注入和 DLL Hook 均已就绪。"
            : fallbackActive
                ? "原生链路尚未就绪，插件正在保护 ClassIsland 主窗口。"
                : "检测到锁屏后会自动启动覆盖链路。";

        LockWindowStateText.Text = lockPresent ? "已检测到" : "未检测到";
        OverlayStateText.Text = active ? "运行中" : "未激活";
        HelperStateText.Text = helperConnected ? "已连接" : "未连接";
        NativeStateText.Text = nativeHealthy ? "Hook 已就绪" : active ? "等待 Hook" : "未启动";
        FallbackStateText.Text = fallbackActive ? "运行中（7ms）" : "未启用";
    }

    private void RefreshDiagnostics()
    {
        if (DiagnosticsText is null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            DiagnosticsText.Text = "非 Windows 平台，无诊断数据。";
            return;
        }

        var lockWindow = SeewoLockDetector.FindLockWindow();
        var helperStatusText = HelperClient.TryGetStatus(out var helperStatus) ? helperStatus : "无响应";

        DiagnosticsText.Text = string.Join(Environment.NewLine,
            $"进程架构   : {(Environment.Is64BitProcess ? "x64" : "x86")}",
            $"当前权限   : {(Plugin.IsRunningAsAdmin() ? "管理员" : "标准用户")}",
            $"helper 源  : {HelperInstaller.SourceExePath} [{(File.Exists(HelperInstaller.SourceExePath) ? "有" : "缺")}]",
            $"helper 安装: {HelperInstaller.InstalledExePath} [{(HelperInstaller.IsHelperPresent ? "有" : "缺")}]",
            $"计划任务   : {(HelperInstaller.IsTaskRegistered() ? "已注册" : "未注册")}",
            $"helper 在线: {(HelperClient.IsAlive() ? "是" : "否")}",
            $"helper 状态: {helperStatusText}",
            $"锁屏窗口   : {(lockWindow != IntPtr.Zero ? $"0x{lockWindow.ToInt64():X}" : "无")}");
    }

    private async void InstallButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (HelperText is null || _serviceBusy)
        {
            return;
        }

        SetServiceBusy(true);
        HelperText.Text = "正在安装，请在 UAC 弹窗里确认…";

        try
        {
            var (_, message) = await Task.Run(HelperInstaller.Install);
            HelperText.Text = message;
            RefreshStatus();
            RefreshDiagnostics();
        }
        finally
        {
            SetServiceBusy(false);
        }
    }

    private async void StartButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (HelperText is null || _serviceBusy)
        {
            return;
        }

        SetServiceBusy(true);
        HelperText.Text = "正在启动 helper…";
        try
        {
            var (_, message) = await Task.Run(HelperInstaller.StartTask);
            HelperText.Text = message;
            RefreshStatus();
            RefreshDiagnostics();
        }
        finally
        {
            SetServiceBusy(false);
        }
    }

    private async void UninstallButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (HelperText is null || _serviceBusy)
        {
            return;
        }

        SetServiceBusy(true);
        HelperText.Text = "正在卸载…";

        try
        {
            var (_, message) = await Task.Run(HelperInstaller.Uninstall);
            HelperText.Text = message;
            RefreshDiagnostics();
        }
        finally
        {
            SetServiceBusy(false);
        }
    }

    private void SetServiceBusy(bool busy)
    {
        _serviceBusy = busy;
        InstallButton.IsEnabled = !busy;
        StartButton.IsEnabled = !busy;
        UninstallButton.IsEnabled = !busy;
    }
}
