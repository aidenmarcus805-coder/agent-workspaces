# SPDX-License-Identifier: MPL-2.0
param(
    [ValidateSet('status','start','stop')] [string]$Action,
    [Parameter(Mandatory)] [guid]$Instance,
    [Parameter(Mandatory)] [string]$Template
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Import-Module Hyper-V
$hostInfo = Get-VMHost
$name = "AgentWorkspaces-$Instance"
$root = Join-Path $hostInfo.VirtualHardDiskPath $name
$disk = Join-Path $root 'guest.vhdx'
$machine = Get-VM | Where-Object Name -eq $name
if ($machine) {
    $drives = @(Get-VMHardDiskDrive -VM $machine)
    if ($drives.Count -ne 1 -or $drives[0].Path -ne $disk) { throw 'VM storage identity changed.' }
}
if ($Action -eq 'start') {
    if (!$machine) {
        $parent = Get-VHD -Path $Template
        if ($parent.Attached -or $parent.VhdFormat -ne 'VHDX') { throw 'Provide an offline VHDX template.' }
        New-Item -ItemType Directory -Path $root -Force | Out-Null
        if (!(Test-Path -LiteralPath $disk)) {
            New-VHD -Path $disk -ParentPath $parent.Path -Differencing | Out-Null
        }
        if ((Get-VHD -Path $disk).ParentPath -ne $parent.Path) { throw 'Unexpected VM parent disk.' }
        $machine = New-VM -Name $name -Generation 2 -MemoryStartupBytes 4GB -VHDPath $disk
    }
    if ($machine.State -eq 'Off') {
        Set-VM -VM $machine -ProcessorCount 2 -AutomaticStartAction Nothing -AutomaticCheckpointsEnabled $false
    }
    if ($machine.State -in 'Off','Saved') { Start-VM -VM $machine | Out-Null }
}
if ($Action -eq 'stop' -and $machine -and $machine.State -eq 'Running') {
    Save-VM -VM $machine | Out-Null
}
if (!$machine) { @{state='uncreated'} | ConvertTo-Json -Compress }
else {
    $current = Get-VM -Id $machine.Id
    @{state=$current.State.ToString(); name=$name; id=$current.Id.ToString()} | ConvertTo-Json -Compress
}
