<#
.SYNOPSIS
  Ask a question in the tag island and block until the user answers.

.DESCRIPTION
  Talks to the local prompt endpoint the tag tray app publishes in
  %APPDATA%\tag\endpoint.json. Prints the chosen action to stdout and sets
  the exit code, so a hook or script can branch on it:

     0  first action (Allow by default)   -> proceed
     1  second action (Deny by default)  -> stop
     2  unavailable                      -> tag isn't running / prompts off:
                                            fall back to your own prompt
     3  timeout or cancelled             -> nobody answered in time

.EXAMPLE
  tools\tagask.ps1 -Message "Run dotnet build?" -Title "Permission needed"
  if ($LASTEXITCODE -eq 0) { dotnet build }
#>
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Message,

    [string]$Title = "Permission needed",
    [string]$App = "OpenCode",
    [string[]]$Actions = @("Allow", "Deny"),
    [int]$TimeoutSeconds = 0,   # 0 = whatever tag is configured for
    [switch]$NoWait             # fire and forget: queue it, don't block
)

$ErrorActionPreference = "Stop"

# ---- locate the endpoint ------------------------------------------------
$epFile = Join-Path $env:APPDATA "tag\endpoint.json"
if (-not (Test-Path -LiteralPath $epFile)) { Write-Output "unavailable"; exit 2 }
try { $ep = Get-Content -LiteralPath $epFile -Raw | ConvertFrom-Json }
catch { Write-Output "unavailable"; exit 2 }

# ---- build the question -------------------------------------------------
# Ids are derived from the label ("Allow" -> "allow") so the exit-code map
# below is stable and readable.
$ids = @()
foreach ($a in $Actions) {
    $clean = ([regex]::Matches($a.ToLowerInvariant(), '[a-z0-9]') | ForEach-Object Value) -join ''
    if ($clean -eq '') { $clean = 'act' + $ids.Count }
    if ($ids -contains $clean) { $clean = $clean + $ids.Count }
    $ids += $clean
}
$actObjs = @()
for ($i = 0; $i -lt $Actions.Count; $i++) {
    $actObjs += @{ id = $ids[$i]; label = $Actions[$i] }
}

$body = @{ app = $App; title = $Title; message = $Message; actions = $actObjs }
if ($TimeoutSeconds -gt 0) { $body.timeoutMs = $TimeoutSeconds * 1000 }
$json = $body | ConvertTo-Json -Depth 5 -Compress

$waitSec = if ($TimeoutSeconds -gt 0) { $TimeoutSeconds + 15 } else { 75 }
$url = "http://127.0.0.1:$($ep.port)/ask"
if ($NoWait) { $url = $url + "?wait=0" }

# ---- ask ---------------------------------------------------------------
try {
    $resp = Invoke-WebRequest -Uri $url -Method Post `
        -Headers @{ Authorization = "Bearer $($ep.token)" } `
        -ContentType "application/json" -Body $json `
        -UseBasicParsing -TimeoutSec $waitSec
    $out = $resp.Content | ConvertFrom-Json
}
catch {
    # Refused / 403 / 409 / 429: the island can't take the question right now.
    $status = $null
    try { $status = [int]$_.Exception.Response.StatusCode } catch { }
    if ($status -eq 409) { Write-Output "unavailable"; exit 2 }
    Write-Output "unavailable"
    exit 2
}

if ($NoWait) { Write-Output "queued"; exit 0 }

$act = $out.action
if (-not $act) { Write-Output "unavailable"; exit 2 }
Write-Output $act

if ($act -eq 'unavailable') { exit 2 }
if ($act -eq 'timeout' -or $act -eq 'cancelled') { exit 3 }
if ($ids.Count -gt 0 -and $act -eq $ids[0]) { exit 0 }
if ($ids.Count -gt 1 -and $act -eq $ids[1]) { exit 1 }
exit 3
