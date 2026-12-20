# SPDX-License-Identifier: MPL-2.0
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = Join-Path $root 'build\DesktopLayout.exe'
New-Item -ItemType Directory -Force (Split-Path $output -Parent) | Out-Null
$source = (Get-ChildItem (Join-Path $root 'apps\desktop') -Filter *.cs -File).FullName
& $compiler /nologo /platform:x64 /main:DesktopLayout /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll "/out:$output" $source (Join-Path $PSScriptRoot 'DesktopLayout.cs')
if ($LASTEXITCODE -ne 0) { throw 'Desktop test compilation failed' }
& $output
if ($LASTEXITCODE -ne 0) { throw 'Desktop tests failed' }
