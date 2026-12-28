# One local, read-only snapshot. Never put the query or account identifiers on the command line.
param(
    [Parameter(Mandatory=$true)][string]$Psql,
    [Parameter(Mandatory=$true)][string]$Destination,
    [Parameter(Mandatory=$true)][string]$Replays
)
$ErrorActionPreference = 'Stop'
if (![IO.Path]::IsPathRooted($Psql) -or !(Test-Path -LiteralPath $Psql -PathType Leaf)) { throw 'Expected the full psql path.' }
if (!(Test-Path -LiteralPath $Replays -PathType Container)) { throw 'Missing replays directory.' }
$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $dest) { throw 'Destination already exists.' }
$temp = $dest + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
try {
    $settings = [IO.File]::ReadAllText((Join-Path $HOME '.csdm\settings.json')) | ConvertFrom-Json
    $db = $settings.database
    $steam = [string]$settings.pinnedPlayerSteamId
    if ($db.hostname -notin 'localhost','127.0.0.1' -or $db.database -cne 'csdm' -or
        ($null -ne $db.port -and [string]$db.port -ne '5432') -or
        [string]::IsNullOrWhiteSpace($db.username) -or $steam -cnotmatch '\A[0-9]{17}\z') { throw 'Invalid settings.' }
} catch { throw 'Expected local CSDM settings on port 5432 and a pinned player.' }

# The only SQL substitutions are digits and base64. Windows separators and quoting never enter the SQL.
$folder = (Get-Item -LiteralPath $Replays).FullName.Replace('\','/').TrimEnd('/')
$encoded = [Convert]::ToBase64String($utf8.GetBytes($folder))
$sql = @"
WITH local_demos AS (
    SELECT DISTINCT ON (d.checksum) d.checksum,d.date,d.map_name,d.source,d.tickrate,d.tick_count,
           regexp_replace(p.path, '^.*/', '') AS filename
    FROM demos d JOIN (SELECT checksum,replace(file_path,chr(92),'/') AS path FROM demo_paths) p USING (checksum)
    WHERE lower(regexp_replace(p.path, '/[^/]+$', '')) = lower(convert_from(decode('$encoded','base64'),'UTF8'))
      AND p.path ~ '/[^/]+$' AND d.checksum IS NOT NULL
    ORDER BY d.checksum,p.path
), analyzed AS (
    SELECT DISTINCT ON (m.checksum) m.checksum,m.date,m.map_name,m.source,m.tickrate,m.tick_count
    FROM matches m WHERE EXISTS (SELECT 1 FROM players p WHERE p.match_checksum=m.checksum AND p.steam_id='$steam')
    ORDER BY m.checksum,m.date DESC NULLS LAST
)
SELECT coalesce(json_agg(json_build_object(
    'id',coalesce(d.checksum,m.checksum)::text, 'file',coalesce(d.filename,''),
    'date',coalesce(d.date,m.date)::timestamptz, 'map',coalesce(d.map_name::text,m.map_name::text,''),
    'source',coalesce(d.source::text,m.source::text,''),
    'rate',coalesce(nullif(d.tickrate::int,0),nullif(m.tickrate::int,0),64),
    'end',coalesce(d.tick_count::int,m.tick_count::int,0),
    'kills',CASE WHEN m.checksum IS NOT NULL THEN coalesce((
        SELECT json_agg(json_build_object('round',k.round_number::int,'tick',k.tick::int,
            'valid',coalesce((k.killer_side::text,k.victim_side::text) IN (('2','3'),('3','2'))
                AND NOT k.is_killer_controlling_bot::boolean AND k.victim_steam_id<>'$steam' AND k.round_number>0,false))
            ORDER BY k.tick,k.round_number)
        FROM kills k WHERE k.match_checksum=m.checksum AND k.killer_steam_id='$steam'
    ),'[]'::json) END
) ORDER BY coalesce(d.date,m.date) DESC NULLS LAST,coalesce(d.checksum,m.checksum)), '[]'::json)
FROM local_demos d FULL OUTER JOIN analyzed m ON m.checksum=d.checksum;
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
    if ($proc.ExitCode -ne 0 -or !$json.StartsWith('[') -or !$json.EndsWith(']') -or $json.Contains($steam)) { throw 'Invalid result.' }
    [IO.File]::WriteAllText($temp, $json, $utf8)
    [IO.File]::Move($temp, $dest)
} catch { throw 'Local CSDM history import failed. Existing files were not replaced.' }
finally {
    if ($proc) { $proc.Dispose() }
    if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
}
