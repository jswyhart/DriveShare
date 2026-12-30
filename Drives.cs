using System.Text.RegularExpressions;

namespace DriveShare;

sealed class Config
{
    public int WebPort = 8080, IscsiPort = 3260;
    public string? Password;
    public bool ReadOnly, NoWeb, NoIscsi, SelfTest, LocalOnly;
    public HashSet<string>? DriveFilter;
    public List<string> Images = new();
    public string TempDir = Path.Combine(Path.GetTempPath(), "DriveShare");

    public const string Usage = """
        DriveShare - share CD/DVD/Blu-ray and floppy drives over the network

        Usage: DriveShare [options]
          --password <text>   Require this password (web page and iSCSI CHAP). 12-16 characters.
          --read-only         Refuse burning, erasing and floppy writes.
          --drives F,G,A      Share only these drive letters (default: every optical and floppy drive).
          --image <file>      Also share a disk/floppy image file as a removable disk. Repeatable.
          --web-port <n>      Web page port (default 8080).
          --iscsi-port <n>    iSCSI port (default 3260).
          --no-web            Do not start the web page.
          --no-iscsi          Do not start the iSCSI target.
          --temp <folder>     Where uploaded disc images are held before burning.
          --local-only        Listen on this PC only (127.0.0.1), for trying things out.
          --selftest          Run a loopback test of the iSCSI target and exit.
        """;

    public static Config? Parse(string[] args)
    {
        var c = new Config();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
            switch (args[i].ToLowerInvariant())
            {
                case "--password": c.Password = Next(); break;
                case "--read-only": c.ReadOnly = true; break;
                case "--drives": c.DriveFilter = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s[..1].ToUpperInvariant()).ToHashSet(); break;
                case "--image": c.Images.Add(Path.GetFullPath(Next())); break;
                case "--web-port": c.WebPort = int.Parse(Next()); break;
                case "--iscsi-port": c.IscsiPort = int.Parse(Next()); break;
                case "--no-web": c.NoWeb = true; break;
                case "--no-iscsi": c.NoIscsi = true; break;
                case "--temp": c.TempDir = Path.GetFullPath(Next()); break;
                case "--selftest": c.SelfTest = true; break;
                case "--local-only": c.LocalOnly = true; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return null;
                default: throw new ArgumentException($"Unknown option {args[i]}");
            }
        }
        if (c.Password != null && !c.NoIscsi && c.Password.Length is < 12 or > 16)
            throw new ArgumentException("The password must be 12 to 16 characters (a requirement of the Windows iSCSI initiator).");
        return c;
    }
}

enum DriveKind { Optical, Floppy, Image }

/// <summary>Progress of a burn or floppy write started from the web page.</summary>
sealed class JobStatus
{
    public string Kind { get; init; } = "";
    public string Phase { get; set; } = "";
    public double Percent { get; set; }
    public bool Done { get; set; }
    public bool Failed { get; set; }
    public string? Message { get; set; }
}

sealed class SharedDrive
{
    readonly object _gate = new();
    readonly Config _cfg;
    object? _iscsiOwner;
    int _readers;

    public string Id { get; }
    public DriveKind Kind { get; }
    public string? Letter { get; }
    public string? ImagePath { get; }
    public string Iqn { get; }
    public string Model { get; }
    public string? IscsiInitiator { get; private set; }
    public JobStatus? Job { get; private set; }

    public string DevicePath => @"\\.\" + Letter + ":";
    public string Root => Letter + @":\";

    public SharedDrive(Config cfg, string id, DriveKind kind, string? letter, string? imagePath)
    {
        _cfg = cfg; Id = id; Kind = kind; Letter = letter; ImagePath = imagePath;
        string host = Regex.Replace(Environment.MachineName.ToLowerInvariant(), "[^a-z0-9-]", "-");
        Iqn = $"iqn.2026-12.local.driveshare:{host}.{id}";
        Model = kind == DriveKind.Image ? Path.GetFileName(imagePath!) : Native.DeviceModel(DevicePath);
        if (Model.Length == 0) Model = kind == DriveKind.Floppy ? "Floppy drive" : "Optical drive";
    }

    public IScsiBackend OpenBackend()
    {
        switch (Kind)
        {
            case DriveKind.Optical:
            {
                var b = new PassThroughBackend(DevicePath, _cfg.ReadOnly, lockVolume: !_cfg.ReadOnly);
                if (!_cfg.ReadOnly && !b.VolumeLocked)
                    Log.Info($"{Letter}: could not be locked (files on it are open on this PC). Burning from the remote PC may fail until they are closed.");
                return b;
            }
            case DriveKind.Floppy:
            {
                uint access = Native.GENERIC_READ | (_cfg.ReadOnly ? 0 : Native.GENERIC_WRITE);
                return new BlockBackend(Native.OpenDevice(DevicePath, access), true, _cfg.ReadOnly, "Floppy " + Letter, "FD" + Letter);
            }
            default:
            {
                var h = File.OpenHandle(ImagePath!, FileMode.Open, _cfg.ReadOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read);
                return new BlockBackend(h, false, _cfg.ReadOnly, "Disk image", Id.ToUpperInvariant());
            }
        }
    }

    bool JobRunning => Job is { Done: false };

    /// <summary>Claims the drive for a remote iSCSI client. Returns the previous owner if the same client is reconnecting.</summary>
    public bool TryAttachIscsi(object owner, string initiator, out object? previous, out string error)
    {
        lock (_gate)
        {
            previous = null; error = "";
            if (JobRunning) { error = "a burn or write job is running"; return false; }
            if (_iscsiOwner != null)
            {
                if (IscsiInitiator != initiator) { error = $"already in use by {IscsiInitiator}"; return false; }
                previous = _iscsiOwner;
            }
            _iscsiOwner = owner; IscsiInitiator = initiator;
            return true;
        }
    }

    public void DetachIscsi(object owner)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_iscsiOwner, owner)) return;
            _iscsiOwner = null; IscsiInitiator = null;
        }
    }

    public bool TryBeginJob(string kind, out JobStatus job, out string error)
    {
        lock (_gate)
        {
            job = new JobStatus { Kind = kind, Phase = "Starting" }; error = "";
            if (_iscsiOwner != null) { error = $"The drive is attached to a remote computer ({IscsiInitiator})."; return false; }
            if (JobRunning) { error = "Another job is already running on this drive."; return false; }
            if (_readers > 0) { error = "The drive is being read by a download. Try again when it finishes."; return false; }
            Job = job;
            return true;
        }
    }

    public bool TryBeginRead(out string error)
    {
        lock (_gate)
        {
            error = "";
            if (_iscsiOwner != null) { error = $"The drive is attached to a remote computer ({IscsiInitiator})."; return false; }
            if (JobRunning) { error = "A burn or write job is running on this drive."; return false; }
            _readers++;
            return true;
        }
    }

    public void EndRead() { lock (_gate) _readers--; }

    public object Describe()
    {
        bool ready = false; string? label = null, format = null; long size = 0;
        string? owner = IscsiInitiator;
        try
        {
            if (Kind == DriveKind.Image) { ready = File.Exists(ImagePath); size = ready ? new FileInfo(ImagePath!).Length : 0; }
            else if (owner == null && !JobRunning)
            {
                var di = new DriveInfo(Letter!);
                if (di.IsReady) { ready = true; label = di.VolumeLabel; format = di.DriveFormat; size = di.TotalSize; }
            }
        }
        catch { }
        return new { id = Id, letter = Letter, kind = Kind.ToString().ToLowerInvariant(), model = Model, iqn = Iqn, ready, label, format, size, iscsiOwner = owner, job = Job };
    }
}

sealed class DriveRegistry
{
    public List<SharedDrive> Drives { get; } = new();

    public SharedDrive? Find(string? id) => Drives.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
    public SharedDrive? FindByIqn(string iqn) => Drives.FirstOrDefault(d => string.Equals(d.Iqn, iqn, StringComparison.OrdinalIgnoreCase));

    public static DriveRegistry Discover(Config cfg)
    {
        var reg = new DriveRegistry();
        foreach (var di in DriveInfo.GetDrives())
        {
            string letter = di.Name[..1].ToUpperInvariant();
            if (cfg.DriveFilter != null && !cfg.DriveFilter.Contains(letter)) continue;
            if (di.DriveType == DriveType.CDRom)
                reg.Drives.Add(new SharedDrive(cfg, letter.ToLowerInvariant(), DriveKind.Optical, letter, null));
            else if (di.DriveType == DriveType.Removable && Native.DosTarget(letter).Contains("Floppy", StringComparison.OrdinalIgnoreCase))
                reg.Drives.Add(new SharedDrive(cfg, letter.ToLowerInvariant(), DriveKind.Floppy, letter, null));
        }
        int n = 1;
        foreach (string img in cfg.Images)
        {
            if (!File.Exists(img)) throw new FileNotFoundException("Image file not found", img);
            reg.Drives.Add(new SharedDrive(cfg, "image" + n++, DriveKind.Image, null, img));
        }
        return reg;
    }
}
