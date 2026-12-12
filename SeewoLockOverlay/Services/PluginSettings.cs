using System.Text.Json;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 插件自己的设置。ClassIsland 的 SettingsService 是宿主内部类型，插件不碰它。
/// </summary>
internal sealed class PluginSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// true = 直接隐藏锁屏窗口（默认，实测唯一有效）。
    /// false = 只把锁屏踢出 topmost 组 —— 会被希沃每秒的 setAlwaysOnTop 和
    /// windowHookFfi.dll 的窗口子类化改回去，实测无效，保留仅作对照。
    /// </summary>
    public bool HideLockScreen { get; set; } = true;

    /// <summary>隐藏手势：2 秒内连点主界面 5 次，应急终结希沃锁屏进程。</summary>
    public bool EnableBurstKill { get; set; } = true;

    public static PluginSettings Load(string folder)
    {
        try
        {
            var path = Path.Combine(folder, "settings.json");
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<PluginSettings>(File.ReadAllText(path), JsonOptions)
                       ?? new PluginSettings();
            }
        }
        catch
        {
            // 配置坏了就用默认值
        }

        return new PluginSettings();
    }

    public void Save(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(
                Path.Combine(folder, "settings.json"),
                JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // 写不进去不影响本次运行
        }
    }
}
