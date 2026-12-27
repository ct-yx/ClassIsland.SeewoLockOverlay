using System.Text.Json;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 插件自己的设置。ClassIsland 的 SettingsService 是宿主内部类型，插件不碰它。
/// </summary>
internal sealed class PluginSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// true = 隐藏目标窗口（锁屏视觉消失）。
    /// false = 只清 WS_EX_TOPMOST（目标窗口保留可见，课表浮在其上）。默认。
    /// </summary>
    public bool HideLockScreen { get; set; }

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
