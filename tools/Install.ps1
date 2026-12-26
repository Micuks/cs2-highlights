# Run as the signed-in player. No elevation or change to Steam launch options.
param(
    [string]$GameRoot,
    [switch]$CheckOnly,
    [switch]$StageOnly,
    [switch]$DesktopShortcut
)
$ErrorActionPreference = 'Stop'
$dest = $PSScriptRoot
$exe = "$dest\CsHighlights.exe"
foreach ($file in @($exe, "$dest\player\HighlightsPlayer.exe", "$dest\notch\HighlightsNotch.exe")) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing program: $file" }
}
if ((Get-FileHash -LiteralPath "$dest\ffmpeg.exe" -Algorithm SHA256).Hash -ne 'ED8F66CB877087A96F5BBB40A2944F0E764F2AD8870D5CB647360D912E62BC07') {
    throw 'Unexpected FFmpeg build.'
}

$task = 'CS2Highlights'
$user = [Security.Principal.WindowsIdentity]::GetCurrent()
$videos = [Environment]::GetFolderPath('MyVideos')
if (!$videos) { $videos = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Videos' }
$output = Join-Path $videos 'CS2 Highlights'

function Test-GameRoot([string]$dir) {
    return $dir -and (Test-Path -LiteralPath "$dir\game\bin\win64\cs2.exe" -PathType Leaf) -and
        (Test-Path -LiteralPath "$dir\game\csgo\cfg" -PathType Container)
}

function Find-GameRoot {
    $steam = @(
        (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        (Get-ItemProperty 'HKLM:\Software\WOW6432Node\Valve\Steam' -ErrorAction SilentlyContinue).InstallPath
        (Get-ItemProperty 'HKLM:\Software\Valve\Steam' -ErrorAction SilentlyContinue).InstallPath
        (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Steam')
    )
    $libraries = foreach ($dir in ($steam | Where-Object { $_ } | Select-Object -Unique)) {
        $dir
        $vdf = "$dir\steamapps\libraryfolders.vdf"
        if (!(Test-Path -LiteralPath $vdf -PathType Leaf)) { continue }
        foreach ($line in [IO.File]::ReadLines($vdf)) {
            if ($line -match '^\s*"(?:path|[0-9]+)"\s+"([A-Za-z]:[\\/][^"]+)"') {
                $Matches[1].Replace('\\','\')
            }
        }
    }
    $roots = foreach ($lib in $libraries) {
        $dir = "$lib\steamapps\common\Counter-Strike Global Offensive"
        if (Test-GameRoot $dir) { (Get-Item -LiteralPath $dir).FullName }
    }
    $roots = @($roots | Sort-Object -Unique)
    if ($roots.Count -ne 1) { throw 'Specify -GameRoot pointing to the Counter-Strike Global Offensive directory.' }
    return $roots[0]
}

if (!$GameRoot) { $GameRoot = Find-GameRoot }
if (!(Test-GameRoot $GameRoot)) { throw 'Expected game\bin\win64\cs2.exe and game\csgo\cfg under -GameRoot.' }
$GameRoot = (Get-Item -LiteralPath $GameRoot).FullName
$cfg = "$GameRoot\game\csgo\cfg\gamestate_integration_localhighlights.cfg"
$record = "$dest\install.json"
foreach ($file in @($cfg, $record, "$dest\route.txt", "$dest\excluded.txt", "$dest\config.sha256")) {
    if (Test-Path -LiteralPath $file) { throw "Already installed or conflicting file: $file" }
}
if (Get-ScheduledTask -TaskName $task -TaskPath '\' -ErrorAction SilentlyContinue) { throw 'Task name already in use.' }
if (Get-NetTCPConnection -LocalPort 38573 -State Listen -ErrorAction SilentlyContinue) { throw 'Port 38573 is busy.' }
if ($DesktopShortcut) { & "$dest\PlayerShortcut.ps1" -CheckOnly }
"CS2 directory: $GameRoot"
"Video directory: $output"
if ($CheckOnly) { 'Preflight passed. No changes made.'; return }

# CreateNew prevents races from replacing an existing file. Only our own new files can be rolled back.
$created = @{}
function Write-InstallFile([string]$file, [string]$text) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($text)
    $stream = [IO.File]::Open($file, 'CreateNew', 'Write', 'None')
    try { $stream.Write($bytes, 0, $bytes.Length) }
    finally { $stream.Dispose() }
    $created[$file] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}

$route = [guid]::NewGuid().ToString('N')
$id = [guid]::NewGuid().ToString('N')
$description = "CS2 Highlights 3K+ ($id)"
$body = @"
"Local CS2 Highlights"
{
  "uri" "http://127.0.0.1:38573/$route"
  "timeout" "2.0"
  "buffer" "0.1"
  "throttle" "0.1"
  "heartbeat" "3.0"
  "data"
  {
    "provider" "1"
    "map" "1"
    "round" "1"
    "player_id" "1"
    "player_state" "1"
    "player_match_stats" "1"
  }
}
"@
$principal = New-ScheduledTaskPrincipal -UserId $user.Name -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dest
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user.Name
$registered = $false
try {
    [IO.Directory]::CreateDirectory($output) | Out-Null
    $existing = Get-Process -Name cs2 -ErrorAction SilentlyContinue | Select-Object -First 1
    Write-InstallFile "$dest\excluded.txt" ([string][int]$existing.Id)
    Write-InstallFile "$dest\route.txt" $route
    Register-ScheduledTask -TaskName $task -TaskPath '\' -Description $description -Action $action -Trigger $trigger -Principal $principal -Settings $settings | Out-Null
    $registered = $true
    if (!$StageOnly) {
        Start-ScheduledTask -TaskName $task -TaskPath '\'
        for ($i=0; $i -lt 16; $i++) {
            Start-Sleep -Milliseconds 500
            $server = @(Get-NetTCPConnection -LocalPort 38573 -State Listen -ErrorAction SilentlyContinue)
            if ($server.Count) { break }
        }
        if ($server.Count -ne 1 -or $server[0].LocalAddress -ne '127.0.0.1' -or
            (Get-Process -Id $server[0].OwningProcess).Path -ne $exe) { throw 'Loopback listener failed.' }
        try {
            $response = Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:38573/$route" -Body '{}' -ContentType application/json -TimeoutSec 5
            if ($response.StatusCode -ne 200) { throw 'Unexpected reply.' }
        } catch { throw 'Local GSI listener did not respond.' }
    }
    Write-InstallFile $cfg $body
    $state = [ordered]@{
        version = 1; id = $id; userSid = $user.User.Value; gameRoot = $GameRoot
        configHash = $created[$cfg]; routeHash = $created["$dest\route.txt"]; excludedHash = $created["$dest\excluded.txt"]
    }
    Write-InstallFile $record ($state | ConvertTo-Json)
} catch {
    if ($registered) {
        $ours = Get-ScheduledTask -TaskName $task -TaskPath '\' -ErrorAction SilentlyContinue
        if ($ours.Description -eq $description -and @($ours.Actions).Count -eq 1 -and $ours.Actions[0].Execute -eq $exe) {
            if ($ours.State -eq 'Running') { Stop-ScheduledTask -InputObject $ours }
            Unregister-ScheduledTask -InputObject $ours -Confirm:$false
        }
    }
    foreach ($file in $created.Keys) {
        if ((Test-Path -LiteralPath $file -PathType Leaf) -and (Get-FileHash -LiteralPath $file).Hash -eq $created[$file]) {
            Remove-Item -LiteralPath $file
        }
    }
    throw
}
if ($DesktopShortcut) {
    try { & "$dest\PlayerShortcut.ps1" }
    catch { Write-Warning "Installed, but could not create the shortcut. $_" }
}
if ($StageOnly) { 'Recorder will start at the next sign-in.' }
else { "Listening on 127.0.0.1:38573, PID $($server[0].OwningProcess)" }
'The game configuration takes effect at the next CS2 launch.'
