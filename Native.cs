using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DriveShare;

static class Log
{
    static readonly object Gate = new();
    public static void Info(string msg)
    {
        lock (Gate) Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
    }
}

/// <summary>Win32 calls used to talk to drives directly.</summary>
static unsafe class Native
{
    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

    public const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x4D014;
    public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
    public const uint IOCTL_STORAGE_EJECT_MEDIA = 0x2D4808;
    public const uint IOCTL_DISK_GET_LENGTH_INFO = 0x7405C;
    public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY = 0x70000;
    public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x700A0;
    public const uint FSCTL_LOCK_VOLUME = 0x90018;
    public const uint FSCTL_DISMOUNT_VOLUME = 0x90020;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle h, uint code, void* inBuf, uint inSize, void* outBuf, uint outSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint QueryDosDeviceW(string name, char* buf, uint max);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    public static extern int SHCreateStreamOnFileEx(string file, uint mode, uint attrs, bool create, IntPtr template, [MarshalAs(UnmanagedType.Interface)] out object stream);

    public static SafeFileHandle OpenDevice(string path, uint access)
    {
        var h = CreateFileW(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            throw new Win32Exception(err, $"Cannot open {path}: {new Win32Exception(err).Message}");
        }
        return h;
    }

    public static bool Ioctl(SafeFileHandle h, uint code) => DeviceIoControl(h, code, null, 0, null, 0, out _, IntPtr.Zero);

    /// <summary>Kernel device name behind a drive letter, e.g. \Device\Floppy0 or \Device\CdRom0.</summary>
    public static string DosTarget(string letter)
    {
        char* buf = stackalloc char[512];
        uint n = QueryDosDeviceW(letter + ":", buf, 512);
        return n == 0 ? "" : new string(buf);
    }

    /// <summary>Size in bytes of the media behind a volume handle; throws if there is no media.</summary>
    public static long GetLength(SafeFileHandle h)
    {
        long len;
        if (DeviceIoControl(h, IOCTL_DISK_GET_LENGTH_INFO, null, 0, &len, 8, out _, IntPtr.Zero) && len > 0) return len;
        byte* g = stackalloc byte[64];
        if (DeviceIoControl(h, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, g, 64, out _, IntPtr.Zero))
        {
            len = *(long*)(g + 24);
            if (len > 0) return len;
        }
        if (DeviceIoControl(h, IOCTL_DISK_GET_DRIVE_GEOMETRY, null, 0, g, 24, out _, IntPtr.Zero))
        {
            long cyl = *(long*)g;
            uint tpc = *(uint*)(g + 12), spt = *(uint*)(g + 16), bps = *(uint*)(g + 20);
            len = cyl * tpc * spt * bps;
            if (len > 0) return len;
        }
        throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Largest single transfer the drive's controller accepts, and its buffer alignment mask.</summary>
    public static (uint maxTransfer, uint alignMask) AdapterLimits(SafeFileHandle h)
    {
        uint* query = stackalloc uint[3];
        query[0] = 1; // StorageAdapterProperty
        query[1] = 0; // PropertyStandardQuery
        byte* desc = stackalloc byte[64];
        if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, 12, desc, 64, out uint got, IntPtr.Zero) || got < 20)
            return (0x10000, 0);
        uint maxLen = *(uint*)(desc + 8), pages = *(uint*)(desc + 12), mask = *(uint*)(desc + 16);
        if (pages > 1) maxLen = Math.Min(maxLen, (pages - 1) * 4096);
        return (maxLen, mask);
    }

    /// <summary>Vendor and product strings of a drive, for display.</summary>
    public static string DeviceModel(string devicePath)
    {
        try
        {
            using var h = OpenDevice(devicePath, 0);
            uint* query = stackalloc uint[3];
            query[0] = 0; // StorageDeviceProperty
            query[1] = 0;
            byte* d = stackalloc byte[1024];
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, 12, d, 1024, out uint got, IntPtr.Zero) || got < 24) return "";
            string Str(uint off)
            {
                if (off == 0 || off >= got) return "";
                int n = 0;
                while (off + n < got && d[off + n] != 0) n++;
                return Encoding.ASCII.GetString(d + off, n).Trim();
            }
            return (Str(*(uint*)(d + 12)) + " " + Str(*(uint*)(d + 16))).Trim();
        }
        catch { return ""; }
    }
}
