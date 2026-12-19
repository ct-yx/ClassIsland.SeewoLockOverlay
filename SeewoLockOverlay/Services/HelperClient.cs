using System.IO.Pipes;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 跟 SYSTEM helper 说话。只把收到明确 OK 回复视为成功，调用方负责串行与重试。
/// </summary>
internal static class HelperClient
{
    internal const string PipeName = "ClassIsland.SeewoLockOverlay";

    public static bool TrySend(string command, out string reply, int timeoutMs = 500)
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
            return reply.Length > 0;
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
        return TrySend($"ENABLE {mode}", out var reply) && reply == "OK ENABLED";
    }

    public static bool Disable() => TrySend("DISABLE", out var reply) && reply == "OK DISABLED";

    public static bool TryGetStatus(out string status)
    {
        if (TrySend("STATUS", out var reply) && reply.StartsWith("STATUS ", StringComparison.Ordinal))
        {
            status = reply;
            return true;
        }

        status = string.Empty;
        return false;
    }

    public static void ShutdownHelper() => TrySend("EXIT", out _, 800);

    /// <summary>
    /// 应急：让 SYSTEM helper 在若干秒内持续终结希沃锁屏进程。
    /// </summary>
    public static bool Kill(int seconds) => TrySend($"KILL {seconds}", out var reply, 1500) && reply.StartsWith("OK", StringComparison.Ordinal);
}
