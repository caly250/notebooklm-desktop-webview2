param(
    [string]$WebView2DllDir = "",
    [switch]$CreateDesktopShortcut
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

# Resolve WebView2 DLLs (Core, WinForms, Loader)
$required = @("Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll", "WebView2Loader.dll")
$hasAll = $true
foreach ($f in $required) {
    if (-not (Test-Path (Join-Path $root $f))) { $hasAll = $false }
}

if (-not $hasAll -and $WebView2DllDir -ne "") {
    foreach ($f in $required) {
        $cand = Get-ChildItem -Path $WebView2DllDir -Recurse -Filter $f -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch "win-x86|win-arm64" } |
            Select-Object -First 1
        if ($cand) {
            Copy-Item $cand.FullName (Join-Path $root $f) -Force
        }
    }
}

foreach ($f in $required) {
    if (-not (Test-Path (Join-Path $root $f))) {
        throw "Missing $f. Download Microsoft.Web.WebView2 from NuGet (or pass -WebView2DllDir <path>) and place the x64 DLLs beside NotebookLM.cs."
    }
}

# Optional: fetch favicon locally if notebooklm.ico is absent
$icoPath = Join-Path $root "notebooklm.ico"
$iconArg = @()
if (Test-Path $icoPath) {
    $iconArg = @("/win32icon:$icoPath")
} else {
    Write-Host "Tip: place a notebooklm.ico next to NotebookLM.cs to embed an icon into NotebookLM.exe."
}

$exePath = Join-Path $root "NotebookLM.exe"
$csPath = Join-Path $root "NotebookLM.cs"

$args = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64"
) + $iconArg + @(
    "/r:$(Join-Path $root 'Microsoft.Web.WebView2.Core.dll')",
    "/r:$(Join-Path $root 'Microsoft.Web.WebView2.WinForms.dll')",
    "/out:$exePath",
    $csPath
)

& $csc @args
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed."
}

Write-Host "Built: $exePath ($((Get-Item $exePath).Length) bytes)"

if ($CreateDesktopShortcut) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $lnkPath = Join-Path $desktop "NotebookLM.lnk"
    $ws = New-Object -ComObject WScript.Shell
    $sc = $ws.CreateShortcut($lnkPath)
    $sc.TargetPath = $exePath
    $sc.WorkingDirectory = $root
    $sc.IconLocation = "$exePath,0"
    $sc.Description = "NotebookLM (WebView2 Frameless)"
    $sc.Save()
    Write-Host "Shortcut created: $lnkPath"
}
