using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// SYSTEM 后台进程。只做一件事：听插件指令，按需压制希沃锁屏窗口。
/// 通过计划任务（/ru SYSTEM）启动，因此运行在用户会话里，能看见桌面窗口。
/// </summary>
internal static class Program
{
    internal const string PipeName = "ClassIsland.SeewoLockOverlay";

    private static readonly OverlayGuard Guard = new();

    private static int Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1;
        }

        // 原生模块和 helper 放在一起，随包分发
        var injectorPath = Path.Combine(AppContext.BaseDirectory, "SeewoLockOverlay.Injector.dll");
        SeewoWatcher.Start(injectorPath);

        var loop = new Thread(Guard.RunMessageLoop)
        {
            IsBackground = true,
            Name = "winevent-loop"
        };
        loop.SetApartmentState(ApartmentState.STA);
        loop.Start();

        while (true)
        {
            try
            {
                ServeOnce();
            }
            catch
            {
                // 客户端中途断开、管道被占，都只是这一轮失败，重新开一个就行
                Thread.Sleep(200);
            }
        }
    }

    private static void ServeOnce()
    {
        using var server = CreateServer();
        server.WaitForConnection();

        using var reader = new StreamReader(server);
        using var writer = new StreamWriter(server) { AutoFlush = true };

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var reply = Guard.HandleCommand(line.Trim());
            writer.WriteLine(reply);

            if (reply == "OK BYE")
            {
                Environment.Exit(0);
            }
        }
    }

    /// <summary>
    /// SYSTEM 建的管道默认只有 SYSTEM 和管理员能连，必须显式放行已认证用户。
    /// </summary>
    private static NamedPipeServerStream CreateServer()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.None,
            4096,
            4096,
            security);
    }
}
