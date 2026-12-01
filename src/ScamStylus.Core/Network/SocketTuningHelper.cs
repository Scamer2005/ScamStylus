using System.Net.Sockets;

namespace ScamStylus.Core.Network;

/// <summary>
/// Configures IP DSCP/TOS WMM QoS priorities, bounded TCP buffers (to prevent Wi-Fi bufferbloat),
/// and Linux TCP_QUICKACK to eliminate 40ms delayed-ACK stalls over WLAN.
/// </summary>
public static class SocketTuningHelper
{
    // DSCP EF (46) << 2 = 0xB8 -> maps to Wi-Fi WMM AC_VO (Voice / highest priority)
    private const int TosVoiceLowDelay = 0xB8;
    // DSCP AF41 (34) << 2 = 0x88 -> maps to Wi-Fi WMM AC_VI (Video priority)
    private const int TosVideoLowDelay = 0x88;

    private static readonly byte[] OneInt32Bytes = BitConverter.GetBytes(1);

    public static void ConfigureLowLatencyUdp(Socket socket, bool voicePriority = true)
    {
        try
        {
            if (socket.AddressFamily == AddressFamily.InterNetwork)
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.TypeOfService,
                    voicePriority ? TosVoiceLowDelay : TosVideoLowDelay);
            }
        }
        catch
        {
            // Ignore on platforms/environments restricting IP_TOS
        }
    }

    public static void ConfigureLowLatencyVideoTcp(Socket socket, int bufferBytes = 65536)
    {
        try
        {
            socket.NoDelay = true;
            socket.SendBufferSize = bufferBytes;
            socket.ReceiveBufferSize = bufferBytes;

            if (socket.AddressFamily == AddressFamily.InterNetwork)
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, TosVideoLowDelay);
            }

            RefreshLinuxTcpQuickAck(socket);
        }
        catch
        {
            // Best-effort tuning
        }
    }

    public static void RefreshLinuxTcpQuickAck(Socket socket)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            // Linux IPPROTO_TCP (6), TCP_QUICKACK (12) prevents 40ms delayed-ACK stalls
            socket.SetRawSocketOption(6, 12, OneInt32Bytes);
        }
        catch
        {
            // Ignore if socket is closed or kernel rejects option
        }
    }
}
