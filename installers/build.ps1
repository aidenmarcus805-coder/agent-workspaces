# SPDX-License-Identifier: MPL-2.0
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$build = Join-Path $root 'build'
New-Item -ItemType Directory -Force $build | Out-Null
$output = Join-Path $build 'WorkspaceSwitcher.exe'
$source = (Get-ChildItem (Join-Path $root 'apps\desktop') -Filter *.cs -File).FullName
& $compiler /nologo /target:winexe /platform:x64 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll "/out:$output" $source
if ($LASTEXITCODE -ne 0) { throw "Desktop build failed ($LASTEXITCODE)" }
Write-Output $output
& (Join-Path $PSScriptRoot 'direct.cmd')
if ($LASTEXITCODE -ne 0) { throw 'Direct2D build failed. Install the Visual Studio C++ build tools and Windows SDK.' }

# Running clients can finish on the old executable while new ones use the new build.
$relay = Join-Path $build 'WorkspaceRelay.exe'
$next = Join-Path $build 'WorkspaceRelay.next.exe'
$previous = Join-Path $build ("WorkspaceRelay.{0}.old" -f [guid]::NewGuid())
if (Test-Path -LiteralPath $relay) { Move-Item -LiteralPath $relay -Destination $previous }
try { Move-Item -LiteralPath $next -Destination $relay }
catch {
    if (Test-Path -LiteralPath $previous) { Move-Item -LiteralPath $previous -Destination $relay }
    throw
}
Get-ChildItem -LiteralPath $build -Filter 'WorkspaceRelay.*.old' -File |
    Remove-Item -ErrorAction SilentlyContinue
