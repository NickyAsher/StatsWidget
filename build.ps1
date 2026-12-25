# Builds StatsWidget.exe with the C# compiler that comes with Windows. Nothing to install.
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'StatsWidget.exe'
if (Get-Process StatsWidget -ErrorAction SilentlyContinue | Where-Object Path -eq $exe) {
    throw 'The widget is running. Right-click it, choose Exit, then build again.'
}

$fw = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$wm = "$env:windir\System32\WinMetadata"
$refs = @(
    "$wm\Windows.Foundation.winmd"
    "$wm\Windows.Data.winmd"
    "$wm\Windows.Media.winmd"
    "$fw\System.Runtime.dll"
    "$fw\System.Runtime.WindowsRuntime.dll"
    "$fw\System.Runtime.InteropServices.WindowsRuntime.dll"
    'System.Security.dll'
) | ForEach-Object { "/r:$_" }
$sources = 'StatsWidget.cs', 'Sources.cs', 'Devices.cs', 'Discord.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }

& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ $refs "/out:$exe" $sources
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
"Built $exe"
