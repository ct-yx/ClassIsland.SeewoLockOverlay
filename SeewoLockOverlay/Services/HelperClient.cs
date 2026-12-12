using System.IO.Pipes;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 跟 SYSTEM helper 说话。helper 没装或没起来时静默失败，插件降级为「只提主界面」。
/// </summary>
internal static class HelperClient
{
    internal const string PipeName = "ClassIsland.SeewoLockOverlay";

    public static bool TrySend(string command, out string reply, int timeoutMs = 800)
    {
        reply = string.Empty;

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(timeoutMs);

            using var writer = new StreamWriter(client) { AutoFlush = true };
            using var reader = new StreamReader(client);

            writer.WriteLine(command);
            reply = reader.ReadLine() ?? string.Empty;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAlive() => TrySend("PING", out var reply, 400) && reply == "PONG";

    public static bool Enable(bool hideLockScreen)
    {
        var mode = hideLockScreen ? "Hide" : "Untopmost";
        return TrySend($"ENABLE {mode}", out _);
    }

    public static void Disable() => TrySend("DISABLE", out _);
}
