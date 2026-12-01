using System.Runtime.InteropServices;

namespace ScamStylus.Client.Linux.Input;

public static unsafe partial class LinuxEvdevInterop
{
    public const int O_RDONLY = 0x0000;
    public const int O_NONBLOCK = 0x0800;
    public const short POLLIN = 0x0001;

    public const ushort EV_SYN = 0x00;
    public const ushort EV_KEY = 0x01;
    public const ushort EV_ABS = 0x03;

    public const ushort SYN_REPORT = 0;
    public const ushort SYN_DROPPED = 3;

    public const ushort ABS_X = 0x00;
    public const ushort ABS_Y = 0x01;
    public const ushort ABS_PRESSURE = 0x18;
    public const ushort ABS_DISTANCE = 0x19;
    public const ushort ABS_TILT_X = 0x1A;
    public const ushort ABS_TILT_Y = 0x1B;
    public const ushort ABS_MT_SLOT = 0x2F;
    public const ushort ABS_MT_POSITION_X = 0x35;
    public const ushort ABS_MT_POSITION_Y = 0x36;
    public const ushort ABS_MT_TOOL_TYPE = 0x37;

    public const int MT_TOOL_FINGER = 0;
    public const int MT_TOOL_PEN = 1;

    public const ushort BTN_TOOL_PEN = 0x140;
    public const ushort BTN_TOOL_RUBBER = 0x141;
    public const ushort BTN_TOOL_FINGER = 0x145;
    public const ushort BTN_TOUCH = 0x14A;
    public const ushort BTN_STYLUS = 0x14B;
    public const ushort BTN_STYLUS2 = 0x14C;

    public const int INPUT_PROP_POINTER = 0x00;
    public const int INPUT_PROP_DIRECT = 0x01;

    public const int ABS_MAX = 0x3F;
    public const int KEY_MAX = 0x2FF;

    [StructLayout(LayoutKind.Sequential)]
    public struct InputEvent
    {
        public long TvSec;
        public long TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct InputAbsInfo
    {
        public int Value;
        public int Minimum;
        public int Maximum;
        public int Fuzz;
        public int Flat;
        public int Resolution;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    public static ulong IocRead(byte type, byte nr, int size) =>
        (2UL << 30) | ((ulong)size << 16) | ((ulong)type << 8) | nr;

    public static ulong IocWrite(byte type, byte nr, int size) =>
        (1UL << 30) | ((ulong)size << 16) | ((ulong)type << 8) | nr;

    public static ulong EviocgName(int len) => IocRead((byte)'E', 0x06, len);
    public static ulong EviocgProp(int len) => IocRead((byte)'E', 0x09, len);
    public static ulong EviocgBit(byte evType, int len) => IocRead((byte)'E', (byte)(0x20 + evType), len);
    public static ulong EviocgAbs(byte axis) => IocRead((byte)'E', (byte)(0x40 + axis), sizeof(InputAbsInfo));
    public static ulong EviocGrab() => IocWrite((byte)'E', 0x90, sizeof(int));

    public static bool TestBit(ReadOnlySpan<byte> bitmask, int bit)
    {
        int byteIdx = bit / 8;
        int bitIdx = bit % 8;
        return byteIdx >= 0 && byteIdx < bitmask.Length && (bitmask[byteIdx] & (1 << bitIdx)) != 0;
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    public static partial nint Read(int fd, void* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int IoctlPtr(int fd, ulong request, void* argp);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int IoctlInt(int fd, ulong request, int arg);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(PollFd* fds, nuint nfds, int timeoutMs);
}
