# Run in the installed application folder after building history/.
[CmdletBinding(DefaultParameterSetName='History')]
param([Parameter(Mandatory=$true,ParameterSetName='History')][string]$Replays,
      [Parameter(ParameterSetName='History')][string]$Psql,
      [Parameter(ParameterSetName='History')][switch]$InventoryOnly,
      [Parameter(Mandatory=$true,ParameterSetName='Edit')][switch]$EditOnly)
$ErrorActionPreference = 'Stop'
$folder = Join-Path $PSScriptRoot 'history'
$exe = Join-Path $folder 'HighlightsHistory.exe'
$analyzer = Join-Path $folder 'analyzer\csda.exe'
if (!(Test-Path -LiteralPath $analyzer -PathType Leaf)) { $analyzer = Join-Path $env:LOCALAPPDATA 'Programs\cs-demo-manager\resources\static\csda.exe' }
$task = 'CS2Highlights-History'
$files = @($exe,"$PSScriptRoot\ffmpeg.exe","$PSScriptRoot\route.txt")
if (!$EditOnly) { $files += $analyzer }
foreach ($file in $files) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw 'Missing recorder, parser or history application.' }
}
if (!$EditOnly -and !(Test-Path -LiteralPath $Replays -PathType Container)) { throw 'Missing game replays folder.' }
if ((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'History folder is a link.' }
$existing = Get-ScheduledTask -TaskName $task -TaskPath '\' -ErrorAction SilentlyContinue
if ($existing) { throw 'History task already exists.' }
if (!$EditOnly) {
    $settings = [IO.File]::ReadAllText((Join-Path $HOME '.csdm\settings.json')) | ConvertFrom-Json
    $player = [string]$settings.pinnedPlayerSteamId
    if ($player -notmatch '^\d{17}$') { throw 'Select your own pinned player in CS Demo Manager first.' }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($player))).Replace('-','') }
    finally { $hash.Dispose() }
    $path = (Get-Item -LiteralPath $Replays).FullName
    $config = Join-Path $folder 'options.json'
    if (Test-Path -LiteralPath $config) {
        $current = [IO.File]::ReadAllText($config) | ConvertFrom-Json
        if ($current.playerHash -ne $key -or $current.replays -ne $path) { throw 'History belongs to a different account or replay folder.' }
    } else {
        $json = @{playerHash=$key; replays=$path} | ConvertTo-Json -Compress
        [IO.File]::WriteAllText($config,$json,[Text.UTF8Encoding]::new($false))
    }
    $seed = Join-Path $folder 'seed.json'
    if ($Psql -and !(Test-Path -LiteralPath $seed)) {
        & "$PSScriptRoot\ImportHistory.ps1" -Psql $Psql -Replays $path -Destination $seed
    }
    if ($Psql -and (Test-Path -LiteralPath "$folder\analyzer\spatial.exe") -and
        !(Test-Path -LiteralPath "$folder\heat-v1\$key\csdm-history.json")) {
        try { & "$PSScriptRoot\ImportHeatHistory.ps1" -Psql $Psql -History $folder }
        catch { Write-Warning 'CSDM event history was not imported. Local Demo analysis remains enabled.' }
    }
    $proc = Start-Process -FilePath $exe -WorkingDirectory $folder -ArgumentList '--inventory' -Wait -PassThru -WindowStyle Hidden
    if ($proc.ExitCode -ne 0) { throw 'History inventory failed.' }
    if ($InventoryOnly) { return }
}
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$actionParams = @{Execute=$exe; WorkingDirectory=$folder}
if ($EditOnly) { $actionParams.Argument = '--edit-only' }
$action = New-ScheduledTaskAction @actionParams
$triggers = @(
    New-ScheduledTaskTrigger -AtLogOn -User $user
    New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Minutes 5)
)
$options = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 2) -Hidden
Register-ScheduledTask -TaskName $task -Description 'CS2 Highlights local idle backfill' -Principal $principal -Action $action -Trigger $triggers -Settings $options | Out-Null
Start-ScheduledTask -TaskName $task
