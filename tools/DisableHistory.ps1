# Remove only the optional task registered by this installation.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$task = Get-ScheduledTask -TaskName 'CS2Highlights-History' -TaskPath '\' -ErrorAction SilentlyContinue
if (!$task) { return }
$exe = Join-Path $PSScriptRoot 'history\HighlightsHistory.exe'
if ($task.Actions.Count -ne 1 -or $task.Actions[0].Execute -ne $exe) {
    throw 'History task belongs to another installation.'
}
Unregister-ScheduledTask -InputObject $task -Confirm:$false
