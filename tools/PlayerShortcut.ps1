param([switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
$base = Join-Path $PSScriptRoot 'player'
$exe = Join-Path $base 'HighlightsPlayer.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Missing player.' }
$title = 'CS2 ' + [string]([char]0x7CBE) + [char]0x5F69 + [char]0x65F6 + [char]0x523B
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$path = Join-Path $desktop ($title + '.lnk')
$ws = New-Object -ComObject WScript.Shell
if (Test-Path -LiteralPath $path) {
    if ($ws.CreateShortcut($path).TargetPath -ne $exe) { throw 'A different desktop shortcut already exists.' }
    "Existing shortcut kept: $path"
    return
}
if ($CheckOnly) { return }
$temp = Join-Path $desktop ([guid]::NewGuid().ToString('N') + '.lnk')
try {
    $link = $ws.CreateShortcut($temp)
    $link.TargetPath = $exe
    $link.WorkingDirectory = $base
    $link.Description = $title
    $link.IconLocation = "$exe,0"
    $link.Save()
    [IO.File]::Move($temp, $path)
    "Created shortcut: $path"
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
}
