using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DriveShare;

/// <summary>
/// A minimal iSCSI initiator used by --selftest to exercise the target over loopback:
/// login (with CHAP when a password is set), discovery, reads, multi-burst writes, logout.
/// </summary>
sealed class MiniInitiator : IDisposable
{
    readonly TcpClient _tcp;
    readonly NetworkStream _s;
    readonly byte[] _isid = [0x80, 0x12, 0x34, 0x56, 0x00, 0x01];
    uint _cmdSN = 1, _expStatSN, _itt = 1;

    public MiniInitiator(int port)
    {
        _tcp = new TcpClient("127.0.0.1", port) { NoDelay = true };
        _s = _tcp.GetStream();
    }

    void Send(byte[] hdr, ReadOnlySpan<byte> data)
    {
        hdr[5] = (byte)(data.Length >> 16); hdr[6] = (byte)(data.Length >> 8); hdr[7] = (byte)data.Length;
        _s.Write(hdr);
        _s.Write(data);
        int pad = (4 - data.Length % 4) % 4;
        if (pad > 0) _s.Write(new byte[pad]);
    }

    (byte[] hdr, byte[] data) Receive()
    {
        var hdr = new byte[48];
        _s.ReadExactly(hdr);
        int len = hdr[5] << 16 | hdr[6] << 8 | hdr[7];
        var data = new byte[len];
        _s.ReadExactly(data);
        int pad = (4 - len % 4) % 4;
        if (pad > 0) _s.ReadExactly(new byte[pad]);
        return (hdr, data);
    }

    static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
    static void Put32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);

    Dictionary<string, string> LoginStep(int csg, int nsg, bool transit, params string[] keys)
    {
        var hdr = new byte[48];
        hdr[0] = 0x43;
        hdr[1] = (byte)((transit ? 0x80 : 0) | csg << 2 | (transit ? nsg : 0));
        _isid.CopyTo(hdr, 8);
        Put32(hdr, 16, 0xABCD0000);
        Put32(hdr, 24, _cmdSN);
        Put32(hdr, 28, _expStatSN);
        Send(hdr, Encoding.ASCII.GetBytes(string.Concat(keys.Select(k => k + "\0"))));
        var (rh, rd) = Receive();
        if ((rh[0] & 0x3F) != 0x23) throw new Exception($"expected login response, got 0x{rh[0]:X2}");
        if (rh[36] != 0) throw new Exception($"login refused: status {rh[36]:X2}{rh[37]:X2}");
        _expStatSN = U32(rh, 24) + 1;
        var kv = new Dictionary<string, string>();
        foreach (string pair in Encoding.ASCII.GetString(rd).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            kv[pair[..eq]] = pair[(eq + 1)..];
        }
        return kv;
    }

    public void Login(string? target, string? password)
    {
        string[] who = target == null
            ? ["InitiatorName=iqn.2026-12.local.driveshare:selftest", "SessionType=Discovery"]
            : ["InitiatorName=iqn.2026-12.local.driveshare:selftest", "SessionType=Normal", "TargetName=" + target];
        if (password == null) LoginStep(0, 1, true, [.. who, "AuthMethod=None"]);
        else
        {
            var r = LoginStep(0, 1, false, [.. who, "AuthMethod=CHAP,None"]);
            if (r.GetValueOrDefault("AuthMethod") != "CHAP") throw new Exception("target did not ask for CHAP");
            r = LoginStep(0, 1, false, "CHAP_A=5");
            byte id = byte.Parse(r["CHAP_I"]);
            byte[] challenge = Convert.FromHexString(r["CHAP_C"][2..]);
            byte[] secret = Encoding.UTF8.GetBytes(password);
            byte[] response = MD5.HashData([id, .. secret, .. challenge]);
            LoginStep(0, 1, true, "CHAP_N=selftest", "CHAP_R=0x" + Convert.ToHexString(response));
        }
        LoginStep(1, 3, true, "HeaderDigest=None", "DataDigest=None", "MaxRecvDataSegmentLength=65536",
            "InitialR2T=No", "ImmediateData=Yes", "MaxBurstLength=65536", "FirstBurstLength=16384");
    }

    public string SendTargets()
    {
        var hdr = new byte[48];
        hdr[0] = 0x04; hdr[1] = 0x80;
        Put32(hdr, 16, _itt++); Put32(hdr, 20, 0xFFFFFFFF);
        Put32(hdr, 24, _cmdSN++); Put32(hdr, 28, _expStatSN);
        Send(hdr, Encoding.ASCII.GetBytes("SendTargets=All\0"));
        var (rh, rd) = Receive();
        if ((rh[0] & 0x3F) != 0x24) throw new Exception("expected text response");
        _expStatSN = U32(rh, 24) + 1;
        return Encoding.ASCII.GetString(rd).Replace('\0', ' ').Trim();
    }

    /// <summary>Runs a SCSI command; returns (status, data read, sense).</summary>
    public (byte status, byte[] data, byte[] sense) Command(byte[] cdb, int readLength = 0, byte[]? writeData = null)
    {
        uint itt = _itt++;
        var hdr = new byte[48];
        hdr[0] = 0x01;
        hdr[1] = (byte)(0x80 | (readLength > 0 ? 0x40 : 0) | (writeData != null ? 0x20 : 0) | 1);
        Put32(hdr, 16, itt);
        Put32(hdr, 20, (uint)(writeData?.Length ?? readLength));
        Put32(hdr, 24, _cmdSN++); Put32(hdr, 28, _expStatSN);
        cdb.CopyTo(hdr, 32);
        int immediate = Math.Min(writeData?.Length ?? 0, 16384);
        Send(hdr, writeData == null ? default : writeData.AsSpan(0, immediate));

        var result = new byte[readLength];
        int got = 0;
        while (true)
        {
            var (rh, rd) = Receive();
            switch (rh[0] & 0x3F)
            {
                case 0x25: // Data-In
                    rd.CopyTo(result, U32(rh, 40));
                    got = Math.Max(got, (int)U32(rh, 40) + rd.Length);
                    if ((rh[1] & 0x01) != 0)
                    {
                        _expStatSN = U32(rh, 24) + 1;
                        return (rh[3], result[..got], []);
                    }
                    break;
                case 0x31: // R2T: send the requested burst as Data-Out PDUs
                {
                    uint ttt = U32(rh, 20), offset = U32(rh, 40), want = U32(rh, 44), sn = 0;
                    while (want > 0)
                    {
                        uint n = Math.Min(want, 8192);
                        var dh = new byte[48];
                        dh[0] = 0x05; dh[1] = (byte)(n == want ? 0x80 : 0);
                        Put32(dh, 16, itt); Put32(dh, 20, ttt); Put32(dh, 28, _expStatSN);
                        Put32(dh, 36, sn++); Put32(dh, 40, offset);
                        Send(dh, writeData.AsSpan((int)offset, (int)n));
                        offset += n; want -= n;
                    }
                    break;
                }
                case 0x21: // SCSI response
                    _expStatSN = U32(rh, 24) + 1;
                    return (rh[3], result[..got], rd.Length > 2 ? rd[2..] : []);
                default: throw new Exception($"unexpected PDU 0x{rh[0]:X2}");
            }
        }
    }

    public void Nop()
    {
        var hdr = new byte[48];
        hdr[0] = 0x40; hdr[1] = 0x80;
        Put32(hdr, 16, _itt++); Put32(hdr, 20, 0xFFFFFFFF);
        Put32(hdr, 24, _cmdSN); Put32(hdr, 28, _expStatSN);
        Send(hdr, "ping"u8);
        var (rh, rd) = Receive();
        if ((rh[0] & 0x3F) != 0x20 || Encoding.ASCII.GetString(rd) != "ping") throw new Exception("NOP was not echoed");
        _expStatSN = U32(rh, 24) + 1;
    }

    public void Logout()
    {
        var hdr = new byte[48];
        hdr[0] = 0x06; hdr[1] = 0x80;
        Put32(hdr, 16, _itt++);
        Put32(hdr, 24, _cmdSN++); Put32(hdr, 28, _expStatSN);
        Send(hdr, default);
        var (rh, _) = Receive();
        if ((rh[0] & 0x3F) != 0x26) throw new Exception("expected logout response");
    }

    public void Dispose() => _tcp.Dispose();
}

static class SelfTest
{
    public static int Run(Config cfg)
    {
        string image = Path.Combine(Path.GetTempPath(), $"driveshare-selftest-{Guid.NewGuid():N}.img");
        int failures = 0;
        void Check(string what, bool ok, string detail = "")
        {
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}{(detail.Length > 0 ? "  (" + detail + ")" : "")}");
            if (!ok) failures++;
        }

        try
        {
            byte[] original = RandomNumberGenerator.GetBytes(1474560);
            File.WriteAllBytes(image, original);
            cfg.Images.Add(image);
            if (cfg.IscsiPort == 3260) cfg.IscsiPort = 13260;
            var reg = DriveRegistry.Discover(cfg);
            var server = new IscsiServer(cfg, reg);
            server.Start(loopbackOnly: true);
            var img = reg.Drives.First(d => d.Kind == DriveKind.Image);

            Console.WriteLine("Discovery");
            using (var c = new MiniInitiator(cfg.IscsiPort))
            {
                c.Login(null, cfg.Password);
                string targets = c.SendTargets();
                Check("SendTargets lists every shared drive", reg.Drives.All(d => targets.Contains(d.Iqn)), $"{reg.Drives.Count} targets");
                c.Logout();
            }

            if (cfg.Password != null)
            {
                Console.WriteLine("Authentication");
                bool refused = false;
                try { using var c = new MiniInitiator(cfg.IscsiPort); c.Login(img.Iqn, "wrong-password-1"); }
                catch { refused = true; }
                Check("wrong password is refused", refused);
            }

            Console.WriteLine("Emulated disk (image file)");
            using (var c = new MiniInitiator(cfg.IscsiPort))
            {
                c.Login(img.Iqn, cfg.Password);
                var inq = c.Command([0x12, 0, 0, 0, 36, 0], 36);
                Check("INQUIRY", inq.status == 0 && Encoding.ASCII.GetString(inq.data, 8, 8) == "DRVSHARE");
                var luns = c.Command([0xA0, 0, 0, 0, 0, 0, 0, 0, 0, 16, 0, 0], 16);
                Check("REPORT LUNS", luns.status == 0 && luns.data.Length == 16 && luns.data[3] == 8);
                var cap = c.Command([0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0], 8);
                uint last = BinaryPrimitives.ReadUInt32BigEndian(cap.data);
                Check("READ CAPACITY", cap.status == 0 && last == 2879, $"{last + 1} blocks");
                var rd = c.Command([0x28, 0, 0, 0, 0, 100, 0, 0x02, 0x00, 0], 512 * 512);
                Check("READ(10) 256 KB across several Data-In PDUs", rd.status == 0 && rd.data.AsSpan().SequenceEqual(original.AsSpan(100 * 512, 512 * 512)));

                var bad = c.Command([0x28, 0, 0, 0, 0x0B, 0x40, 0, 0, 8, 0], 8 * 512);
                Check("read past the end reports an error with sense data", bad.status == 2 && bad.sense.Length >= 14 && bad.sense[12] == 0x21);
                var unknown = c.Command([0xEE, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                Check("unknown command is rejected cleanly", unknown.status == 2);

                if (!cfg.ReadOnly)
                {
                    byte[] pattern = RandomNumberGenerator.GetBytes(300 * 512);
                    var wr = c.Command([0x2A, 0, 0, 0, 0, 10, 0, 0x01, 0x2C, 0], 0, pattern);
                    Check("WRITE(10) 150 KB with immediate data + R2T bursts", wr.status == 0);
                    var back = c.Command([0x28, 0, 0, 0, 0, 10, 0, 0x01, 0x2C, 0], 300 * 512);
                    Check("data reads back identical", back.status == 0 && back.data.AsSpan().SequenceEqual(pattern));
                    c.Command([0x35, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                    using (var fs = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        byte[] onDisk = new byte[pattern.Length];
                        fs.Position = 10 * 512;
                        fs.ReadExactly(onDisk);
                        Check("data landed in the image file", onDisk.AsSpan().SequenceEqual(pattern));
                    }
                }
                else
                {
                    var wr = c.Command([0x2A, 0, 0, 0, 0, 10, 0, 0, 1, 0], 0, new byte[512]);
                    Check("write is refused in read-only mode", wr.status == 2 && wr.sense[2] == 0x07);
                }
                c.Nop();
                Check("NOP ping", true);

                bool second = false;
                try { using var c2 = new MiniInitiator(cfg.IscsiPort); c2.Login(img.Iqn, cfg.Password); second = true; c2.Logout(); }
                catch { }
                Check("same initiator reconnecting takes over the session", second);
            }

            foreach (var d in reg.Drives.Where(d => d.Kind == DriveKind.Optical))
            {
                Console.WriteLine($"Physical drive {d.Letter}: ({d.Model}) - SCSI pass-through, read-only checks");
                try
                {
                    using var c = new MiniInitiator(cfg.IscsiPort);
                    c.Login(d.Iqn, cfg.Password);
                    var inq = c.Command([0x12, 0, 0, 0, 96, 0], 96);
                    Check("INQUIRY reaches the real drive", inq.status == 0 && (inq.data[0] & 0x1F) == 5,
                        inq.data.Length >= 32 ? Encoding.ASCII.GetString(inq.data, 8, 24).Trim() : "");
                    var cap = c.Command([0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0], 8);
                    if (cap.status != 0) { Console.WriteLine("  (no disc in the drive; skipping read test)"); c.Logout(); continue; }
                    uint blocks = BinaryPrimitives.ReadUInt32BigEndian(cap.data) + 1;
                    uint bs = BinaryPrimitives.ReadUInt32BigEndian(cap.data.AsSpan(4));
                    Check("READ CAPACITY", bs == 2048, $"{(long)blocks * bs / 1048576} MB");
                    var rd = c.Command([0x28, 0, 0, 0, 0, 16, 0, 0, 0x20, 0], 32 * 2048);
                    string sig = rd.data.Length > 6 ? Encoding.ASCII.GetString(rd.data, 1, 5) : "";
                    Check("READ(10) of the volume descriptors", rd.status == 0 && rd.data.Length == 32 * 2048, $"signature \"{sig}\"");
                    var big = c.Command([0x28, 0, 0, 0, 1, 0, 0, 0x04, 0x00, 0], 1024 * 2048);
                    Check("READ(10) of 2 MB in one command (split for the local controller)", big.status == 0 && big.data.Length == 1024 * 2048);
                    var fw = c.Command([0x3B, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                    Check("firmware-flash command is blocked", fw.status == 2);
                    c.Logout();
                }
                catch (Exception ex) { Check("session", false, ex.Message); }
            }
            server.Stop();
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  " + ex);
            failures++;
        }
        finally
        {
            Thread.Sleep(300);
            try { File.Delete(image); } catch { }
        }
        Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) failed.");
        return failures == 0 ? 0 : 1;
    }
}
