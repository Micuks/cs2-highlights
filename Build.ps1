#requires -Version 5.1
# Builds the .NET 8 applications only. Run Install.ps1 separately to enable recording.
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string]$Destination = (Join-Path $env:LOCALAPPDATA 'CS2Highlights'),
    [ValidateNotNullOrEmpty()][string]$FfmpegPath
)
$ErrorActionPreference = 'Stop'
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $target) { throw "Destination already exists: $target" }

function Publish-HighlightsApp([string]$Project, [string]$Folder) {
    dotnet publish (Join-Path $PSScriptRoot $Project) --artifacts-path (Join-Path $work build) -c Release -r win-x64 --self-contained false `
        -p:DebugType=None -p:DebugSymbols=false -o $Folder
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Project" }
}

# Stage beside the destination. Directory.Move refuses to replace even an empty directory.
$parent = [IO.DirectoryInfo]::new($target).Parent.FullName
$work = Join-Path $parent ('.highlights-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $work 'app'
New-Item -ItemType Directory -Path $work | Out-Null
try {
    Publish-HighlightsApp 'src\CsHighlights.csproj' $app
    Publish-HighlightsApp 'player\Player.csproj' (Join-Path $app 'player')
    Publish-HighlightsApp 'notch\Notch.csproj' (Join-Path $app 'notch')

    $options = @{ Destination = $app }
    if ($FfmpegPath) { $options.FfmpegPath = $FfmpegPath }
    & (Join-Path $PSScriptRoot 'tools\Get-FFmpeg.ps1') @options
    foreach ($name in 'Get-FFmpeg.ps1', 'Install.ps1', 'Disable.ps1', 'Enable.cmd', 'Disable.cmd', 'PlayerShortcut.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "tools\$name") -Destination $app
    }
    [IO.Directory]::Move($app, $target)
    Write-Host "Built in $target. Run Install.ps1 there to enable recording."
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
