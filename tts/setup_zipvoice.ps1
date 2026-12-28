param(
    [string]$PythonExe = "",
    [switch]$SkipVenv
)

$ErrorActionPreference = "Stop"
$ttsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$modelsDir = Join-Path $ttsDir "models"
$modelName = "sherpa-onnx-zipvoice-distill-int8-zh-en-emilia"
$modelPath = Join-Path $modelsDir $modelName
$vocoderPath = Join-Path $modelsDir "vocos_24khz.onnx"

$modelUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/$modelName.tar.bz2"
$vocoderUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/vocoder-models/vocos_24khz.onnx"

New-Item -ItemType Directory -Force -Path $modelsDir | Out-Null

# Detect system proxy if env proxy is not set
$proxyArg = @()
if (-not $env:HTTPS_PROXY -and -not $env:ALL_PROXY) {
    try {
        $reg = Get-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings" -ErrorAction SilentlyContinue
        if ($reg -and $reg.ProxyEnable -eq 1 -and $reg.ProxyServer) {
            $ps = $reg.ProxyServer
            if ($ps -notmatch "^https?://") { $ps = "http://$ps" }
            $proxyArg = @("-x", $ps)
            Write-Host "Using system proxy: $ps"
        }
    } catch {}
}

# 1. Setup Python environment
if (-not $SkipVenv) {
    $venvDir = Join-Path $ttsDir ".venv"
    $venvPython = Join-Path $venvDir "Scripts\python.exe"
    if (-not (Test-Path $venvPython)) {
        if (-not $PythonExe) {
            $cmd = Get-Command python -ErrorAction SilentlyContinue
            if (-not $cmd) {
                throw "Python not found. Install Python 3.9+ or pass -PythonExe <path>."
            }
            $PythonExe = $cmd.Source
        }
        Write-Host "[1/3] Creating venv at $venvDir ..."
        & $PythonExe -m venv $venvDir
        if ($LASTEXITCODE -ne 0) { throw "Failed to create venv." }
    }
    Write-Host "[1/3] Installing dependencies into $venvDir ..."
    & $venvPython -m pip install -r (Join-Path $ttsDir "requirements.txt")
    if ($LASTEXITCODE -ne 0) { throw "pip install failed." }
} else {
    Write-Host "[1/3] Skipping venv creation."
}

# 2. Download ZipVoice int8 distill model
if (-not (Test-Path (Join-Path $modelPath "encoder.int8.onnx"))) {
    $archive = Join-Path $modelsDir "$modelName.tar.bz2"
    Write-Host "[2/3] Downloading ZipVoice model (~163 MB)..."
    curl.exe @proxyArg -SL -o $archive $modelUrl
    if ($LASTEXITCODE -ne 0) { throw "Failed to download $modelUrl" }
    Write-Host "[2/3] Extracting $archive ..."
    tar -xf $archive -C $modelsDir
    if ($LASTEXITCODE -ne 0) { throw "Failed to extract $archive" }
    Remove-Item $archive -Force
} else {
    Write-Host "[2/3] ZipVoice model already exists, skipping."
}

# 3. Download Vocos 24kHz vocoder
if (-not (Test-Path $vocoderPath)) {
    Write-Host "[3/3] Downloading vocos_24khz.onnx (~55 MB)..."
    curl.exe @proxyArg -SL -o $vocoderPath $vocoderUrl
    if ($LASTEXITCODE -ne 0) { throw "Failed to download $vocoderUrl" }
} else {
    Write-Host "[3/3] vocos_24khz.onnx already exists, skipping."
}

Write-Host ""
Write-Host "ZipVoice setup complete!"
Write-Host "Optional: place a 24kHz mono WAV as tts\ref.wav and create tts\config.json to customize the voice:"
Write-Host '  { "ref_wav": "ref.wav", "ref_text": "exact transcript of ref.wav" }'
