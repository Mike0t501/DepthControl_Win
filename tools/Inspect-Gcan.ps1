param(
    [string]$NativeDirectory = (Join-Path $PSScriptRoot '../native/gcan/win-x64'),
    [switch]$ReadBoardInfo,
    [uint32]$DeviceIndex = 0
)
$ErrorActionPreference = 'Stop'
$nativePath = (Resolve-Path -LiteralPath $NativeDirectory).Path
foreach ($name in @('CHUSBDLL64.dll', 'ECanVci64.dll')) {
    $file = Join-Path $nativePath $name
    $bytes = [IO.File]::ReadAllBytes($file)
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3c)
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($machine -ne 0x8664) { throw "$name is not an AMD64 DLL." }
    [pscustomobject]@{ File = $name; Machine = 'AMD64 (0x8664)'; SHA256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash }
}
if (-not [Environment]::Is64BitProcess) { throw 'Run this script in Windows x64 PowerShell.' }
if (-not ('DepthControlGcanInspection' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
public static class DepthControlGcanInspection
{
    [StructLayout(LayoutKind.Sequential)]
    public struct CanObject { public uint Id, Timestamp; public byte TimeFlag, SendType, RemoteFlag, ExternFlag, DataLen; [MarshalAs(UnmanagedType.ByValArray, SizeConst=8)] public byte[] Data; [MarshalAs(UnmanagedType.ByValArray, SizeConst=3)] public byte[] Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    public struct InitConfig { public uint Code, Mask, Reserved; public byte Filter, Timing0, Timing1, Mode; }
    [StructLayout(LayoutKind.Sequential)]
    public struct BoardInfo { public ushort Hardware, Firmware, Driver, Interface, Irq; public byte Channels; [MarshalAs(UnmanagedType.ByValArray, SizeConst=20)] public byte[] Serial; [MarshalAs(UnmanagedType.ByValArray, SizeConst=40)] public byte[] Type; [MarshalAs(UnmanagedType.ByValArray, SizeConst=4)] public ushort[] Reserved; }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", CharSet=CharSet.Ansi, ExactSpelling=true)] private static extern IntPtr GetProcAddress(IntPtr library, string name);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr library);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Open(uint type,uint index,uint reserved);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Close(uint type,uint index);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Read(uint type,uint index,out BoardInfo info);
    public static string Inspect(string directory, bool readBoardInfo, uint index)
    {
        int frame=Marshal.SizeOf(typeof(CanObject)), config=Marshal.SizeOf(typeof(InitConfig)), board=Marshal.SizeOf(typeof(BoardInfo));
        if(frame!=24 || config!=16 || board!=80) throw new InvalidOperationException("Native ABI mismatch.");
        var library=LoadLibraryExW(Path.Combine(directory,"ECanVci64.dll"),IntPtr.Zero,8);
        if(library==IntPtr.Zero) throw new InvalidOperationException("DLL load failed: Win32="+Marshal.GetLastWin32Error()+". Check VC++ 2013 x64 runtime and CHUSBDLL64.dll.");
        try {
            foreach(string entry in new[]{"OpenDevice","CloseDevice","InitCAN","StartCAN","ResetCAN","ReadBoardInfo","ReadErrInfo","ReadCANStatus","Transmit","Receive"})
                if(GetProcAddress(library,entry)==IntPtr.Zero) throw new MissingMethodException(entry);
            var message="ABI verified: CAN_OBJ=24 INIT_CONFIG=16 BOARD_INFO=80; required exports loaded.";
            if(!readBoardInfo) return message+" No device opened.";
            var open=(Open)Marshal.GetDelegateForFunctionPointer(GetProcAddress(library,"OpenDevice"),typeof(Open));
            var close=(Close)Marshal.GetDelegateForFunctionPointer(GetProcAddress(library,"CloseDevice"),typeof(Close));
            var read=(Read)Marshal.GetDelegateForFunctionPointer(GetProcAddress(library,"ReadBoardInfo"),typeof(Read));
            if(open(4,index,0)!=1) throw new IOException("OpenDevice failed. Check driver, index and other programs using the adapter.");
            try {
                BoardInfo info;
                if(read(4,index,out info)!=1) throw new IOException("ReadBoardInfo failed.");
                int channels=info.Channels>=48 && info.Channels<=57 ? info.Channels-48 : info.Channels;
                return message+Environment.NewLine+"Read-only board probe: "+Encoding.ASCII.GetString(info.Type).TrimEnd('\0')+"; SN="+Encoding.ASCII.GetString(info.Serial).TrimEnd('\0')+"; channels="+channels+" (raw="+info.Channels+"); driver=0x"+info.Driver.ToString("X4")+". No CAN channel initialized and no CAN frames transmitted.";
            } finally {close(4,index);}
        } finally {FreeLibrary(library);}
    }
}
'@
}
[DepthControlGcanInspection]::Inspect($nativePath, $ReadBoardInfo.IsPresent, $DeviceIndex)
