# Import event positions for the pinned player, including demos already removed from disk.
param([Parameter(Mandatory=$true)][string]$Psql, [string]$History=(Join-Path $PSScriptRoot 'history'))
$ErrorActionPreference='Stop'
if (!(Test-Path -LiteralPath $Psql -PathType Leaf) -or !(Test-Path -LiteralPath "$History\options.json")) { throw 'Missing psql or history settings.' }
$utf8 = [Text.UTF8Encoding]::new($false, $true)
try {
    $settings = [IO.File]::ReadAllText((Join-Path $HOME '.csdm\settings.json')) | ConvertFrom-Json
    $db = $settings.database
    $steam = [string]$settings.pinnedPlayerSteamId
    if ($db.hostname -notin 'localhost','127.0.0.1' -or $db.database -cne 'csdm' -or
        ($null -ne $db.port -and [string]$db.port -ne '5432') -or
        [string]::IsNullOrWhiteSpace($db.username) -or $steam -cnotmatch '\A[0-9]{17}\z') { throw 'Invalid settings.' }
} catch { throw 'Expected local CSDM settings on port 5432 and a pinned player.' }

$sha=[Security.Cryptography.SHA256]::Create()
try { $owner=[BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($steam))).Replace('-','') } finally { $sha.Dispose() }
if (($owner -cne ([IO.File]::ReadAllText("$History\options.json")|ConvertFrom-Json).playerHash) -or (Get-Process cs2 -EA 0)) {throw 'Account changed or CS2 in use'}
$folder=Join-Path "$History\heat-v1" $owner
foreach($d in @($History,"$History\heat-v1",$folder)){
 if((Test-Path -LiteralPath $d) -and ((Get-Item -LiteralPath $d).Attributes -band [IO.FileAttributes]::ReparsePoint)) {throw 'Unexpected link'}
}
[IO.Directory]::CreateDirectory($folder)|Out-Null
$dest=Join-Path $folder 'csdm-history.json'
if(Test-Path -LiteralPath $dest){throw 'Snapshot already exists'}
$temp = $dest + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
$sql=@"
WITH played AS (
  SELECT DISTINCT ON (m.checksum) m.checksum,m.date,m.map_name,m.source,m.tickrate,m.tick_count
  FROM matches m JOIN players p ON m.checksum=p.match_checksum
  WHERE p.steam_id='$steam' AND m.game='CS2' AND m.date IS NOT NULL AND m.map_name ~ '^[a-z0-9_-]{1,56}$'
  ORDER BY m.checksum,m.date DESC
), events AS (
  SELECT k.match_checksum,k.round_number,k.tick,e.kind,
    json_build_array(k.round_number,k.tick,e.side,e.kind,round(e.x)::int,round(e.y)::int,floor(e.z)::int) AS data
  FROM kills k JOIN played m ON m.checksum=k.match_checksum
  CROSS JOIN LATERAL (VALUES
    (0, k.killer_side,k.killer_x,k.killer_y,k.killer_z),
    (1, k.victim_side,k.victim_x,k.victim_y,k.victim_z),
    (3, k.killer_side,k.victim_x,k.victim_y,k.victim_z)
  ) AS e(kind,side,x,y,z)
  WHERE k.round_number>0 AND e.side IN (2,3) AND e.x IS NOT NULL AND e.y IS NOT NULL AND e.z IS NOT NULL
    AND ((e.kind IN (0,3) AND k.killer_steam_id='$steam' AND k.victim_steam_id<>'$steam'
          AND (k.killer_side,k.victim_side) IN ((2,3),(3,2)) AND NOT k.is_killer_controlling_bot)
      OR (e.kind=1 AND k.victim_steam_id='$steam' AND NOT k.is_victim_controlling_bot))
)
SELECT json_build_object('owner','$owner','matches',coalesce(json_agg(json_build_object(
 'id',m.checksum,'map',m.map_name,'source',m.source,'date',m.date::timestamptz,
 'rate',coalesce(nullif(m.tickrate::int,0),64),'end',m.tick_count,'found',true,
 'rounds',(SELECT json_agg(json_build_array(r.number,coalesce(r.freeze_time_end_tick,-1),r.end_tick) ORDER BY r.number)
           FROM rounds r WHERE r.match_checksum=m.checksum),
 'kills','[]'::json,'samples','[]'::json,
 'events',coalesce((SELECT json_agg(e.data ORDER BY e.tick,e.kind) FROM events e WHERE e.match_checksum=m.checksum),'[]'::json)
) ORDER BY m.date DESC,m.checksum),'[]'::json))
FROM played m WHERE EXISTS(SELECT 1 FROM rounds r WHERE r.match_checksum=m.checksum);
"@
$info = [Diagnostics.ProcessStartInfo]::new($Psql, '-X -w -h 127.0.0.1 -p 5432 -d csdm -qAt -v ON_ERROR_STOP=1 -f -')
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
$info.StandardOutputEncoding = $utf8
$envs = $info.EnvironmentVariables
foreach ($key in @($envs.Keys)) { if ($key -like 'PG*') { $envs.Remove($key) } }
$envs['PGUSER'] = [string]$db.username
$envs['PGPASSFILE'] = "$temp.no-pass"
$envs['PGCLIENTENCODING'] = 'UTF8'
$envs['PGCONNECT_TIMEOUT'] = '5'
$envs['PGOPTIONS'] = '-c default_transaction_read_only=on -c statement_timeout=30000 -c lock_timeout=2000 -c timezone=UTC'
$proc = $null
try {
    $proc = [Diagnostics.Process]::Start($info)
    $output = $proc.StandardOutput.ReadToEndAsync()
    $discard = $proc.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $bytes = $utf8.GetBytes($sql)
    $proc.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
    $proc.StandardInput.Close()
    if (!$proc.WaitForExit(45000)) { $proc.Kill(); $proc.WaitForExit(); throw 'Timeout.' }
    $json = $output.Result.Trim()
    if ($proc.ExitCode -ne 0 -or !$json.StartsWith('{') -or !$json.EndsWith('}') -or $json.Contains($steam)) { throw 'Invalid result.' }
    [IO.File]::WriteAllText($temp, $json, $utf8)
    [IO.File]::Move($temp, $dest)
} catch { throw 'Local CSDM history import failed. Existing files were not replaced.' }
finally {
    if ($proc) { $proc.Dispose() }
    if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
}
