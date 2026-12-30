using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using DriveShare;

// Started without options (for example from the Start menu): read them from the options file, if there is one.
string optionsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DriveShare", "options.txt");
if (args.Length == 0 && File.Exists(optionsFile))
{
    var fromFile = new List<string>();
    foreach (string raw in File.ReadAllLines(optionsFile))
    {
        string line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#')) continue;
        int space = line.IndexOf(' ');
        if (space < 0) fromFile.Add(line);
        else { fromFile.Add(line[..space]); fromFile.Add(line[(space + 1)..].Trim().Trim('"')); }
    }
    args = fromFile.ToArray();
}

// When the console window belongs to us alone (double-clicked), keep it open so an error can be read.
int Fail(int code, string message)
{
    Console.Error.WriteLine(message);
    try
    {
        if (GetConsoleProcessList(new uint[2], 2) == 1 && !Console.IsInputRedirected)
        {
            Console.Error.WriteLine("\nPress any key to close.");
            Console.ReadKey(true);
        }
    }
    catch { }
    return code;
}

Config? cfg;
try { cfg = Config.Parse(args); }
catch (Exception ex) { return Fail(2, ex.Message + "\n\n" + Config.Usage); }
if (cfg == null) return 0;
if (cfg.SelfTest) return SelfTest.Run(cfg);

DriveRegistry reg;
try { reg = DriveRegistry.Discover(cfg); }
catch (Exception ex) { return Fail(2, ex.Message); }

if (reg.Drives.Count == 0)
    return Fail(1, "No optical or floppy drives were found to share. Use --image <file> to share an image file.");

var addresses = Dns.GetHostAddresses(Dns.GetHostName())
    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
    .Select(a => a.ToString()).ToList();

Console.WriteLine("DriveShare");
Console.WriteLine("----------");
foreach (var d in reg.Drives)
    Console.WriteLine($"  {(d.Letter != null ? d.Letter + ":" : d.Id),-7} {d.Kind,-8} {d.Model}\n          {d.Iqn}");
Console.WriteLine();
Console.WriteLine($"  Mode:     {(cfg.ReadOnly ? "read-only" : "read + write/burn")}");
Console.WriteLine($"  Password: {(cfg.Password != null ? "required" : "NONE - anyone on your network can use these drives (add --password)")}");

if (!cfg.NoIscsi)
{
    try { new IscsiServer(cfg, reg).Start(cfg.LocalOnly); }
    catch (SocketException ex) { return Fail(1, $"Cannot listen on iSCSI port {cfg.IscsiPort}: {ex.Message}"); }
    Console.WriteLine($"  iSCSI:    port {cfg.IscsiPort}   (raw drive for Windows and Linux)");
}

if (cfg.NoWeb)
{
    Console.WriteLine("\nPress Ctrl+C to stop.");
    Thread.Sleep(Timeout.Infinite);
    return 0;
}

var app = WebApi.Build(cfg, reg);
Console.WriteLine("  Web page: " + string.Join("  or  ", (cfg.LocalOnly || addresses.Count == 0 ? new List<string> { "localhost" } : addresses).Select(a => $"http://{a}:{cfg.WebPort}/")));
Console.WriteLine("\nPress Ctrl+C to stop.\n");
try { app.Run(); }
catch (IOException ex) { return Fail(1, $"Cannot start the web page on port {cfg.WebPort}: {ex.Message}"); }
return 0;

[DllImport("kernel32.dll")]
static extern uint GetConsoleProcessList(uint[] list, uint count);
