#requires -Version 5.1
# Fetch the pinned Windows build or verify a local copy. Never runs FFmpeg.
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string]$Destination = $PSScriptRoot,
    [ValidateNotNullOrEmpty()][string]$FfmpegPath
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$url = 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip'
$zipHash = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
$exeHash = 'ED8F66CB877087A96F5BBB40A2944F0E764F2AD8870D5CB647360D912E62BC07'

function Assert-HighlightsHash([string]$File, [string]$Expected) {
    if (!(Test-Path -LiteralPath $File -PathType Leaf) -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $File).Hash -ne $Expected) {
        throw "Missing file or unexpected SHA256: $File. Expected $Expected."
    }
}

$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
[IO.Directory]::CreateDirectory($target) | Out-Null
$ffmpeg = Join-Path $target 'ffmpeg.exe'
if (Test-Path -LiteralPath $ffmpeg) {
    Assert-HighlightsHash $ffmpeg $exeHash
    Write-Host "Verified existing FFmpeg: $ffmpeg"
    return
}

# Never download into the final path. A fresh staging directory makes retries independent.
$work = Join-Path $target ('.ffmpeg-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    if ($FfmpegPath) {
        if (!(Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) { throw "Missing file: $FfmpegPath" }
        $staged = Join-Path $work 'ffmpeg.exe'
        Copy-Item -LiteralPath $FfmpegPath -Destination $staged
    } else {
        $zip = Join-Path $work 'ffmpeg.zip'
        Write-Host 'Downloading FFmpeg 9.1 essentials from GyanD/codexffmpeg...'
        $tls = [Net.ServicePointManager]::SecurityProtocol
        try {
            [Net.ServicePointManager]::SecurityProtocol = $tls -bor [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
        } finally { [Net.ServicePointManager]::SecurityProtocol = $tls }
        Assert-HighlightsHash $zip $zipHash
        Expand-Archive -LiteralPath $zip -DestinationPath $work
        $bundle = Join-Path $work 'ffmpeg-9.1-essentials_build'
        $staged = Join-Path $bundle 'bin\ffmpeg.exe'
    }
    Assert-HighlightsHash $staged $exeHash

    if (!$FfmpegPath) {
        $notices = Join-Path $target 'FFmpeg-9.1'
        [IO.Directory]::CreateDirectory($notices) | Out-Null
        foreach ($name in 'LICENSE', 'README.txt') {
            $source = Join-Path $bundle $name
            $file = Join-Path $notices $name
            if (Test-Path -LiteralPath $file) {
                Assert-HighlightsHash $file (Get-FileHash -Algorithm SHA256 -LiteralPath $source).Hash
            } else { [IO.File]::Move($source, $file) }
        }
    }
    # Publish the executable last. The two-argument Move never replaces a file.
    [IO.File]::Move($staged, $ffmpeg)
    Write-Host "Verified FFmpeg 9.1: $ffmpeg"
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
