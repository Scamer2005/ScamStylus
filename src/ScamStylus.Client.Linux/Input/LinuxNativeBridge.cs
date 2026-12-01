using System.Runtime.InteropServices;

namespace ScamStylus.Client.Linux.Input;

internal static unsafe partial class LinuxNativeBridge
{
    private const string LibraryName = "libscamstylus_native.so";

    public static bool IsAvailable { get; } = CheckAvailability();

    private static bool CheckAvailability()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        string baseDirCandidate = Path.Combine(AppContext.BaseDirectory, LibraryName);
        if (NativeLibrary.TryLoad(baseDirCandidate, out nint handle) ||
            NativeLibrary.TryLoad(LibraryName, out handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }

    [LibraryImport(LibraryName, EntryPoint = "scam_decoder_create")]
    public static partial nint DecoderCreate(int preferVaapi, byte* backendOut, int backendOutLen);

    [LibraryImport(LibraryName, EntryPoint = "scam_decoder_decode")]
    public static partial int DecoderDecode(
        nint handle,
        byte* nalData,
        int nalLen,
        byte* outBgra,
        int outStride,
        int maxW,
        int maxH,
        int* outW,
        int* outH,
        int* outIsVaapi);

    [LibraryImport(LibraryName, EntryPoint = "scam_decoder_destroy")]
    public static partial void DecoderDestroy(nint handle);

    [LibraryImport(LibraryName, EntryPoint = "scam_xi2_set_device_enabled", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetXi2DeviceEnabled(string deviceName, int enabled);
}
