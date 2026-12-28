$ErrorActionPreference = "Stop"
$ttsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$modelDir = Join-Path $ttsDir "models\V2Pro-mobile"
New-Item -ItemType Directory -Force -Path $modelDir | Out-Null

# Detect Windows system proxy if env proxy is unset
$proxy = ""
if ($env:HTTPS_PROXY) {
    $proxy = $env:HTTPS_PROXY
} elseif ($env:ALL_PROXY) {
    $proxy = $env:ALL_PROXY
} else {
    try {
        $reg = Get-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings" -ErrorAction SilentlyContinue
        if ($reg -and $reg.ProxyEnable -eq 1 -and $reg.ProxyServer) {
            $ps = $reg.ProxyServer
            if ($ps -notmatch "^https?://") { $ps = "http://$ps" }
            $proxy = $ps
            Write-Host "Using system proxy: $proxy"
        }
    } catch {}
}

$curlProxy = @()
$irmProxy = @{}
if ($proxy) {
    $curlProxy = @("-x", $proxy)
    $irmProxy = @{ Proxy = $proxy }
}

function Download-HfDir($subpath) {
    $url = "https://huggingface.co/api/models/mikv39/gpt-sovits-onnx-custom/tree/main/$subpath"
    $items = Invoke-RestMethod -Uri $url @irmProxy -TimeoutSec 25
    foreach ($it in $items) {
        if ($it.type -eq "directory") {
            Download-HfDir $it.path
        } elseif ($it.type -eq "file") {
            $rel = $it.path -replace "^V2Pro-mobile/", ""
            $out = Join-Path $modelDir $rel
            New-Item -ItemType Directory -Force -Path (Split-Path $out -Parent) | Out-Null
            if ((Test-Path $out) -and ((Get-Item $out).Length -eq $it.size)) {
                Write-Host "[SKIP] $rel"
                continue
            }
            $dl = "https://huggingface.co/mikv39/gpt-sovits-onnx-custom/resolve/main/$($it.path)"
            Write-Host "[GET]  $rel ($([math]::Round($it.size / 1MB, 1)) MB)"
            curl.exe @curlProxy -SL -C - -o $out $dl
            if ($LASTEXITCODE -ne 0) { throw "Failed to download $rel" }
        }
    }
}

Write-Host "[1/3] Downloading V2Pro-mobile ONNX bundle (~1.17 GB)..."
Download-HfDir "V2Pro-mobile"

$dictDir = Join-Path $modelDir "g2p_ja"
if (-not (Test-Path (Join-Path $dictDir "metadata.json"))) {
    Write-Host "[2/3] Downloading Japanese dictionary g2p_ja (for cross-lingual Japanese ref audio)..."
    $work = Join-Path $modelDir ".g2p_ja.install"
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $arc = Join-Path $work "naist-jdic-jpreprocess.tar.gz"
    curl.exe @curlProxy -fsSL -o $arc "https://github.com/jpreprocess/jpreprocess/releases/download/v0.15.0/naist-jdic-jpreprocess.tar.gz"
    if ($LASTEXITCODE -ne 0) { throw "Failed to download g2p_ja dictionary" }
    tar -xzf $arc -C $work
    if ($LASTEXITCODE -ne 0) { throw "Failed to extract g2p_ja dictionary" }
    if (Test-Path $dictDir) { Remove-Item $dictDir -Recurse -Force }
    Move-Item (Join-Path $work "naist-jdic") $dictDir
    Remove-Item $work -Recurse -Force
} else {
    Write-Host "[2/3] g2p_ja dictionary already exists, skipping."
}

$cfgPath = Join-Path $ttsDir "config.json"
$examplePath = Join-Path $ttsDir "config.example.json"
if (-not (Test-Path $cfgPath) -and (Test-Path $examplePath)) {
    Copy-Item $examplePath $cfgPath
    Write-Host "[3/3] Created tts\config.json from config.example.json."
} else {
    Write-Host "[3/3] tts\config.json already exists, keeping it."
}

Write-Host ""
Write-Host "Setup complete!"
Write-Host "Next: put a 3-10s mono PCM16 WAV at tts\ref.wav and update ref_text / ref_lang in tts\config.json."
