using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using ClassIsland.Core;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 用反射操作宿主主界面，避免引用 ClassIsland 主程序集导致版本绑定。
/// 所有成员名都取自 ClassIsland 2.1.0 源码，缺失时静默降级。
/// </summary>
internal static class MainWindowBridge
{
    private const BindingFlags AnyInstance =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public static Window? MainWindow => AppBase.Current?.MainWindow;

    public static IntPtr GetHandle()
    {
        return MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
    }

    /// <summary>
    /// 强制主界面进入「显式显示」状态：跳过置底、跳过所有隐藏规则，并置顶。
    /// 对应 MainWindow.AcquireTopmostLock，内部会设置 IsNotificationWindowExplicitShowed。
    /// </summary>
    public static void AcquireTopmostLock(object key)
    {
        Invoke("AcquireTopmostLock", key);
    }

    public static void ReleaseTopmostLock(object key)
    {
        Invoke("ReleaseTopmostLock", key);
    }

    /// <summary>
    /// 鼠标淡出默认开启：鼠标一停主界面就淡掉，覆盖时不能让它淡。
    /// </summary>
    public static bool? GetMouseFadingEnabled()
    {
        var settings = GetSettings();
        return settings?.GetType().GetProperty("IsMouseInFadingEnabled", AnyInstance)?.GetValue(settings) as bool?;
    }

    public static void SetMouseFadingEnabled(bool enabled)
    {
        var settings = GetSettings();
        settings?.GetType().GetProperty("IsMouseInFadingEnabled", AnyInstance)?.SetValue(settings, enabled);
    }

    /// <summary>
    /// 主界面组件行的屏幕矩形（物理像素）。拿不到时返回 null，调用方退化为全屏判定。
    /// </summary>
    public static PixelRect? GetContentScreenRect()
    {
        var window = MainWindow;
        if (window == null)
        {
            return null;
        }

        var container = window.GetType()
            .GetField("StackPanelRootContainer", AnyInstance)?
            .GetValue(window) as Control;

        if (container is not { IsVisible: true } || container.Bounds.Width <= 0 || container.Bounds.Height <= 0)
        {
            return null;
        }

        try
        {
            var topLeft = container.PointToScreen(new Point(0, 0));
            var bottomRight = container.PointToScreen(new Point(container.Bounds.Width, container.Bounds.Height));
            return new PixelRect(topLeft, bottomRight);
        }
        catch
        {
            return null;
        }
    }

    private static object? GetSettings()
    {
        var viewModel = MainWindow?.GetType().GetProperty("ViewModel", AnyInstance)?.GetValue(MainWindow);
        return viewModel?.GetType().GetProperty("Settings", AnyInstance)?.GetValue(viewModel);
    }

    private static void Invoke(string methodName, object argument)
    {
        var window = MainWindow;
        if (window == null)
        {
            return;
        }

        try
        {
            window.GetType()
                .GetMethod(methodName, AnyInstance)?
                .Invoke(window, [argument]);
        }
        catch
        {
            // 宿主版本变了就放弃这一步，只是少了 ExplicitShowed 标记
        }
    }
}
