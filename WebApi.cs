using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace DriveShare;

/// <summary>The web page: browse discs, download files or whole images, burn an uploaded ISO, write floppy images.</summary>
static class WebApi
{
    public static WebApplication Build(Config cfg, DriveRegistry reg)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o =>
        {
            if (cfg.LocalOnly) o.ListenLocalhost(cfg.WebPort); else o.ListenAnyIP(cfg.WebPort);
            o.Limits.MaxRequestBodySize = null;       // disc images are large
            o.Limits.MinRequestBodyDataRate = null;
            o.Limits.MinResponseDataRate = null;
        });
        var app = builder.Build();

        string html;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!)
        using (var r = new StreamReader(s)) html = r.ReadToEnd();

        byte[]? secret = cfg.Password == null ? null : Encoding.UTF8.GetBytes(cfg.Password);
        app.Use(async (ctx, next) =>
        {
            if (secret != null && !Authorized(ctx, secret))
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"DriveShare\", charset=\"UTF-8\"";
                return;
            }
            // Anything that changes a disc must come from our own page, not from a form on another site.
            if (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Headers["X-DriveShare"] != "1")
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            await next();
        });

        app.MapGet("/", () => Results.Content(html, "text/html; charset=utf-8"));

        app.MapGet("/api/drives", () => Results.Json(new
        {
            host = Environment.MachineName,
            addresses = LocalAddresses(),
            iscsi = !cfg.NoIscsi,
            iscsiPort = cfg.IscsiPort,
            readOnly = cfg.ReadOnly,
            passwordSet = cfg.Password != null,
            drives = reg.Drives.Select(d => d.Describe()),
        }));

        app.MapGet("/api/browse", (string drive, string? path) =>
        {
            if (!TryResolve(reg, drive, path, out var d, out string full, out var error)) return error!;
            if (!d.TryBeginRead(out string busy)) return Results.Json(new { error = busy }, statusCode: 409);
            try
            {
                var dir = new DirectoryInfo(full);
                if (!dir.Exists) return Results.Json(new { error = "Folder not found (is a disc inserted?)." }, statusCode: 404);
                var entries = dir.EnumerateFileSystemInfos()
                    .OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => new { name = e.Name, dir = e is DirectoryInfo, size = (e as FileInfo)?.Length ?? 0, modified = e.LastWriteTimeUtc });
                return Results.Json(new { path = "/" + (full.Length > d.Root.Length ? full[d.Root.Length..].Replace('\\', '/').TrimEnd('/') : ""),entries = entries.ToList() });
            }
            catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 500); }
            finally { d.EndRead(); }
        });

        app.MapGet("/api/file", async (HttpContext ctx, string drive, string path) =>
        {
            if (!TryResolve(reg, drive, path, out var d, out string full, out var error)) { await error!.ExecuteAsync(ctx); return; }
            if (!File.Exists(full)) { ctx.Response.StatusCode = 404; return; }
            if (!d.TryBeginRead(out string busy)) { await Results.Json(new { error = busy }, statusCode: 409).ExecuteAsync(ctx); return; }
            try { await Results.File(full, "application/octet-stream", Path.GetFileName(full), enableRangeProcessing: true).ExecuteAsync(ctx); }
            finally { d.EndRead(); }
        });

        app.MapGet("/api/image", async (HttpContext ctx, string drive) =>
        {
            var d = reg.Find(drive);
            if (d == null) { ctx.Response.StatusCode = 404; return; }
            if (d.Kind == DriveKind.Image)
            {
                await Results.File(d.ImagePath!, "application/octet-stream", Path.GetFileName(d.ImagePath), enableRangeProcessing: true).ExecuteAsync(ctx);
                return;
            }
            if (!d.TryBeginRead(out string busy)) { await Results.Json(new { error = busy }, statusCode: 409).ExecuteAsync(ctx); return; }
            try { await StreamRawImage(ctx, d); }
            finally { d.EndRead(); }
        });

        app.MapPost("/api/eject", (string drive) =>
        {
            var d = reg.Find(drive);
            if (d == null || d.Kind == DriveKind.Image) return Results.NotFound();
            if (!d.TryBeginRead(out string busy)) return Results.Json(new { error = busy }, statusCode: 409);
            try
            {
                using var h = Native.OpenDevice(d.DevicePath, Native.GENERIC_READ);
                return Native.Ioctl(h, Native.IOCTL_STORAGE_EJECT_MEDIA) ? Results.Ok() : Results.Json(new { error = "The drive refused to eject." }, statusCode: 500);
            }
            catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 500); }
            finally { d.EndRead(); }
        });

        app.MapPost("/api/burn", async (HttpContext ctx, string drive, bool? erase) =>
        {
            var d = reg.Find(drive);
            if (d == null || d.Kind != DriveKind.Optical) return Results.NotFound();
            if (cfg.ReadOnly) return Results.Json(new { error = "This server is sharing drives read-only." }, statusCode: 403);
            long? length = ctx.Request.ContentLength;
            if (length is null or <= 0) return Results.Json(new { error = "No image was uploaded." }, statusCode: 411);
            if (length % 2048 != 0) return Results.Json(new { error = "That file is not a disc image (its size is not a multiple of 2048 bytes)." }, statusCode: 400);

            Directory.CreateDirectory(cfg.TempDir);
            long freeSpace = new DriveInfo(Path.GetPathRoot(cfg.TempDir)!).AvailableFreeSpace;
            if (freeSpace < length + (1L << 30))
                return Results.Json(new { error = $"Not enough free space on the server to hold the image ({length / 1048576} MB needed in {cfg.TempDir})." }, statusCode: 507);
            if (!d.TryBeginJob("burn", out var job, out string busy)) return Results.Json(new { error = busy }, statusCode: 409);

            string temp = Path.Combine(cfg.TempDir, Guid.NewGuid().ToString("N") + ".iso");
            try
            {
                job.Phase = "Receiving image";
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, true))
                {
                    byte[] buf = new byte[1 << 20];
                    long got = 0; int n;
                    while ((n = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
                    {
                        await file.WriteAsync(buf.AsMemory(0, n));
                        got += n;
                        job.Percent = 100.0 * got / length.Value;
                    }
                    if (got != length) throw new IOException("The upload was cut short.");
                }
            }
            catch (Exception ex)
            {
                job.Failed = true; job.Message = "Upload failed: " + ex.Message; job.Done = true;
                try { File.Delete(temp); } catch { }
                return Results.Json(new { error = job.Message }, statusCode: 400);
            }

            Log.Info($"Burning uploaded image ({length / 1048576} MB) to {d.Letter}:");
            new Thread(() =>
            {
                try
                {
                    Burner.Burn(d, temp, erase == true, job);
                    job.Phase = "Finished"; job.Message = "The disc was burned successfully.";
                    Log.Info($"Burn to {d.Letter}: finished");
                }
                catch (Exception ex)
                {
                    job.Failed = true; job.Phase = "Failed"; job.Message = ex.Message;
                    Log.Info($"Burn to {d.Letter}: failed: {ex.Message}");
                }
                finally
                {
                    job.Done = true;
                    try { File.Delete(temp); } catch { }
                }
            }) { IsBackground = false, Name = "burn" }.Start();
            return Results.Accepted();
        });

        app.MapPost("/api/writeimage", async (HttpContext ctx, string drive) =>
        {
            var d = reg.Find(drive);
            if (d == null || d.Kind != DriveKind.Floppy) return Results.NotFound();
            if (cfg.ReadOnly) return Results.Json(new { error = "This server is sharing drives read-only." }, statusCode: 403);
            long? length = ctx.Request.ContentLength;
            if (length is null or <= 0 or > 4 << 20 || length % 512 != 0)
                return Results.Json(new { error = "That is not a floppy image (expected a whole number of 512-byte sectors, at most 4 MB)." }, statusCode: 400);
            var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            if (ms.Length != length) return Results.Json(new { error = "The upload was cut short." }, statusCode: 400);
            if (!d.TryBeginJob("write", out var job, out string busy)) return Results.Json(new { error = busy }, statusCode: 409);
            try
            {
                job.Phase = "Writing floppy";
                using var h = Native.OpenDevice(d.DevicePath, Native.GENERIC_READ | Native.GENERIC_WRITE);
                long capacity = Native.GetLength(h);
                if (ms.Length > capacity) throw new InvalidOperationException($"The image is {ms.Length} bytes but the disk holds {capacity}.");
                if (!Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME)) throw new InvalidOperationException("The floppy is in use on the server; close anything using it and try again.");
                Native.Ioctl(h, Native.FSCTL_DISMOUNT_VOLUME);
                byte[] image = ms.GetBuffer();
                const int Chunk = 18 * 512;
                for (int off = 0; off < ms.Length; off += Chunk)
                {
                    RandomAccess.Write(h, image.AsSpan(off, (int)Math.Min(Chunk, ms.Length - off)), off);
                    job.Percent = 100.0 * off / ms.Length;
                }
                job.Percent = 100; job.Phase = "Finished"; job.Message = "The floppy was written successfully.";
                return Results.Ok();
            }
            catch (Exception ex)
            {
                job.Failed = true; job.Phase = "Failed"; job.Message = ex.Message;
                return Results.Json(new { error = ex.Message }, statusCode: 500);
            }
            finally { job.Done = true; }
        });

        return app;
    }

    static bool Authorized(HttpContext ctx, byte[] secret)
    {
        string? header = ctx.Request.Headers.Authorization;
        if (header == null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            byte[] raw = Convert.FromBase64String(header[6..].Trim());
            int colon = Array.IndexOf(raw, (byte)':');
            return colon >= 0 && CryptographicOperations.FixedTimeEquals(raw.AsSpan(colon + 1), secret);
        }
        catch (FormatException) { return false; }
    }

    static List<string> LocalAddresses()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString()).ToList();
        }
        catch { return new(); }
    }

    /// <summary>Maps a path from the browser onto the shared drive, refusing anything that escapes it.</summary>
    static bool TryResolve(DriveRegistry reg, string drive, string? path, out SharedDrive d, out string full, out IResult? error)
    {
        full = ""; error = null;
        d = reg.Find(drive)!;
        if (d == null || d.Kind == DriveKind.Image) { error = Results.NotFound(); return false; }
        string rel = (path ?? "").Replace('/', '\\').TrimStart('\\');
        if (rel.Contains(':')) { error = Results.BadRequest(); return false; }
        full = Path.GetFullPath(Path.Combine(d.Root, rel));
        if (!full.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase)) { error = Results.BadRequest(); return false; }
        return true;
    }

    /// <summary>Streams every sector of the media as an .iso / .img download. Supports resuming (Range).</summary>
    static async Task StreamRawImage(HttpContext ctx, SharedDrive d)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle h;
        long size;
        string name = d.Kind == DriveKind.Floppy ? "floppy" : "disc";
        try
        {
            h = Native.OpenDevice(d.DevicePath, Native.GENERIC_READ);
            size = Native.GetLength(h);
            try { string label = new DriveInfo(d.Letter!).VolumeLabel; if (label.Length > 0) name = label; } catch { }
        }
        catch (Exception)
        {
            await Results.Json(new { error = "No readable disc in the drive." }, statusCode: 404).ExecuteAsync(ctx);
            return;
        }
        using (h)
        {
            long start = 0, end = size;
            var range = ctx.Request.GetTypedHeaders().Range;
            if (range is { Unit.Value: "bytes", Ranges.Count: 1 })
            {
                var r = range.Ranges.First();
                if (r.From is long from && from < size)
                {
                    start = from;
                    if (r.To is long to) end = Math.Min(size, to + 1);
                    ctx.Response.StatusCode = 206;
                    ctx.Response.Headers.ContentRange = $"bytes {start}-{end - 1}/{size}";
                }
            }
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength = end - start;
            ctx.Response.Headers.AcceptRanges = "bytes";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{name.Replace('"', '_')}{(d.Kind == DriveKind.Floppy ? ".img" : ".iso")}\"";

            // Raw device reads must start and end on sector boundaries.
            const int Align = 4096;
            byte[] buf = new byte[1 << 20];
            long pos = start / Align * Align;
            while (pos < end)
            {
                int want = (int)Math.Min(buf.Length, size - pos);
                int got = await RandomAccess.ReadAsync(h, buf.AsMemory(0, want), pos, ctx.RequestAborted);
                if (got <= 0) throw new IOException($"Read error at byte {pos}");
                long from = Math.Max(pos, start), to = Math.Min(pos + got, end);
                if (to > from) await ctx.Response.Body.WriteAsync(buf.AsMemory((int)(from - pos), (int)(to - from)), ctx.RequestAborted);
                pos += got;
            }
        }
    }
}
