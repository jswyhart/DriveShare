using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DriveShare;

/// <summary>
/// A small iSCSI target (RFC 7143). Each shared drive is its own target with a single LUN 0.
/// Windows and Linux both ship an iSCSI initiator, so no software is needed on the other computer.
/// </summary>
sealed class IscsiServer
{
    readonly Config _cfg;
    readonly DriveRegistry _reg;
    TcpListener? _listener;

    public IscsiServer(Config cfg, DriveRegistry reg) { _cfg = cfg; _reg = reg; }

    public void Start(bool loopbackOnly = false)
    {
        _listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.IPv6Any, _cfg.IscsiPort);
        if (!loopbackOnly) _listener.Server.DualMode = true;
        _listener.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "iscsi-accept" }.Start();
    }

    public void Stop() => _listener?.Stop();

    void AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try { client = _listener!.AcceptTcpClient(); }
            catch { return; }
            var conn = new IscsiConnection(client, _cfg, _reg);
            new Thread(conn.Run) { IsBackground = true, Name = "iscsi-conn" }.Start();
        }
    }
}

sealed class ScsiTask
{
    public uint Itt, Edtl, Ttt, R2TSn;
    public int Lun, Received;
    public bool Read, Write;
    public volatile bool Aborted;
    public byte[] Cdb = new byte[16];
    public byte[] LunBytes = new byte[8];
    public byte[] Data = [];
}

sealed class IscsiConnection
{
    const int MaxDataSegment = 1 << 24;
    const int OurMaxRecv = 262144;
    const uint CmdWindow = 32;
    const uint MaxTransfer = 64 << 20;

    readonly TcpClient _tcp;
    readonly NetworkStream _s;
    readonly Config _cfg;
    readonly DriveRegistry _reg;
    readonly object _sendLock = new();
    readonly string _peer;
    readonly ManualResetEventSlim _closed = new();

    uint _statSN = 1, _expCmdSN, _nextTtt = 1;
    bool _first = true, _fullFeature, _discovery, _authed;
    int _chapState;
    byte _chapId;
    byte[] _chapChallenge = [];
    string? _initiator;
    SharedDrive? _drive;
    IScsiBackend? _backend;
    int _maxSend = 8192, _maxBurst = 262144;
    Thread? _worker;

    readonly Dictionary<uint, ScsiTask> _pendingWrites = new();
    readonly ConcurrentDictionary<uint, ScsiTask> _tasks = new();
    readonly BlockingCollection<ScsiTask> _queue = new();

    public IscsiConnection(TcpClient tcp, Config cfg, DriveRegistry reg)
    {
        _tcp = tcp; _cfg = cfg; _reg = reg;
        _tcp.NoDelay = true;
        _s = tcp.GetStream();
        _peer = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
    }

    public void Close() { try { _tcp.Close(); } catch { } }
    public bool WaitClosed(int ms) => _closed.Wait(ms);

    static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
    static void Put32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);

    bool ReadFull(byte[] buf, int count)
    {
        int done = 0;
        while (done < count)
        {
            int n = _s.Read(buf, done, count - done);
            if (n <= 0) return false;
            done += n;
        }
        return true;
    }

    /// <summary>Sends one PDU. Fills in the data length and the sequence numbers shared by all target PDUs.</summary>
    void Send(byte[] hdr, ReadOnlySpan<byte> data, bool bumpStatSN)
    {
        hdr[5] = (byte)(data.Length >> 16); hdr[6] = (byte)(data.Length >> 8); hdr[7] = (byte)data.Length;
        int pad = (4 - data.Length % 4) % 4;
        byte[] packet = new byte[48 + data.Length + pad];
        lock (_sendLock)
        {
            Put32(hdr, 24, _statSN);
            if (bumpStatSN) _statSN++;
            uint exp = Volatile.Read(ref _expCmdSN);
            Put32(hdr, 28, exp);
            Put32(hdr, 32, exp + CmdWindow - 1);
            hdr.CopyTo(packet, 0);
            data.CopyTo(packet.AsSpan(48));
            _s.Write(packet, 0, packet.Length);
        }
    }

    public void Run()
    {
        try
        {
            var hdr = new byte[48];
            var skip = new byte[1024];
            while (ReadFull(hdr, 48))
            {
                int ahs = hdr[4] * 4;
                int dlen = hdr[5] << 16 | hdr[6] << 8 | hdr[7];
                if (dlen > MaxDataSegment) break;
                if (ahs > 0 && !ReadFull(skip, ahs)) break;
                var data = new byte[dlen];
                if (!ReadFull(data, dlen)) break;
                int pad = (4 - dlen % 4) % 4;
                if (pad > 0 && !ReadFull(skip, pad)) break;

                int op = hdr[0] & 0x3F;
                bool immediate = (hdr[0] & 0x40) != 0;

                if (!_fullFeature)
                {
                    if (op != 0x03 || !Login(hdr, data)) break;
                    continue;
                }

                if (!immediate && op is 0x00 or 0x01 or 0x02 or 0x04 or 0x06)
                    Volatile.Write(ref _expCmdSN, U32(hdr, 24) + 1);

                bool keepGoing = true;
                switch (op)
                {
                    case 0x00: NopOut(hdr, data); break;
                    case 0x01 when !_discovery: ScsiCommand(hdr, data); break;
                    case 0x02: TaskManagement(hdr); break;
                    case 0x04: Text(hdr, data); break;
                    case 0x05 when !_discovery: DataOut(hdr, data); break;
                    case 0x06: Logout(hdr); keepGoing = false; break;
                    default: Reject(hdr); break;
                }
                if (!keepGoing) break;
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Log.Info($"iSCSI connection from {_peer} failed: {ex.Message}"); }
        finally { Cleanup(); }
    }

    void Cleanup()
    {
        Close();
        _queue.CompleteAdding();
        foreach (var t in _tasks.Values) t.Aborted = true;
        _worker?.Join();
        _backend?.Dispose();
        if (_drive != null)
        {
            _drive.DetachIscsi(this);
            if (_fullFeature) Log.Info($"{_initiator} ({_peer}) disconnected from {_drive.Id.ToUpperInvariant()}");
        }
        _closed.Set();
    }

    // ---------------------------------------------------------------- login

    static Dictionary<string, string> ParseKeys(byte[] data)
    {
        var d = new Dictionary<string, string>();
        foreach (string pair in Encoding.UTF8.GetString(data).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0) d[pair[..eq]] = pair[(eq + 1)..];
        }
        return d;
    }

    static byte[] PackKeys(List<string> keys)
    {
        var ms = new MemoryStream();
        foreach (string k in keys) { ms.Write(Encoding.UTF8.GetBytes(k)); ms.WriteByte(0); }
        return ms.ToArray();
    }

    bool LoginFail(byte[] req, byte statusClass, byte detail, string why)
    {
        Log.Info($"iSCSI login from {_peer} refused: {why}");
        var hdr = new byte[48];
        hdr[0] = 0x23; hdr[1] = (byte)(req[1] & 0x0C);
        Array.Copy(req, 8, hdr, 8, 6);
        Array.Copy(req, 16, hdr, 16, 4);
        hdr[36] = statusClass; hdr[37] = detail;
        Send(hdr, default, true);
        return false;
    }

    bool Login(byte[] req, byte[] data)
    {
        bool transit = (req[1] & 0x80) != 0;
        int csg = (req[1] >> 2) & 3, nsg = req[1] & 3;
        if ((req[1] & 0x40) != 0) return LoginFail(req, 2, 0, "multi-PDU login text is not supported");
        var kv = ParseKeys(data);
        var reply = new List<string>();

        if (_first)
        {
            _first = false;
            _expCmdSN = U32(req, 24);
            if (!kv.TryGetValue("InitiatorName", out _initiator)) return LoginFail(req, 2, 7, "no InitiatorName");
            _discovery = kv.TryGetValue("SessionType", out var st) && st == "Discovery";
            if (!_discovery)
            {
                if (!kv.TryGetValue("TargetName", out var tn)) return LoginFail(req, 2, 7, "no TargetName");
                _drive = _reg.FindByIqn(tn);
                if (_drive == null) return LoginFail(req, 2, 3, $"unknown target {tn}");
            }
            reply.Add("TargetPortalGroupTag=1");
        }

        bool canTransit;
        if (csg == 0)
        {
            if (_cfg.Password == null)
            {
                if (kv.TryGetValue("AuthMethod", out var am))
                {
                    if (!am.Split(',').Contains("None")) return LoginFail(req, 2, 1, "initiator insists on authentication but no password is set");
                    reply.Add("AuthMethod=None");
                }
                _authed = true;
            }
            else if (_chapState == 0)
            {
                if (!kv.TryGetValue("AuthMethod", out var am) || !am.Split(',').Contains("CHAP"))
                    return LoginFail(req, 2, 1, "a password is required (CHAP) but the initiator did not offer it");
                reply.Add("AuthMethod=CHAP");
                _chapState = 1;
            }
            else if (_chapState == 1)
            {
                if (!kv.TryGetValue("CHAP_A", out var algs) || !algs.Split(',').Contains("5"))
                    return LoginFail(req, 2, 1, "initiator does not support CHAP with MD5");
                _chapId = (byte)RandomNumberGenerator.GetInt32(256);
                _chapChallenge = RandomNumberGenerator.GetBytes(16);
                reply.Add("CHAP_A=5");
                reply.Add($"CHAP_I={_chapId}");
                reply.Add("CHAP_C=0x" + Convert.ToHexString(_chapChallenge));
                _chapState = 2;
            }
            else if (_chapState == 2)
            {
                if (!kv.TryGetValue("CHAP_R", out var resp) || !CheckChap(resp))
                    return LoginFail(req, 2, 1, "wrong password");
                // Mutual CHAP: prove we know the secret too, if asked.
                if (kv.TryGetValue("CHAP_I", out var ci) && kv.TryGetValue("CHAP_C", out var cc) && byte.TryParse(ci, out byte id))
                {
                    reply.Add("CHAP_N=driveshare");
                    reply.Add("CHAP_R=0x" + Convert.ToHexString(ChapResponse(id, DecodeBinary(cc))));
                }
                _authed = true;
                _chapState = 3;
            }
            canTransit = _authed;
        }
        else if (csg == 1)
        {
            if (_cfg.Password != null && !_authed) return LoginFail(req, 2, 1, "a password is required");
            _authed = true;
            Negotiate(kv, reply);
            canTransit = true;
        }
        else return LoginFail(req, 2, 0, "bad login stage");

        bool doTransit = transit && canTransit;
        bool finalStage = doTransit && nsg == 3;

        if (finalStage && !_discovery && !Attach(req)) return false;

        var hdr = new byte[48];
        hdr[0] = 0x23;
        hdr[1] = (byte)((doTransit ? 0x80 : 0) | csg << 2 | (doTransit ? nsg : 0));
        Array.Copy(req, 8, hdr, 8, 6);
        if (finalStage) { hdr[14] = 0; hdr[15] = 1; }
        Array.Copy(req, 16, hdr, 16, 4);
        Send(hdr, PackKeys(reply), true);

        if (finalStage)
        {
            _fullFeature = true;
            if (!_discovery)
            {
                _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "iscsi-worker" };
                _worker.Start();
                Log.Info($"{_initiator} ({_peer}) connected to {_drive!.Id.ToUpperInvariant()}");
            }
        }
        return true;
    }

    bool Attach(byte[] req)
    {
        if (!_drive!.TryAttachIscsi(this, _initiator!, out object? previous, out string error))
            return LoginFail(req, 3, 1, $"{_drive.Id.ToUpperInvariant()} is busy: {error}");
        if (previous is IscsiConnection old) { old.Close(); old.WaitClosed(5000); }
        try { _backend = _drive.OpenBackend(); }
        catch (Exception ex)
        {
            _drive.DetachIscsi(this);
            var d = _drive; _drive = null;
            return LoginFail(req, 3, 1, $"cannot open {d.Id.ToUpperInvariant()}: {ex.Message}");
        }
        return true;
    }

    static byte[] DecodeBinary(string v) =>
        v.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.FromHexString(v[2..]) :
        v.StartsWith("0b", StringComparison.OrdinalIgnoreCase) ? Convert.FromBase64String(v[2..]) : [];

    byte[] ChapResponse(byte id, byte[] challenge)
    {
        byte[] secret = Encoding.UTF8.GetBytes(_cfg.Password!);
        var input = new byte[1 + secret.Length + challenge.Length];
        input[0] = id;
        secret.CopyTo(input, 1);
        challenge.CopyTo(input, 1 + secret.Length);
        return MD5.HashData(input);
    }

    bool CheckChap(string response)
    {
        try { return CryptographicOperations.FixedTimeEquals(DecodeBinary(response), ChapResponse(_chapId, _chapChallenge)); }
        catch { return false; }
    }

    void Negotiate(Dictionary<string, string> kv, List<string> reply)
    {
        static int Num(string v, int fallback) => int.TryParse(v, out int n) ? n : fallback;
        foreach (var (k, v) in kv)
        {
            switch (k)
            {
                case "HeaderDigest" or "DataDigest": reply.Add($"{k}=None"); break;
                case "MaxRecvDataSegmentLength":
                    _maxSend = Math.Clamp(Num(v, 8192), 512, 1 << 20);
                    reply.Add($"MaxRecvDataSegmentLength={OurMaxRecv}");
                    break;
                case "MaxBurstLength":
                    _maxBurst = Math.Clamp(Num(v, 262144), 512, 1 << 20);
                    reply.Add($"MaxBurstLength={_maxBurst}");
                    break;
                case "FirstBurstLength": reply.Add($"FirstBurstLength={Math.Clamp(Num(v, 65536), 512, OurMaxRecv)}"); break;
                case "InitialR2T": reply.Add("InitialR2T=Yes"); break;
                case "ImmediateData": reply.Add($"ImmediateData={(v == "Yes" ? "Yes" : "No")}"); break;
                case "MaxConnections": reply.Add("MaxConnections=1"); break;
                case "DefaultTime2Wait": reply.Add($"DefaultTime2Wait={Num(v, 2)}"); break;
                case "DefaultTime2Retain": reply.Add("DefaultTime2Retain=0"); break;
                case "MaxOutstandingR2T": reply.Add("MaxOutstandingR2T=1"); break;
                case "DataPDUInOrder" or "DataSequenceInOrder": reply.Add($"{k}=Yes"); break;
                case "ErrorRecoveryLevel": reply.Add("ErrorRecoveryLevel=0"); break;
                case "IFMarker" or "OFMarker": reply.Add($"{k}=No"); break;
                case "IFMarkInt" or "OFMarkInt": reply.Add($"{k}=Reject"); break;
                case "InitiatorName" or "InitiatorAlias" or "TargetName" or "SessionType" or "AuthMethod": break;
                default: reply.Add($"{k}=NotUnderstood"); break;
            }
        }
    }

    // ---------------------------------------------------------------- full feature phase

    void NopOut(byte[] req, byte[] data)
    {
        if (U32(req, 16) == 0xFFFFFFFF) return; // answer to a ping of ours; nothing to do
        var hdr = new byte[48];
        hdr[0] = 0x20; hdr[1] = 0x80;
        Array.Copy(req, 8, hdr, 8, 8);
        Array.Copy(req, 16, hdr, 16, 4);
        Put32(hdr, 20, 0xFFFFFFFF);
        Send(hdr, data, true);
    }

    void Text(byte[] req, byte[] data)
    {
        var kv = ParseKeys(data);
        var reply = new List<string>();
        if (kv.ContainsKey("SendTargets"))
        {
            var local = (IPEndPoint)_tcp.Client.LocalEndPoint!;
            var addr = local.Address.IsIPv4MappedToIPv6 ? local.Address.MapToIPv4() : local.Address;
            string host = addr.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{addr}]" : addr.ToString();
            foreach (var d in _reg.Drives)
            {
                if (!_discovery && d != _drive) continue;
                reply.Add($"TargetName={d.Iqn}");
                reply.Add($"TargetAddress={host}:{local.Port},1");
            }
        }
        var hdr = new byte[48];
        hdr[0] = 0x24; hdr[1] = 0x80;
        Array.Copy(req, 16, hdr, 16, 4);
        Put32(hdr, 20, 0xFFFFFFFF);
        Send(hdr, PackKeys(reply), true);
    }

    void Logout(byte[] req)
    {
        var hdr = new byte[48];
        hdr[0] = 0x26; hdr[1] = 0x80;
        Array.Copy(req, 16, hdr, 16, 4);
        Send(hdr, default, true);
    }

    void Reject(byte[] req)
    {
        var hdr = new byte[48];
        hdr[0] = 0x3F; hdr[1] = 0x80; hdr[2] = 0x05; // command not supported
        Put32(hdr, 16, 0xFFFFFFFF);
        Send(hdr, req, true);
    }

    void TaskManagement(byte[] req)
    {
        int function = req[1] & 0x7F;
        byte response = 0; // function complete
        if (function == 1)
        {
            if (_tasks.TryGetValue(U32(req, 20), out var t)) t.Aborted = true;
            else response = 1; // task does not exist
        }
        else if (function is 2 or 4 or 5 or 6 or 7)
        {
            foreach (var t in _tasks.Values) t.Aborted = true;
        }
        else if (function != 3) response = 5; // not supported
        var hdr = new byte[48];
        hdr[0] = 0x22; hdr[1] = 0x80; hdr[2] = response;
        Array.Copy(req, 16, hdr, 16, 4);
        Send(hdr, default, true);
    }

    void ScsiCommand(byte[] req, byte[] data)
    {
        var t = new ScsiTask
        {
            Itt = U32(req, 16),
            Edtl = U32(req, 20),
            Read = (req[1] & 0x40) != 0,
            Write = (req[1] & 0x20) != 0,
            Lun = (req[8] & 0xC0) == 0x40 ? (req[8] & 0x3F) << 8 | req[9] : req[9],
        };
        Array.Copy(req, 32, t.Cdb, 0, 16);
        Array.Copy(req, 8, t.LunBytes, 0, 8);
        _tasks[t.Itt] = t;

        if (t.Edtl > MaxTransfer || (t.Read && t.Write))
        {
            Respond(t, ScsiResult.InvalidField);
            return;
        }
        if (t.Write && t.Edtl > 0)
        {
            t.Data = new byte[t.Edtl];
            t.Received = (int)Math.Min((uint)data.Length, t.Edtl);
            Array.Copy(data, t.Data, t.Received);
            if (t.Received < t.Edtl)
            {
                _pendingWrites[t.Itt] = t;
                SendR2T(t);
                return;
            }
        }
        _queue.Add(t);
    }

    void SendR2T(ScsiTask t)
    {
        t.Ttt = _nextTtt++;
        if (_nextTtt == 0xFFFFFFFF) _nextTtt = 1;
        var hdr = new byte[48];
        hdr[0] = 0x31; hdr[1] = 0x80;
        t.LunBytes.CopyTo(hdr, 8);
        Put32(hdr, 16, t.Itt);
        Put32(hdr, 20, t.Ttt);
        Put32(hdr, 36, t.R2TSn++);
        Put32(hdr, 40, (uint)t.Received);
        Put32(hdr, 44, (uint)Math.Min(_maxBurst, (int)t.Edtl - t.Received));
        Send(hdr, default, false);
    }

    void DataOut(byte[] req, byte[] data)
    {
        if (!_pendingWrites.TryGetValue(U32(req, 16), out var t)) return;
        uint offset = U32(req, 40);
        if ((ulong)offset + (ulong)data.Length > t.Edtl) throw new IOException("Data-Out beyond the end of the transfer");
        Array.Copy(data, 0, t.Data, offset, data.Length);
        t.Received = Math.Max(t.Received, (int)offset + data.Length);
        if ((req[1] & 0x80) == 0) return; // more PDUs in this burst
        if (t.Received < t.Edtl) { SendR2T(t); return; }
        _pendingWrites.Remove(t.Itt);
        _queue.Add(t);
    }

    // ---------------------------------------------------------------- command execution

    void WorkerLoop()
    {
        foreach (var t in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (t.Aborted) { _tasks.TryRemove(t.Itt, out _); continue; }
                Execute(t);
            }
            catch (IOException) { Close(); }
            catch (ObjectDisposedException) { Close(); }
            catch (Exception ex)
            {
                Log.Info($"Command 0x{t.Cdb[0]:X2} failed: {ex.Message}");
                try { Respond(t, ScsiResult.Check(0x04, 0x44, 0x00)); } catch { Close(); }
            }
        }
    }

    void Execute(ScsiTask t)
    {
        byte op = t.Cdb[0];
        var dir = t.Write && t.Edtl > 0 ? DataDir.Out : t.Read && t.Edtl > 0 ? DataDir.In : DataDir.None;
        byte[] buf = dir == DataDir.In ? new byte[t.Edtl] : t.Data;
        ScsiResult r;

        if (op == 0xA0) // REPORT LUNS: answered here, the drive only knows about itself
        {
            byte[] luns = new byte[16];
            luns[3] = 8;
            int n = Math.Min(luns.Length, buf.Length);
            Array.Copy(luns, buf, n);
            r = ScsiResult.Good(n);
        }
        else if (t.Lun != 0)
        {
            if (op == 0x12 && buf.Length > 0)
            {
                byte[] inq = new byte[36];
                inq[0] = 0x7F; inq[4] = 31;
                int n = Math.Min(inq.Length, buf.Length);
                Array.Copy(inq, buf, n);
                r = ScsiResult.Good(n);
            }
            else r = ScsiResult.Check(0x05, 0x25, 0x00); // logical unit not supported
        }
        else r = _backend!.Execute(t.Cdb, buf, (int)t.Edtl, dir);

        if (t.Aborted) { _tasks.TryRemove(t.Itt, out _); return; }

        if (r.Status == 0 && dir == DataDir.In && r.DataLength > 0) SendDataIn(t, buf, r.DataLength);
        else Respond(t, r);
    }

    void SendDataIn(ScsiTask t, byte[] buf, int length)
    {
        _tasks.TryRemove(t.Itt, out _);
        uint residual = t.Edtl - (uint)length;
        uint sn = 0;
        for (int offset = 0; offset < length;)
        {
            int n = Math.Min(_maxSend, length - offset);
            bool last = offset + n == length;
            var hdr = new byte[48];
            hdr[0] = 0x25;
            if (last)
            {
                hdr[1] = (byte)(0x80 | 0x01 | (residual > 0 ? 0x02 : 0)); // final, status, underflow
                Put32(hdr, 44, residual);
            }
            t.LunBytes.CopyTo(hdr, 8);
            Put32(hdr, 16, t.Itt);
            Put32(hdr, 20, 0xFFFFFFFF);
            Put32(hdr, 36, sn++);
            Put32(hdr, 40, (uint)offset);
            Send(hdr, buf.AsSpan(offset, n), last);
            offset += n;
        }
    }

    void Respond(ScsiTask t, ScsiResult r)
    {
        _tasks.TryRemove(t.Itt, out _);
        var hdr = new byte[48];
        hdr[0] = 0x21; hdr[1] = 0x80; hdr[3] = r.Status;
        Put32(hdr, 16, t.Itt);
        if (t.Read && t.Edtl > 0)
        {
            hdr[1] |= 0x02; // nothing was returned: full underflow
            Put32(hdr, 44, t.Edtl);
        }
        byte[] data = [];
        if (r.Sense is { Length: > 0 })
        {
            data = new byte[2 + r.Sense.Length];
            data[0] = (byte)(r.Sense.Length >> 8); data[1] = (byte)r.Sense.Length;
            r.Sense.CopyTo(data, 2);
        }
        Send(hdr, data, true);
    }
}
