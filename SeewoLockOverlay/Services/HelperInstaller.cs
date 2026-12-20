using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 把 helper 装成 SYSTEM 计划任务。
/// 计划任务只负责以 SYSTEM 启动 supervisor，worker 由 supervisor 切到活动用户会话。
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

        // 旧版或正在运行的 helper 先正常退出，释放文件锁并让 DLL 心跳停止。
        StopRunningHelper();

        try
        {
            Directory.CreateDirectory(InstallDirectory);
            File.Copy(SourceExePath, InstalledExePath, true);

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
            "chcp 65001 >nul",
            $"schtasks /end /tn {TaskName} >nul 2>&1",
            "taskkill /F /IM SeewoLockOverlay.Helper.exe >nul 2>&1",
            $"schtasks /create /tn {TaskName} /tr \"{InstalledExePath}\" /sc onlogon /ru SYSTEM /rl HIGHEST /f",
            $"schtasks /run /tn {TaskName}");

        var (code, output, _) = RunElevatedScript(script);
        if (code != 0)
        {
            return (false, $"注册或启动计划任务失败：{FirstNonEmpty(output, $"退出码 {code}")}");
        }

        if (!WaitForHelperReady(5000))
        {
            return (false, "计划任务已触发，但 helper 未响应；请查看安装目录下的 helper.log");
        }

        return (true, "helper 已安装并启动");
    }

    public static (bool Ok, string Message) Uninstall()
    {
        StopRunningHelper();

        var script = string.Join("\r\n",
            "chcp 65001 >nul",
            $"schtasks /end /tn {TaskName} >nul 2>&1",
            "taskkill /F /IM SeewoLockOverlay.Helper.exe >nul 2>&1",
            $"schtasks /delete /tn {TaskName} /f");

        var (code, output, _) = RunElevatedScript(script);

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
            : (false, $"删除计划任务失败：{FirstNonEmpty(output, $"退出码 {code}")}");
    }

    public static (bool Ok, string Message) StartTask()
    {
        if (!IsTaskRegistered())
        {
            return (false, "计划任务未注册，请先安装 helper");
        }

        if (HelperClient.TryGetStatus(out _) || HelperClient.IsAlive())
        {
            return (true, "helper 已在运行");
        }

        var (code, output, _) = RunElevatedScript($"schtasks /run /tn {TaskName}");
        if (code != 0)
        {
            return (false, $"启动失败：{FirstNonEmpty(output, $"退出码 {code}")}");
        }

        if (!WaitForHelperReady(5000))
        {
            return (false, "任务已触发，但 helper 未响应；请查看安装目录下的 helper.log");
        }

        return (true, "helper 已启动");
    }

    private static void StopRunningHelper()
    {
        if (!IsHelperProcessRunning())
        {
            return;
        }

        HelperClient.ShutdownHelper();
        var deadline = Environment.TickCount64 + 1500;
        while (Environment.TickCount64 < deadline)
        {
            if (!IsHelperProcessRunning())
            {
                return;
            }
            Thread.Sleep(50);
        }
    }

    private static bool IsHelperProcessRunning()
    {
        var processes = Process.GetProcessesByName("SeewoLockOverlay.Helper");
        foreach (var process in processes)
        {
            process.Dispose();
        }
        return processes.Length > 0;
    }

    private static bool WaitForHelperReady(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (HelperClient.TryGetStatus(out _) || HelperClient.IsAlive())
            {
                return true;
            }
            Thread.Sleep(100);
        }
        return false;
    }

    private static string FirstNonEmpty(string first, string fallback)
    {
        var text = first.Trim();
        return text.Length > 0 ? text : fallback;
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
                return (-1, string.Empty, "启动进程失败");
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
    /// 提权脚本的输出写入临时文件并回传，避免错误信息被吞。
    /// </summary>
    private static (int Code, string Stdout, string Stderr) RunElevatedScript(string script)
    {
        var id = Guid.NewGuid().ToString("N");
        var bat = Path.Combine(Path.GetTempPath(), $"ci_seewo_{id}.bat");
        var log = Path.Combine(Path.GetTempPath(), $"ci_seewo_{id}.log");

        try
        {
            // 日志路径用 %~dp0 由 cmd 在运行时展开，bat 内容保持纯 ASCII；
            // 避免用户名含中文时 ASCII 编码把临时路径写成问号。
            var logName = Path.GetFileName(log);
            var batch = "@echo off\r\n" +
                        "(\r\n" + script + "\r\n) > \"%~dp0" + logName + "\" 2>&1\r\n" +
                        "exit /b %ERRORLEVEL%\r\n";
            File.WriteAllText(bat, batch, Encoding.ASCII);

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

            if (!process.WaitForExit(30000))
            {
                var timeoutOutput = File.Exists(log) ? File.ReadAllText(log) : string.Empty;
                return (-1, timeoutOutput, "提权脚本超时，请检查 UAC 提示是否被忽略");
            }

            var output = File.Exists(log) ? File.ReadAllText(log).Trim() : string.Empty;
            return (process.ExitCode, output, output);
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
                File.Delete(log);
            }
            catch
            {
                // 临时文件删不掉无所谓
            }
        }
    }
}
