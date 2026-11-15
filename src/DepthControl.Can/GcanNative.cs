using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace DepthControl.Can;

public static class GcanNativeAbi
{
    public static int CanObjectSize => Marshal.SizeOf<GcanNative.CanObject>();
    public static int InitConfigSize => Marshal.SizeOf<GcanNative.InitConfig>();
    public static int BoardInfoSize => Marshal.SizeOf<GcanNative.BoardInfo>();
    public static void Validate()
    {
        if (CanObjectSize != 24 || InitConfigSize != 16 || BoardInfoSize != 80)
            throw new InvalidOperationException("GCAN 原生结构体布局不匹配（预期 CAN_OBJ=24、INIT_CONFIG=16、BOARD_INFO=80）。");
    }
}

internal static unsafe class GcanNative
{
    private const string LibraryName = "ECanVci64.dll";
    private static nint libraryHandle;
    private static nint usbHandle;
    static GcanNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(GcanNative).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != LibraryName) return 0;
        if (libraryHandle != 0) return libraryHandle;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("GCAN 实机接口需要 Windows x64 进程。");
        var directory = Path.GetDirectoryName(assembly.Location) ?? AppContext.BaseDirectory;
        var usbPath = Path.Combine(directory, "CHUSBDLL64.dll");
        var canPath = Path.Combine(directory, LibraryName);
        try
        {
            usbHandle = NativeLibrary.Load(usbPath);
            libraryHandle = NativeLibrary.Load(canPath);
            return libraryHandle;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            throw new DllNotFoundException("无法加载 GCAN x64 SDK。请检查程序目录的 ECanVci64.dll、CHUSBDLL64.dll 及 GCAN 驱动。", ex);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CanObject
    {
        public uint Id;
        public uint TimeStamp;
        public byte TimeFlag;
        public byte SendType;
        public byte RemoteFlag;
        public byte ExternFlag;
        public byte DataLen;
        public fixed byte Data[8];
        public fixed byte Reserved[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct InitConfig
    {
        public uint AccCode;
        public uint AccMask;
        public uint Reserved;
        public byte Filter;
        public byte Timing0;
        public byte Timing1;
        public byte Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BoardInfo
    {
        public ushort HardwareVersion;
        public ushort FirmwareVersion;
        public ushort DriverVersion;
        public ushort InterfaceVersion;
        public ushort Irq;
        public byte ChannelCount;
        public fixed byte SerialNumber[20];
        public fixed byte HardwareType[40];
        public fixed ushort Reserved[4];

        // Some GCAN firmware reports ASCII '2' rather than binary 2 here.
        public readonly int Channels => ChannelCount is >= (byte)'0' and <= (byte)'9' ? ChannelCount - (byte)'0' : ChannelCount;

        public string Description()
        {
            fixed (byte* serial = SerialNumber)
            fixed (byte* hardware = HardwareType)
                return $"{Decode(hardware, 40)} · SN {Decode(serial, 20)} · {Channels} 路 CAN";
        }
        private static string Decode(byte* pointer, int size)
        {
            var bytes = new ReadOnlySpan<byte>(pointer, size);
            var zero = bytes.IndexOf((byte)0);
            return Encoding.ASCII.GetString(zero < 0 ? bytes : bytes[..zero]).Trim();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ErrorInfo
    {
        public uint ErrorCode;
        public fixed byte PassiveErrorData[3];
        public byte ArbitrationLost;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint OpenDevice(uint type, uint index, uint reserved);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint CloseDevice(uint type, uint index);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint InitCAN(uint type, uint index, uint channel, ref InitConfig config);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint ReadBoardInfo(uint type, uint index, out BoardInfo info);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint ReadErrInfo(uint type, uint index, uint channel, out ErrorInfo info);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint StartCAN(uint type, uint index, uint channel);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint ResetCAN(uint type, uint index, uint channel);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint Transmit(uint type, uint index, uint channel, CanObject* frames, uint count);
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    internal static extern uint Receive(uint type, uint index, uint channel, CanObject* frames, uint count, int waitTime);
}
