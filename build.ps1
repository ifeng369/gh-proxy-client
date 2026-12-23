$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root = $PSScriptRoot
$args = @('/nologo','/target:winexe','/platform:anycpu','/optimize+','/utf8output',
  "/out:$root\gh-proxy-client.exe",
  "/win32icon:$root\icon.ico",
  '/r:System.dll','/r:System.Core.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Net.Http.dll')
& $csc @args "$root\gh-proxy-client.cs"
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Write-Host "built gh-proxy-client.exe"