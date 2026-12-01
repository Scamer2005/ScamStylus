namespace ScamStylus.Core.Protocol;

public static class ProtocolConstants
{
    public const uint Magic = 0x5343414D; // "SCAM"
    public const byte Version = 1;

    public const int DiscoveryPort = 48100;
    public const int ControlPort = 48101;
    public const int StylusPort = 48102;
    public const int VideoPort = 48103;

    public const string DiscoverySignature = "SCAMSTYLUS_DISCOVERY_V1";
    public const int MaxControlMessageBytes = 1024 * 1024;       // 1 MB
    public const int MaxVideoFrameBytes = 16 * 1024 * 1024;      // 16 MB safety cap
}
