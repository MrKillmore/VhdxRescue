using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VhdxRescue;

/// <summary>Little-Endian-Hilfsfunktionen.</summary>
internal static class Le
{
    public static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o, 2));
    public static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(o, 4));
    public static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8));
    public static long I64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt64LittleEndian(s.Slice(o, 8));

    public static bool IsZero(ReadOnlySpan<byte> s)
    {
        foreach (byte b in s) if (b != 0) return false;
        return true;
    }
}

internal static class Fmt
{
    public static string Size(long bytes)
    {
        if (bytes < 0) return "?";
        double v = bytes;
        string[] u = { "B", "KiB", "MiB", "GiB", "TiB" };
        int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:F2} {u[i]}";
    }

    public static string Time(long fileTime)
    {
        try { return fileTime <= 0 ? "-" : DateTime.FromFileTimeUtc(fileTime).ToString("yyyy-MM-dd HH:mm"); }
        catch (ArgumentOutOfRangeException) { return "-"; }
    }
}

/// <summary>
/// Ausschließlich lesender Zugriff auf einen Datenträger (\\.\PhysicalDriveN) oder eine Image-Datei.
/// Es gibt in dieser Klasse keinen schreibenden Codepfad; das Handle wird nur mit GENERIC_READ geöffnet.
/// </summary>
public sealed class DiskReader : IDisposable
{
    private const long Align = 4096;
    private readonly SafeFileHandle _handle;
    private byte[] _scratch = Array.Empty<byte>();

    public string Path { get; }
    public long Length { get; }

    public DiskReader(string path, long sizeOverride = 0)
    {
        Path = path;
        bool device = OperatingSystem.IsWindows() && path.StartsWith(@"\\.\", StringComparison.Ordinal);
        if (device)
        {
            _handle = CreateFileW(path, GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero,
                OpenExisting, FileFlagSequentialScan, IntPtr.Zero);
            if (_handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"'{path}' kann nicht geöffnet werden: {new Win32Exception(err).Message} " +
                                      "(als Administrator starten?)");
            }
            long len = sizeOverride;
            if (len <= 0 && !DeviceIoControl(_handle, IoctlDiskGetLengthInfo, IntPtr.Zero, 0, out len, 8, out _, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"Größe von '{path}' nicht ermittelbar: {new Win32Exception(err).Message}. " +
                                      "Bitte mit --size <Bytes> angeben.");
            }
            Length = len;
        }
        else
        {
            _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.SequentialScan);
            Length = sizeOverride > 0 ? sizeOverride : RandomAccess.GetLength(_handle);
        }
        if (Length <= 0) throw new IOException($"Größe von '{path}' ist 0. Bitte mit --size <Bytes> angeben.");
    }

    /// <summary>Rohes Lesen. Offset und Länge müssen bei Geräten sektorausgerichtet sein.</summary>
    public int Read(long offset, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = RandomAccess.Read(_handle, buffer.Slice(total), offset + total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>Liest einen beliebigen Bereich; die Ausrichtung auf 4096 Bytes wird intern hergestellt.</summary>
    public bool ReadExact(long offset, byte[] dest, int length)
    {
        if (offset < 0 || length <= 0 || length > dest.Length || offset > Length - length) return false;
        long start = offset & ~(Align - 1);
        long end = Math.Min((offset + length + Align - 1) & ~(Align - 1), Length);
        int need = (int)(end - start);
        if (_scratch.Length < need) _scratch = new byte[need];
        int n;
        try { n = Read(start, _scratch.AsSpan(0, need)); }
        catch (IOException) { return false; }
        int skip = (int)(offset - start);
        if (n < skip + length) return false;
        Buffer.BlockCopy(_scratch, skip, dest, 0, length);
        return true;
    }

    public byte[]? ReadAt(long offset, int length)
    {
        if (length <= 0) return null;
        var b = new byte[length];
        return ReadExact(offset, b, length) ? b : null;
    }

    public void Dispose() => _handle.Dispose();

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 1, FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer,
        uint nInBufferSize, out long lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
}
