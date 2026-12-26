# Remove only this installation's scheduled task, GSI file and private install state.
param([switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
$dest = $PSScriptRoot
$record = "$dest\install.json"
$owner = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if (!(Test-Path -LiteralPath $record -PathType Leaf) -or
    ((Get-Item -LiteralPath $record).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'No trusted installation record. Nothing was changed.'
}
$recordHash = (Get-FileHash -LiteralPath $record -Algorithm SHA256).Hash
$state = [IO.File]::ReadAllText($record) | ConvertFrom-Json
if ($state.version -ne 1 -or $state.id -notmatch '^[a-f0-9]{32}$' -or $state.userSid -ne $owner -or
    !$state.gameRoot -or ![IO.Path]::IsPathRooted($state.gameRoot)) { throw 'Unrecognized installation record.' }

$cfg = Join-Path $state.gameRoot 'game\csgo\cfg\gamestate_integration_localhighlights.cfg'
$files = [ordered]@{
    $cfg = $state.configHash
    "$dest\route.txt" = $state.routeHash
    "$dest\excluded.txt" = $state.excludedHash
    $record = $recordHash
}

function Assert-OwnedFile([string]$file) {
    if (!(Test-Path -LiteralPath $file)) { return }
    $item = Get-Item -LiteralPath $file
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $files[$file]) {
        throw "File was changed or replaced. Leaving it alone: $file"
    }
}

# Validate all files and the task before performing the first destructive operation.
foreach ($file in $files.Keys) { Assert-OwnedFile $file }
$task = Get-ScheduledTask -TaskPath '\' -TaskName 'CS2Highlights' -ErrorAction SilentlyContinue
if ($task) {
    $sid = $task.Principal.UserId
    if ($sid -notlike 'S-1-*') {
        $sid = ([Security.Principal.NTAccount]$sid).Translate([Security.Principal.SecurityIdentifier]).Value
    }
    if ($sid -ne $owner -or $task.Description -ne "CS2 Highlights 3K+ ($($state.id))" -or
        @($task.Actions).Count -ne 1 -or $task.Actions[0].Execute -ne "$dest\CsHighlights.exe" -or
        $task.Actions[0].Arguments -or $task.Actions[0].WorkingDirectory -ne $dest) { throw 'Unrecognized task.' }
}
if (Get-Process -Name ffmpeg -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$dest\ffmpeg.exe" }) {
    throw 'Capture or export is busy. Disable after the match finishes.'
}
if ($CheckOnly) { 'Ownership checks passed. No changes made.'; return }
if ($task) {
    $wasRunning = $task.State -eq 'Running'
    Disable-ScheduledTask -InputObject $task | Out-Null
    if ($wasRunning) { Stop-ScheduledTask -InputObject $task }
    Unregister-ScheduledTask -InputObject $task -Confirm:$false
}
foreach ($file in $files.Keys) {
    Assert-OwnedFile $file
    if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
}
'Automatic highlights disabled. Application, settings, shortcuts and media have been kept.'
