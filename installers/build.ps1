# SPDX-License-Identifier: MPL-2.0
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$build = Join-Path $root 'build'
New-Item -ItemType Directory -Force $build | Out-Null
$output = Join-Path $build 'WorkspaceSwitcher.exe'
$source = Join-Path $root 'apps\desktop\Program.cs'
& $compiler /nologo /target:winexe /platform:x64 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll "/out:$output" $source
if ($LASTEXITCODE -ne 0) { throw "Desktop build failed ($LASTEXITCODE)" }
Write-Output $output
