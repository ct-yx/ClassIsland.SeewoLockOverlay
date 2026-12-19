using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 把 helper 装成 SYSTEM 计划任务。
/// 用计划任务而不是 Windows 服务：服务跑在 Session 0，看不见用户桌面的窗口。
/// </summary>
internal static class HelperInstaller
{
    private const string TaskName = "ClassIslandSeewoOverlayHelper";

    private const string HelperExeName = "SeewoLockOverlay.Helper.exe";

    public static string InstallDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ClassIsland.SeewoLockOverlay");

    public static string InstalledExePath => Path.Combine(InstallDirectory, HelperExeName);

    public static string SourceExePath
    {
        get
        {
            var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var candidate = Path.Combine(pluginDir ?? ".", "helper", HelperExeName);

            // 某些加载方式下 Assembly.Location 为空，退回宿主目录
            return File.Exists(candidate)
                ? candidate
                : Path.Combine(AppContext.BaseDirectory, "helper", HelperExeName);
        }
    }

    public static bool IsHelperPresent => File.Exists(InstalledExePath);

    public static bool IsTaskRegistered()
    {
        var (code, _, _) = Run("schtasks", $"/query /tn \"{TaskName}\"");
        return code == 0;
    }

    /// <summary>
    /// 复制 helper 并注册计划任务。需要管理员，会弹一次 UAC。
    /// </summary>
    public static (bool Ok, string Message) Install()
    {
        if (!File.Exists(SourceExePath))
        {
            return (false, $"插件包内找不到 helper：{SourceExePath}");
        }

        // 旧版 helper 可能仍在运行，先请它退出，避免文件被占用导致覆盖失败。
        HelperClient.ShutdownHelper();
        Thread.Sleep(150);

        try
        {
            Directory.CreateDirectory(InstallDirectory);
            File.Copy(SourceExePath, InstalledExePath, true);

            // helper 依赖 .NET 8，把同目录的附属文件一并带上
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(SourceExePath)!))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(HelperExeName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                File.Copy(file, Path.Combine(InstallDirectory, name), true);
            }
        }
        catch (Exception ex)
        {
            return (false, $"复制 helper 失败：{ex.Message}");
        }

        var script = string.Join("\r\n",
            "@echo off",
            "taskkill /F /IM SeewoLockOverlay.Helper.exe >nul 2>&1",
            $"schtasks /create /tn {TaskName} /tr \"{InstalledExePath}\" /sc onlogon /ru SYSTEM /rl HIGHEST /f",
            $"schtasks /run /tn {TaskName}");

        var (code, _, stderr) = RunElevatedScript(script);
        return code == 0
            ? (true, "helper 已安装并启动")
            : (false, $"注册计划任务失败：{stderr}".Trim());
    }

    public static (bool Ok, string Message) Uninstall()
    {
        var script = string.Join("\r\n",
            "@echo off",
            $"schtasks /end /tn {TaskName} >nul 2>&1",
            "taskkill /F /IM SeewoLockOverlay.Helper.exe >nul 2>&1",
            $"schtasks /delete /tn {TaskName} /f");

        var (code, _, stderr) = RunElevatedScript(script);

        try
        {
            if (Directory.Exists(InstallDirectory))
            {
                Directory.Delete(InstallDirectory, true);
            }
        }
        catch
        {
            // 文件删不掉不影响任务已经移除
        }

        return code == 0
            ? (true, "helper 已卸载")
            : (false, $"删除计划任务失败：{stderr}".Trim());
    }

    public static (bool Ok, string Message) StartTask()
    {
        var (code, _, stderr) = RunElevatedScript($"schtasks /run /tn {TaskName}");
        return code == 0
            ? (true, "已请求启动 helper")
            : (false, $"启动失败：{stderr}".Trim());
    }

    private static (int Code, string Stdout, string Stderr) Run(string file, string args)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (process is null)
            {
                return (-1, string.Empty, "无法启动进程");
            }

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(8000))
            {
                return (-1, stdout, stderr + " 命令执行超时");
            }

            return (process.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// 走 .bat 而不是拼 cmd 参数，省掉引号转义的坑。
    /// </summary>
    private static (int Code, string Stdout, string Stderr) RunElevatedScript(string script)
    {
        var bat = Path.Combine(Path.GetTempPath(), $"ci_seewo_{Guid.NewGuid():N}.bat");

        try
        {
            File.WriteAllText(bat, script + "\r\n", Encoding.ASCII);

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = bat,
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (process is null)
            {
                return (-1, string.Empty, "提权被拒绝");
            }

            // 超时之后进程还活着，读 ExitCode 会抛异常
            if (!process.WaitForExit(30000))
            {
                return (-1, string.Empty, "提权脚本超时，请检查 UAC 提示是否被忽略");
            }

            return (process.ExitCode, string.Empty, string.Empty);
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
        finally
        {
            try
            {
                File.Delete(bat);
            }
            catch
            {
                // 临时文件删不掉无所谓
            }
        }
    }
}
