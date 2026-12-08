# Builds BetterLink.exe (.NET Framework 4.8 WinForms — ships with Windows, no runtime to install).
# Usage:  .\build.ps1            -> bin\BetterLink.exe
#         .\build.ps1 -Install   -> also copies to %LOCALAPPDATA%\Programs\BetterLink, enables autostart and starts it
param([switch]$Install)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$bin = Join-Path $here 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null

$csc = Get-ChildItem 'C:\Program Files*\Microsoft Visual Studio' -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
       Where-Object FullName -match 'Roslyn' | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) { throw 'Roslyn csc.exe not found (install VS Build Tools)' }

# --- app icon: windows/app.ico and windows/logo-64.png come from assets/make_icons.py ---
$ico = Join-Path $here 'app.ico'
$logo = Join-Path $here 'logo-64.png'

# --- compile ---
$fx = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$refs = 'System.dll','System.Core.dll','System.Security.dll','System.Drawing.dll','System.Windows.Forms.dll' | ForEach-Object { "/r:$fx\$_" }
$src = Get-ChildItem (Join-Path $here 'src') -Filter *.cs | ForEach-Object FullName
$out = Join-Path $bin 'BetterLink.exe'
& $csc /nologo /target:winexe /optimize+ /langversion:latest /platform:anycpu /nostdlib- `
    "/out:$out" "/win32icon:$ico" "/resource:$logo,BetterLink.logo.png" "/win32manifest:$(Join-Path $here 'app.manifest')" $refs $src
if ($LASTEXITCODE -ne 0) { throw 'compile failed' }
Write-Host "Built $out ($([math]::Round((Get-Item $out).Length/1KB)) KB)"

if ($Install) {
    $dest = Join-Path $env:LOCALAPPDATA 'Programs\BetterLink'
    New-Item -ItemType Directory -Force $dest | Out-Null
    Get-Process BetterLink -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    Copy-Item $out $dest -Force
    $exe = Join-Path $dest 'BetterLink.exe'
    Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name BetterLink -Value "`"$exe`" --tray"
    # Start menu shortcut (opens the window)
    $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'BetterLink.lnk'
    $sh = New-Object -ComObject WScript.Shell; $sc = $sh.CreateShortcut($lnk); $sc.TargetPath = $exe; $sc.Save()
    Start-Process $exe -ArgumentList '--tray'
    Write-Host "Installed to $exe, autostart on, running in tray."
}
