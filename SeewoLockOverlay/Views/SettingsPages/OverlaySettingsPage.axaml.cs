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

    public OverlaySettingsPage()
    {
        InitializeComponent();

        // 先落值再挂事件，避免初始化时把默认值写回配置
        UntopmostRadio.IsChecked = !Plugin.Settings.HideLockScreen;
        HideRadio.IsChecked = Plugin.Settings.HideLockScreen;
        UntopmostRadio.IsCheckedChanged += OnModeChanged;
        HideRadio.IsCheckedChanged += OnModeChanged;

        BurstKillCheckBox.IsChecked = Plugin.Settings.EnableBurstKill;
        BurstKillCheckBox.IsCheckedChanged += OnBurstKillChanged;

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

        // 正在覆盖时立刻切换，不用等下一轮锁屏
        Plugin.Overlay?.UpdateMode(hide);
    }

    private void OnBurstKillChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var enabled = BurstKillCheckBox.IsChecked == true;
        if (Plugin.Settings.EnableBurstKill == enabled)
        {
            return;
        }

        Plugin.Settings.EnableBurstKill = enabled;
        Plugin.SaveSettings();
        Plugin.SetBurstEnabled(enabled);
    }

    private void RefreshButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RefreshStatus();
        RefreshDiagnostics();
    }

    private void RefreshStatus()
    {
        if (StatusText is null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            StatusText.Text = "当前平台不是 Windows，覆盖功能不会生效。";
            return;
        }

        var overlay = Plugin.Overlay;
        var handle = MainWindowBridge.GetHandle();

        StatusText.Text = string.Join(Environment.NewLine,
            $"希沃锁屏窗口：{(overlay?.LockScreenPresent == true ? "已检测到" : "未检测到")}",
            $"覆盖模式：{(overlay?.IsActive == true ? "运行中" : "未激活")}",
            $"主界面置顶：{(NativeMethods.IsTopmost(handle) ? "是" : "否")}",
            $"helper 连接：{(overlay?.HelperConnected == true ? "已连接" : "未连接")}",
            $"内部兜底：{(overlay?.FallbackActive == true ? "运行中（插件内 7ms 主窗口置顶）" : "未启用")}");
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
        if (HelperText is null)
        {
            return;
        }

        HelperText.Text = "正在安装，请在 UAC 弹窗里确认…";

        var (ok, message) = await Task.Run(HelperInstaller.Install);
        HelperText.Text = message;
        RefreshStatus();
        RefreshDiagnostics();
    }

    private async void StartButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (HelperText is null)
        {
            return;
        }

        var (_, message) = await Task.Run(HelperInstaller.StartTask);
        HelperText.Text = message;
        RefreshStatus();
        RefreshDiagnostics();
    }

    private async void UninstallButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (HelperText is null)
        {
            return;
        }

        HelperText.Text = "正在卸载…";

        var (_, message) = await Task.Run(HelperInstaller.Uninstall);
        HelperText.Text = message;
        RefreshDiagnostics();
    }
}
