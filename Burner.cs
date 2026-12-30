using System.Runtime.InteropServices;

namespace DriveShare;

/// <summary>
/// Burns an ISO image that was uploaded through the web page, using Windows' own disc
/// burning engine (IMAPI2). This is how computers without an iSCSI initiator (macOS) can burn.
/// </summary>
static class Burner
{
    static dynamic Create(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId) ?? throw new InvalidOperationException($"{progId} is not available on this PC"))!;

    public static void Burn(SharedDrive drive, string isoPath, bool eraseFirst, JobStatus job)
    {
        job.Phase = "Preparing drive"; job.Percent = 0;
        dynamic master = Create("IMAPI2.MsftDiscMaster2");
        dynamic? recorder = null;
        int count = master.Count;
        for (int i = 0; i < count && recorder == null; i++)
        {
            dynamic r = Create("IMAPI2.MsftDiscRecorder2");
            r.InitializeDiscRecorder((string)master[i]);
            foreach (object path in (object[])r.VolumePathNames)
                if (((string)path).StartsWith(drive.Letter!, StringComparison.OrdinalIgnoreCase)) { recorder = r; break; }
        }
        if (recorder == null) throw new InvalidOperationException("This drive cannot burn discs.");

        if (eraseFirst)
        {
            job.Phase = "Erasing disc";
            dynamic erase = Create("IMAPI2.MsftDiscFormat2Erase");
            erase.Recorder = recorder;
            erase.ClientName = "DriveShare";
            erase.FullErase = false;
            erase.EraseMedia();
        }

        dynamic format = Create("IMAPI2.MsftDiscFormat2Data");
        format.Recorder = recorder;
        format.ClientName = "DriveShare";
        if (!(bool)format.IsCurrentMediaSupported(recorder)) throw new InvalidOperationException("There is no writable disc in the drive.");
        if (!(bool)format.MediaHeuristicallyBlank) throw new InvalidOperationException("The disc is not blank. For a rewritable disc, tick \"Erase first\".");
        long needed = (new FileInfo(isoPath).Length + 2047) / 2048;
        long free = (int)format.FreeSectorsOnMedia;
        if (needed > free) throw new InvalidOperationException($"The image needs {needed * 2048 / 1048576} MB but the disc holds {free * 2048 / 1048576} MB.");
        format.ForceMediaToBeClosed = true;

        // Progress callbacks are optional: burning still works if they cannot be attached.
        Delegate handler = new Action<object, object>((_, args) =>
        {
            try
            {
                dynamic a = args;
                long start = (int)a.StartLba, done = (int)a.LastWrittenLba, total = (int)a.SectorCount;
                if (total > 0) job.Percent = Math.Clamp(100.0 * (done - start) / total, 0, 100);
            }
            catch { }
        });
        var eventsIid = new Guid("2735413C-7F64-5B0F-8F00-5D77AFBE261E"); // DDiscFormat2DataEvents
        bool hooked = false;
        try { ComEventsHelper.Combine((object)format, eventsIid, 0x200, handler); hooked = true; } catch { }

        const uint STGM_READ = 0, STGM_SHARE_DENY_WRITE = 0x20;
        int hr = Native.SHCreateStreamOnFileEx(isoPath, STGM_READ | STGM_SHARE_DENY_WRITE, 0, false, IntPtr.Zero, out object stream);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            job.Phase = "Burning";
            format.Write(stream);
        }
        finally
        {
            if (hooked) try { ComEventsHelper.Remove((object)format, eventsIid, 0x200, handler); } catch { }
            Marshal.ReleaseComObject(stream);
        }
        job.Percent = 100;
        try { recorder.EjectMedia(); } catch { }
    }
}
