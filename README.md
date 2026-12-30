# DriveShare

Shares the CD/DVD/Blu-ray and floppy drives of a Windows PC with other computers on your network, two ways at once:

| | What the other computer gets | Works from |
|---|---|---|
| **Raw drive (iSCSI)** | The whole drive, as if it were plugged in locally. It gets its own drive letter, and reading, ripping, burning, erasing and ejecting all work with the other computer's own software. | Windows, Linux (both have a built-in iSCSI initiator) |
| **Web page** | Browse the disc, download files, download a full `.iso` / `.img` image, upload an `.iso` to burn, upload a floppy image to write, eject. | Anything with a browser, including macOS |

macOS has no built-in iSCSI initiator, so Macs use the web page.

## Install

Run `DriveShare-<version>-x64.msi` on the PC that has the drives. It installs to `C:\Program Files\DriveShare`, adds **DriveShare** and **DriveShare (read-only)** to the Start menu, and needs nothing else (the .NET runtime is built in). Uninstall from Windows Settings > Apps.

The Start menu entries run with no options. To give them some, such as a password, create `C:\ProgramData\DriveShare\options.txt` with one option per line:

```
--password pick-12-to-16-chars
--drives F,G
```

## Run the server

From the Start menu, or from a terminal:

```powershell
& "C:\Program Files\DriveShare\DriveShare.exe" --password "pick-12-to-16-chars"
```

It lists the drives it found and the addresses to use. Windows Firewall will ask once whether to allow it on your network.

| Option | Meaning |
|---|---|
| `--password <text>` | Require a password (12-16 characters) for the web page and for iSCSI (CHAP). **Without it, anyone on your network can read and write your drives.** |
| `--read-only` | Refuse burning, erasing and floppy writes. |
| `--drives F,G,A` | Share only these drive letters. Default: every optical and floppy drive. |
| `--image <file>` | Also share a disk/floppy image file as a removable disk. Repeatable. |
| `--web-port <n>` / `--iscsi-port <n>` | Change the ports (defaults 8080 and 3260). |
| `--no-web` / `--no-iscsi` | Turn one of the two halves off. |
| `--local-only` | Listen on this PC only, for trying things out. |
| `--temp <folder>` | Where an uploaded disc image is held before burning (needs as much free space as the image). |
| `--selftest` | Loopback test of the iSCSI target, including read checks against your real drives. |

## Attach a drive from another computer

Open the web page and press **Attach to a computer** on a drive for copy-paste commands, or use the scripts in `client/`:

```powershell
# Windows, PowerShell as administrator
.\connect-windows.ps1 -Server 192.168.1.20 -Password "..."
.\connect-windows.ps1 -Disconnect
```

```sh
# Linux, needs open-iscsi
sudo ./connect-linux.sh 192.168.1.20 'password'
sudo ./connect-linux.sh --disconnect
```

A drive can be attached to one computer at a time. While attached it is unavailable on the server PC and on the web page, and comes back when the other computer detaches.

## How it works

- `IscsiServer.cs` is a small iSCSI target (RFC 7143). Each drive is its own target with one LUN.
- Optical drives use SCSI pass-through (`Scsi.cs`, `PassThroughBackend`): every command from the remote computer goes to the physical drive unchanged, which is what makes remote burning possible. The firmware-update command (WRITE BUFFER) is always blocked.
- Floppy drives and image files are presented as an emulated removable SCSI disk (`BlockBackend`).
- `WebApi.cs` + `index.html` are the web page; `Burner.cs` burns uploaded images with Windows' own burning engine (IMAPI2).

## Limits

- Discs are shared exactly as they are. Copy-protected video discs stay encrypted; this does not decrypt anything.
- "Download ISO image" works for data discs. Audio CDs have no file system to image this way; attach the drive over iSCSI and rip on the other computer instead.
- iSCSI traffic and the web page are not encrypted. Use it on a network you trust, not across the internet.

## Build

Needs the .NET 10 SDK. To build the installer into `dist\`:

```powershell
.\build-installer.ps1 -Version 1.0.0
```

To build just the app: `dotnet build -c Release`.

Publishing a GitHub release with a tag like `v1.0.1` builds the installer automatically and attaches it to the release (`.github/workflows/release.yml`).
