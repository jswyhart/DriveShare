# Attaches drives shared by DriveShare to this Windows PC. Run in PowerShell as administrator.
#   .\connect-windows.ps1 -Server 192.168.1.20                attach every shared drive
#   .\connect-windows.ps1 -Server 192.168.1.20 -Password ...  when the server has a password
#   .\connect-windows.ps1 -Disconnect                         detach them again
param(
    [string]$Server,
    [int]$Port = 3260,
    [string]$Password,
    [switch]$Disconnect
)
$ErrorActionPreference = 'Stop'
$filter = 'iqn.2026-12.local.driveshare:*'

if ($Disconnect) {
    Get-IscsiTarget | Where-Object { $_.NodeAddress -like $filter -and $_.IsConnected } | ForEach-Object {
        Disconnect-IscsiTarget -NodeAddress $_.NodeAddress -Confirm:$false
        "Detached $($_.NodeAddress)"
    }
    return
}

if (-not $Server) { throw 'Give the address of the PC running DriveShare, e.g. -Server 192.168.1.20' }

# The Windows iSCSI initiator is built in but its service is off by default.
if ((Get-Service MSiSCSI).Status -ne 'Running') { Start-Service MSiSCSI }

New-IscsiTargetPortal -TargetPortalAddress $Server -TargetPortalPortNumber $Port | Out-Null
$targets = Get-IscsiTarget | Where-Object { $_.NodeAddress -like $filter -and -not $_.IsConnected }
if (-not $targets) { 'No new DriveShare drives found on that server.'; return }

foreach ($t in $targets) {
    if ($Password) {
        Connect-IscsiTarget -NodeAddress $t.NodeAddress -TargetPortalAddress $Server -TargetPortalPortNumber $Port `
            -AuthenticationType ONEWAYCHAP -ChapUsername driveshare -ChapSecret $Password | Out-Null
    } else {
        Connect-IscsiTarget -NodeAddress $t.NodeAddress -TargetPortalAddress $Server -TargetPortalPortNumber $Port | Out-Null
    }
    "Attached $($t.NodeAddress)"
}
'The drives now appear in File Explorer like local drives.'
