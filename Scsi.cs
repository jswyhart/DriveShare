using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DriveShare;

enum DataDir { None, In, Out }

readonly record struct ScsiResult(byte Status, int DataLength, byte[]? Sense)
{
    public static ScsiResult Good(int dataLength = 0) => new(0, dataLength, null);

    public static ScsiResult Check(byte key, byte asc, byte ascq)
    {
        var s = new byte[18];
        s[0] = 0x70; s[2] = key; s[7] = 10; s[12] = asc; s[13] = ascq;
        return new(2, 0, s);
    }

    public static ScsiResult NotReady => Check(0x02, 0x3A, 0x00);
    public static ScsiResult InvalidOpcode => Check(0x05, 0x20, 0x00);
    public static ScsiResult InvalidField => Check(0x05, 0x24, 0x00);
    public static ScsiResult WriteProtected => Check(0x07, 0x27, 0x00);
}

interface IScsiBackend : IDisposable
{
    /// <summary>Runs one SCSI command. For In, fills data[0..length); for Out, data[0..length) is the payload.</summary>
    ScsiResult Execute(ReadOnlySpan<byte> cdb, byte[] data, int length, DataDir dir);
}

/// <summary>
/// Hands every SCSI command to the physical drive unchanged, so the remote computer sees
/// the real drive (reading, burning, erasing, ejecting all behave as they do locally).
/// </summary>
sealed unsafe class PassThroughBackend : IScsiBackend
{
    [StructLayout(LayoutKind.Sequential)]
    struct SPTD
    {
        public ushort Length;
        public byte ScsiStatus, PathId, TargetId, Lun, CdbLength, SenseInfoLength, DataIn;
        public uint DataTransferLength, TimeOutValue;
        public void* DataBuffer;
        public uint SenseInfoOffset;
        public fixed byte Cdb[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SPTDWB
    {
        public SPTD S;
        public uint Filler;
        public fixed byte Sense[64];
    }

    readonly SafeFileHandle _h;
    readonly bool _readOnly;
    readonly int _max;
    byte* _buf;

    public bool VolumeLocked { get; }

    public PassThroughBackend(string devicePath, bool readOnly, bool lockVolume)
    {
        // SCSI pass-through needs a read/write handle even for read commands.
        _h = Native.OpenDevice(devicePath, Native.GENERIC_READ | Native.GENERIC_WRITE);
        _readOnly = readOnly;
        var (maxTransfer, _) = Native.AdapterLimits(_h);
        _max = (int)Math.Clamp(maxTransfer, 0x8000u, 0x400000u) & ~0xFFF;
        _buf = (byte*)NativeMemory.AlignedAlloc((nuint)_max, 4096);
        if (lockVolume && Native.Ioctl(_h, Native.FSCTL_LOCK_VOLUME))
        {
            Native.Ioctl(_h, Native.FSCTL_DISMOUNT_VOLUME);
            VolumeLocked = true;
        }
    }

    static int CdbLength(byte op) => (op >> 5) switch { 0 => 6, 1 or 2 => 10, 4 => 16, _ => 12 };

    // Commands that change the disc. Refused when sharing read-only.
    static bool IsWriteCommand(byte op) => op is 0x04 or 0x0A or 0x2A or 0x2E or 0x53 or 0x54 or 0x5B or 0x5D or 0xA1 or 0xAA or 0xAE or 0xBF;

    // Commands that can take a very long time when the initiator does not ask for immediate return.
    static uint TimeoutFor(byte op) => op is 0x04 or 0x35 or 0x5B or 0xA1 or 0x54 or 0x53 ? 7200u : 180u;

    public ScsiResult Execute(ReadOnlySpan<byte> cdb, byte[] data, int length, DataDir dir)
    {
        byte op = cdb[0];
        // WRITE BUFFER can reflash drive firmware; never allow that from the network.
        if (op == 0x3B) return ScsiResult.InvalidOpcode;
        if (_readOnly && IsWriteCommand(op)) return ScsiResult.WriteProtected;

        if (length <= _max) return Single(cdb, data, 0, length, dir);

        // Transfer is larger than the local controller accepts in one go: split block reads/writes.
        if (!TrySplit(cdb, length, out uint lba, out uint count, out int bytesPerBlock)) return ScsiResult.InvalidField;
        Span<byte> sub = stackalloc byte[16];
        cdb.CopyTo(sub);
        int perChunk = _max / bytesPerBlock, offset = 0;
        if (perChunk == 0) return ScsiResult.InvalidField;
        while (count > 0)
        {
            uint n = (uint)Math.Min(perChunk, count);
            BinaryPrimitives.WriteUInt32BigEndian(sub[2..], lba);
            switch (op)
            {
                case 0x28 or 0x2A: BinaryPrimitives.WriteUInt16BigEndian(sub[7..], (ushort)n); break;
                case 0xA8 or 0xAA: BinaryPrimitives.WriteUInt32BigEndian(sub[6..], n); break;
                default: sub[6] = (byte)(n >> 16); sub[7] = (byte)(n >> 8); sub[8] = (byte)n; break; // READ CD
            }
            var r = Single(sub, data, offset, (int)n * bytesPerBlock, dir);
            if (r.Status != 0) return r;
            offset += (int)n * bytesPerBlock; lba += n; count -= n;
        }
        return ScsiResult.Good(offset);
    }

    static bool TrySplit(ReadOnlySpan<byte> cdb, int length, out uint lba, out uint count, out int bytesPerBlock)
    {
        lba = 0; count = 0; bytesPerBlock = 0;
        switch (cdb[0])
        {
            case 0x28 or 0x2A: count = BinaryPrimitives.ReadUInt16BigEndian(cdb[7..]); break;
            case 0xA8 or 0xAA: count = BinaryPrimitives.ReadUInt32BigEndian(cdb[6..]); break;
            case 0xBE: count = (uint)(cdb[6] << 16 | cdb[7] << 8 | cdb[8]); break;
            default: return false;
        }
        if (count == 0 || length % count != 0) return false;
        lba = BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]);
        bytesPerBlock = (int)(length / count);
        return true;
    }

    ScsiResult Single(ReadOnlySpan<byte> cdb, byte[] data, int offset, int length, DataDir dir)
    {
        SPTDWB w = default;
        int cdbLen = Math.Min(CdbLength(cdb[0]), cdb.Length);
        w.S.Length = (ushort)sizeof(SPTD);
        w.S.CdbLength = (byte)cdbLen;
        w.S.SenseInfoLength = 64;
        w.S.DataIn = (byte)(length == 0 || dir == DataDir.None ? 2 : dir == DataDir.In ? 1 : 0);
        w.S.DataTransferLength = (uint)length;
        w.S.TimeOutValue = TimeoutFor(cdb[0]);
        w.S.DataBuffer = length > 0 ? _buf : null;
        w.S.SenseInfoOffset = (uint)((byte*)w.Sense - (byte*)&w);
        for (int i = 0; i < cdbLen; i++) w.S.Cdb[i] = cdb[i];
        if (dir == DataDir.Out && length > 0) new ReadOnlySpan<byte>(data, offset, length).CopyTo(new Span<byte>(_buf, length));

        if (!Native.DeviceIoControl(_h, Native.IOCTL_SCSI_PASS_THROUGH_DIRECT, &w, (uint)sizeof(SPTDWB), &w, (uint)sizeof(SPTDWB), out _, IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            return err switch
            {
                21 or 1167 or 1110 or 1112 => ScsiResult.Check(0x02, 0x04, 0x00),
                1 or 5 or 50 => ScsiResult.InvalidOpcode,
                87 => ScsiResult.InvalidField,
                _ => ScsiResult.Check(0x04, 0x44, 0x00),
            };
        }

        int got = (int)Math.Min(w.S.DataTransferLength, (uint)length);
        if (dir == DataDir.In && got > 0) new ReadOnlySpan<byte>(_buf, got).CopyTo(new Span<byte>(data, offset, got));
        if (w.S.ScsiStatus == 0) return ScsiResult.Good(dir == DataDir.In ? got : 0);

        int senseLen = Math.Min((int)w.S.SenseInfoLength, 64);
        if (senseLen >= 8) senseLen = Math.Min(senseLen, 8 + w.Sense[7]);
        var sense = new byte[senseLen];
        for (int i = 0; i < senseLen; i++) sense[i] = w.Sense[i];
        return new ScsiResult(w.S.ScsiStatus, 0, sense);
    }

    public void Dispose()
    {
        _h.Dispose(); // closing the handle releases the volume lock
        if (_buf != null) { NativeMemory.AlignedFree(_buf); _buf = null; }
    }
}

/// <summary>
/// Presents a floppy drive (or a disk image file) as a plain removable SCSI disk.
/// Floppy drives are not reliably SCSI devices, so this one is emulated rather than passed through.
/// </summary>
sealed class BlockBackend : IScsiBackend
{
    const int BlockSize = 512;
    readonly SafeFileHandle _h;
    readonly bool _isDevice, _readOnly;
    readonly string _product, _serial;

    public BlockBackend(SafeFileHandle handle, bool isDevice, bool readOnly, string product, string serial)
    {
        _h = handle; _isDevice = isDevice; _readOnly = readOnly;
        _product = product; _serial = serial;
        if (isDevice && !readOnly && Native.Ioctl(_h, Native.FSCTL_LOCK_VOLUME))
            Native.Ioctl(_h, Native.FSCTL_DISMOUNT_VOLUME);
    }

    /// <summary>Number of blocks on the media, or -1 when no disk is inserted.</summary>
    long Blocks()
    {
        try { return (_isDevice ? Native.GetLength(_h) : RandomAccess.GetLength(_h)) / BlockSize; }
        catch { return -1; }
    }

    static ScsiResult Fill(byte[] data, int length, ReadOnlySpan<byte> src)
    {
        int n = Math.Min(length, src.Length);
        src[..n].CopyTo(data);
        return ScsiResult.Good(n);
    }

    static void Ascii(Span<byte> dst, string s)
    {
        dst.Fill(0x20);
        Encoding.ASCII.GetBytes(s.AsSpan(0, Math.Min(s.Length, dst.Length)), dst);
    }

    public ScsiResult Execute(ReadOnlySpan<byte> cdb, byte[] data, int length, DataDir dir)
    {
        switch (cdb[0])
        {
            case 0x00: // TEST UNIT READY
                return Blocks() < 0 ? ScsiResult.NotReady : ScsiResult.Good();
            case 0x03: // REQUEST SENSE
            {
                Span<byte> s = stackalloc byte[18];
                s.Clear(); s[0] = 0x70; s[7] = 10;
                return Fill(data, length, s);
            }
            case 0x12: return Inquiry(cdb, data, length);
            case 0x1A: // MODE SENSE(6)
            {
                Span<byte> m = stackalloc byte[4];
                m.Clear(); m[0] = 3; m[2] = (byte)(_readOnly ? 0x80 : 0);
                return Fill(data, length, m);
            }
            case 0x5A: // MODE SENSE(10)
            {
                Span<byte> m = stackalloc byte[8];
                m.Clear(); m[1] = 6; m[3] = (byte)(_readOnly ? 0x80 : 0);
                return Fill(data, length, m);
            }
            case 0x15 or 0x55 or 0x1B or 0x1E or 0x2F: // MODE SELECT, START STOP, PREVENT ALLOW, VERIFY
                return ScsiResult.Good();
            case 0x35: // SYNCHRONIZE CACHE
                try { RandomAccess.FlushToDisk(_h); } catch { }
                return ScsiResult.Good();
            case 0x25: // READ CAPACITY(10)
            {
                long blocks = Blocks();
                if (blocks < 0) return ScsiResult.NotReady;
                Span<byte> c = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(c, (uint)Math.Min(blocks - 1, uint.MaxValue));
                BinaryPrimitives.WriteUInt32BigEndian(c[4..], BlockSize);
                return Fill(data, length, c);
            }
            case 0x9E when (cdb[1] & 0x1F) == 0x10: // READ CAPACITY(16)
            {
                long blocks = Blocks();
                if (blocks < 0) return ScsiResult.NotReady;
                Span<byte> c = stackalloc byte[32];
                c.Clear();
                BinaryPrimitives.WriteUInt64BigEndian(c, (ulong)(blocks - 1));
                BinaryPrimitives.WriteUInt32BigEndian(c[8..], BlockSize);
                return Fill(data, length, c);
            }
            case 0x08: return ReadWrite(false, (uint)((cdb[1] & 0x1F) << 16 | cdb[2] << 8 | cdb[3]), cdb[4] == 0 ? 256u : cdb[4], data, length);
            case 0x0A: return ReadWrite(true, (uint)((cdb[1] & 0x1F) << 16 | cdb[2] << 8 | cdb[3]), cdb[4] == 0 ? 256u : cdb[4], data, length);
            case 0x28: return ReadWrite(false, BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt16BigEndian(cdb[7..]), data, length);
            case 0x2A: return ReadWrite(true, BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt16BigEndian(cdb[7..]), data, length);
            case 0xA8: return ReadWrite(false, BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt32BigEndian(cdb[6..]), data, length);
            case 0xAA: return ReadWrite(true, BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt32BigEndian(cdb[6..]), data, length);
            case 0x88: return ReadWrite(false, (long)BinaryPrimitives.ReadUInt64BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt32BigEndian(cdb[10..]), data, length);
            case 0x8A: return ReadWrite(true, (long)BinaryPrimitives.ReadUInt64BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt32BigEndian(cdb[10..]), data, length);
            default: return ScsiResult.InvalidOpcode;
        }
    }

    ScsiResult Inquiry(ReadOnlySpan<byte> cdb, byte[] data, int length)
    {
        if ((cdb[1] & 1) == 0)
        {
            Span<byte> s = stackalloc byte[36];
            s.Clear();
            s[1] = 0x80; // removable
            s[2] = 0x05; s[3] = 0x02; s[4] = 31;
            Ascii(s.Slice(8, 8), "DRVSHARE");
            Ascii(s.Slice(16, 16), _product);
            Ascii(s.Slice(32, 4), "1.0");
            return Fill(data, length, s);
        }
        byte[] serial = Encoding.ASCII.GetBytes(_serial);
        switch (cdb[2])
        {
            case 0x00: return Fill(data, length, [0, 0x00, 0, 3, 0x00, 0x80, 0x83]);
            case 0x80:
            {
                var p = new byte[4 + serial.Length];
                p[1] = 0x80; p[3] = (byte)serial.Length;
                serial.CopyTo(p, 4);
                return Fill(data, length, p);
            }
            case 0x83:
            {
                byte[] id = Encoding.ASCII.GetBytes("DRVSHARE" + _serial);
                var p = new byte[8 + id.Length];
                p[1] = 0x83; p[3] = (byte)(4 + id.Length);
                p[4] = 0x02; p[5] = 0x01; p[7] = (byte)id.Length;
                id.CopyTo(p, 8);
                return Fill(data, length, p);
            }
            default: return ScsiResult.InvalidField;
        }
    }

    ScsiResult ReadWrite(bool write, long lba, uint count, byte[] data, int length)
    {
        long blocks = Blocks();
        if (blocks < 0) return ScsiResult.NotReady;
        if (lba + count > blocks) return ScsiResult.Check(0x05, 0x21, 0x00); // LBA out of range
        long bytes = (long)count * BlockSize;
        if (bytes > length) return ScsiResult.InvalidField;
        if (write && _readOnly) return ScsiResult.WriteProtected;
        try
        {
            if (write)
            {
                RandomAccess.Write(_h, new ReadOnlySpan<byte>(data, 0, (int)bytes), lba * BlockSize);
                return ScsiResult.Good();
            }
            int done = 0;
            while (done < bytes)
            {
                int n = RandomAccess.Read(_h, new Span<byte>(data, done, (int)bytes - done), lba * BlockSize + done);
                if (n <= 0) break;
                done += n;
            }
            return done == bytes ? ScsiResult.Good(done) : ScsiResult.Check(0x03, 0x11, 0x00);
        }
        catch (Exception ex)
        {
            return (ex.HResult & 0xFFFF) switch
            {
                19 => ScsiResult.WriteProtected,
                21 or 1112 => ScsiResult.NotReady,
                5 => ScsiResult.Check(0x07, 0x27, 0x00),
                _ => ScsiResult.Check(0x03, (byte)(write ? 0x0C : 0x11), 0x00),
            };
        }
    }

    public void Dispose() => _h.Dispose();
}
