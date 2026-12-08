using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Btop4winSensors;

/// <summary>
/// Named shared-memory block that carries the sensor snapshot from the elevated publisher to unelevated readers.
/// </summary>
/// <remarks>
/// Layout (little-endian), version 1:
/// <code>
///   0  u32  magic 'BTSN'
///   4  u32  layout version (1)
///   8  u64  sequence; odd while the publisher is writing (seqlock)
///  16  i64  last update, FILETIME UTC
///  24  u32  publisher interval, ms
///  28  u32  publisher process id
///  32  u32  values length, bytes
///  36  u32  report length, bytes
///  40..63   reserved (zero)
///  64       values, UTF-8, ValuesCapacity bytes
///  64+ValuesCapacity  report, UTF-8, ReportCapacity bytes
/// </code>
/// Values are lines of tab-separated fields, compatible with the LHM-CppExport format btop4win already parses:
/// <c>Hardware\t&lt;name&gt;\t&lt;type&gt;\t&lt;identifier&gt;</c> starts a hardware section and
/// <c>&lt;name&gt;\t&lt;type&gt;\t&lt;value&gt;\t&lt;identifier&gt;</c> is a sensor; values use '.' as decimal separator and are empty when
/// the sensor has no reading. The report is LibreHardwareMonitor's text report (used for TjMax and core mapping).
/// A reader copies the block, then re-reads the sequence: the copy is valid only if both reads match and are even.
/// </remarks>
public sealed unsafe class SharedBlock : IDisposable
{
    public const string Name = @"Global\btop4win-sensors";
    public const uint Magic = 0x4E535442; // "BTSN"
    public const uint LayoutVersion = 1;
    public const int HeaderSize = 64;
    public const int ValuesCapacity = 512 * 1024;
    public const int ReportCapacity = 512 * 1024;
    public const int TotalSize = HeaderSize + ValuesCapacity + ReportCapacity;

    // SYSTEM and Administrators: full access; Authenticated Users: read. The publisher runs elevated, whose default DACL
    // would otherwise leave the user's own unelevated processes without access.
    private const string Sddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;AU)";

    private readonly IntPtr _mapping;
    private readonly byte* _view;

    private SharedBlock(IntPtr mapping, byte* view)
    {
        _mapping = mapping;
        _view = view;
    }

    public static SharedBlock Create()
    {
        if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(Sddl, 1, out IntPtr sd, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            var sa = new Native.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Native.SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
            IntPtr mapping = Native.CreateFileMappingW(new IntPtr(-1), ref sa, Native.PAGE_READWRITE, 0, TotalSize, Name);
            if (mapping == IntPtr.Zero) throw new Win32Exception();
            byte* view = (byte*)Native.MapViewOfFile(mapping, Native.FILE_MAP_WRITE | Native.FILE_MAP_READ, 0, 0, (nuint)TotalSize);
            if (view == null) { var e = new Win32Exception(); Native.CloseHandle(mapping); throw e; }
            var block = new SharedBlock(mapping, view);
            block.InitHeader();
            return block;
        }
        finally
        {
            Native.LocalFree(sd);
        }
    }

    public static SharedBlock? OpenRead()
    {
        IntPtr mapping = Native.OpenFileMappingW(Native.FILE_MAP_READ, false, Name);
        if (mapping == IntPtr.Zero) return null;
        byte* view = (byte*)Native.MapViewOfFile(mapping, Native.FILE_MAP_READ, 0, 0, (nuint)TotalSize);
        if (view == null) { var e = new Win32Exception(); Native.CloseHandle(mapping); throw e; }
        return new SharedBlock(mapping, view);
    }

    private ref ulong Seq => ref *(ulong*)(_view + 8);

    private void InitHeader()
    {
        *(uint*)_view = Magic;
        *(uint*)(_view + 4) = LayoutVersion;
        *(uint*)(_view + 28) = (uint)Environment.ProcessId;
    }

    public void Publish(string values, string? report, int intervalMs)
    {
        byte[] v = Encoding.UTF8.GetBytes(values);
        byte[]? r = report is null ? null : Encoding.UTF8.GetBytes(report);
        int vLen = Math.Min(v.Length, ValuesCapacity);
        int rLen = r is null ? -1 : Math.Min(r.Length, ReportCapacity);

        Interlocked.Increment(ref Seq); // odd: writing
        Thread.MemoryBarrier();
        *(long*)(_view + 16) = DateTime.UtcNow.ToFileTimeUtc();
        *(uint*)(_view + 24) = (uint)intervalMs;
        *(uint*)(_view + 32) = (uint)vLen;
        new ReadOnlySpan<byte>(v, 0, vLen).CopyTo(new Span<byte>(_view + HeaderSize, ValuesCapacity));
        if (r is not null)
        {
            *(uint*)(_view + 36) = (uint)rLen;
            new ReadOnlySpan<byte>(r, 0, rLen).CopyTo(new Span<byte>(_view + HeaderSize + ValuesCapacity, ReportCapacity));
        }
        Thread.MemoryBarrier();
        Interlocked.Increment(ref Seq); // even: consistent
    }

    public readonly record struct Snapshot(uint Version, ulong Sequence, DateTime UpdatedUtc, uint IntervalMs, uint PublisherPid, string Values, string Report);

    /// <summary>Copies a consistent snapshot, retrying while the publisher is mid-write.</summary>
    public Snapshot? Read(int attempts = 50)
    {
        for (int i = 0; i < attempts; i++)
        {
            ulong s1 = Volatile.Read(ref Seq);
            if ((s1 & 1) != 0) { Thread.Sleep(1); continue; }
            if (*(uint*)_view != Magic) return null;
            uint version = *(uint*)(_view + 4);
            long ft = *(long*)(_view + 16);
            uint interval = *(uint*)(_view + 24);
            uint pid = *(uint*)(_view + 28);
            uint vLen = Math.Min(*(uint*)(_view + 32), ValuesCapacity);
            uint rLen = Math.Min(*(uint*)(_view + 36), ReportCapacity);
            string values = Encoding.UTF8.GetString(_view + HeaderSize, (int)vLen);
            string report = Encoding.UTF8.GetString(_view + HeaderSize + ValuesCapacity, (int)rLen);
            Thread.MemoryBarrier();
            if (Volatile.Read(ref Seq) == s1)
                return new Snapshot(version, s1, ft == 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(ft), interval, pid, values, report);
        }
        return null;
    }

    public void Dispose()
    {
        Native.UnmapViewOfFile((IntPtr)_view);
        Native.CloseHandle(_mapping);
    }

    private static class Native
    {
        public const uint PAGE_READWRITE = 0x04;
        public const uint FILE_MAP_WRITE = 0x0002;
        public const uint FILE_MAP_READ = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        public struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr sd, IntPtr size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileMappingW(IntPtr hFile, ref SECURITY_ATTRIBUTES sa, uint protect, uint maxHigh, uint maxLow, string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offHigh, uint offLow, nuint bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool UnmapViewOfFile(IntPtr view);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr mem);
    }
}
