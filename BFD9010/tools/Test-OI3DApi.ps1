<#
.SYNOPSIS
  End-to-end test of the BFD9010 FHIR API with the Ortho Insight 3D driver (ScannerType = OI3D).

.DESCRIPTION
  Talks to a running BFD9010 (GUI or CLI "[F]HIR API") over HTTP, the same way BFD9000 does.
  It does NOT start the scanner by itself unless -RunScan is given:

    (default)       read-only checks: GET /Device/{id}, GET $status, $calibrate/$eject -> 501, bad parameters -> 400
    -RunScan        POST $scan with the given scanType/frame, checks the Bundle and saves the STL
    -TestCancel     with -RunScan: sends $cancel -CancelAfterSeconds after the scan starts, expects 409 "cancelled"
    -TestBusy       with -RunScan: sends a second $scan while the first runs, expects 409
    -Async          with -RunScan: uses the FHIR async request pattern (Prefer: respond-async, 202 + Content-Location,
                    poll until 200 batch-response). With -TestCancel the scan is cancelled by DELETE on the status URL.
    -Format         stl (default) or ply (PLY with colours and metadata header comments)

  Works in Windows PowerShell 5.1 and PowerShell 7. On PCs whose policy only allows signed scripts (the script
  is refused even with -ExecutionPolicy Bypass), use the step-by-step commands in documentation/OI3D_SCANNER.md
  ("Manual API checks") instead.

  In simulation mode (OI3DSimulationPly set in scan_config.ini) -RunScan never touches the hardware.
  With real hardware, -RunScan moves the turntable and arm and turns on the laser: confirm the scanner is
  ready (model on the table, door closed, OI3D application closed) before running it.

.EXAMPLE
  .\Test-OI3DApi.ps1                                   # read-only checks
  .\Test-OI3DApi.ps1 -RunScan -ScanType mod -Frame upper
  .\Test-OI3DApi.ps1 -RunScan -TestCancel -CancelAfterSeconds 5
  .\Test-OI3DApi.ps1 -RunScan -Async -Format ply
  .\Test-OI3DApi.ps1 -RunScan -Async -TestCancel -CancelAfterSeconds 5
#>
param(
    [string]$BaseUrl = "http://localhost:5000",
    [string]$DeviceId = "scanner-001",
    [switch]$RunScan,
    [ValidateSet("mod", "articulated", "modbaseless")][string]$ScanType = "mod",
    [ValidateSet("scanner", "upper", "lower", "co", "")][string]$Frame = "",
    [switch]$TestCancel,
    [int]$CancelAfterSeconds = 5,
    [switch]$TestBusy,
    [switch]$Async,
    [ValidateSet("stl", "ply")][string]$Format = "stl",
    [string]$OutDir = (Join-Path $PSScriptRoot ("api_test_" + (Get-Date -Format "yyyyMMdd-HHmmss")))
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$log = Join-Path $OutDir "api_test.log"
$results = [System.Collections.Generic.List[object]]::new()

function Log([string]$text) {
    $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $text
    Write-Host $line
    Add-Content -Path $log -Value $line
}

# Windows PowerShell 5.1 returns the body of a non-"text" content type such as application/fhir+json as byte[].
function Get-Text($content) {
    if ($content -is [byte[]]) { return [Text.Encoding]::UTF8.GetString($content) }
    return [string]$content
}

function Invoke-Fhir([string]$Method, [string]$Path, [string]$Body = $null, [int]$TimeoutSec = 1800, [hashtable]$Headers = @{}) {
    $uri = if ($Path -match '^https?://') { $Path } else { "$BaseUrl$Path" }
    $h = @{ Accept = "application/fhir+json" } + $Headers
    $p = @{ Uri = $uri; Method = $Method; TimeoutSec = $TimeoutSec; UseBasicParsing = $true; Headers = $h }
    if ($Body) { $p.Body = $Body; $p.ContentType = "application/fhir+json" }
    try {
        $r = Invoke-WebRequest @p
        $text = Get-Text $r.Content
        $json = $null; try { $json = $text | ConvertFrom-Json } catch { }
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Json = $json; Raw = $text; Headers = $r.Headers }
    } catch {
        # Windows PowerShell 5.1 (WebException) and PowerShell 7 (HttpResponseException) both put the body in ErrorDetails
        $resp = $_.Exception.Response
        if ($null -eq $resp) { throw }
        $content = $_.ErrorDetails.Message
        $json = $null; try { $json = $content | ConvertFrom-Json } catch { }
        return [pscustomobject]@{ Status = [int]$resp.StatusCode; Json = $json; Raw = $content; Headers = @{} }
    }
}

function Check([string]$Name, [bool]$Ok, [string]$Detail = "") {
    $results.Add([pscustomobject]@{ Test = $Name; Passed = $Ok; Detail = $Detail })
    Log ("{0} {1} {2}" -f ($(if ($Ok) { "PASS" } else { "FAIL" })), $Name, $Detail)
}

function Outcome-Text($json) {
    if ($null -eq $json) { return "" }
    if ($json.resourceType -eq "OperationOutcome") { return $json.issue[0].details.text }
    if ($json.resourceType -eq "Bundle") {
        $oo = $json.entry | Where-Object { $_.resource.resourceType -eq "OperationOutcome" } | Select-Object -First 1
        if ($oo) { return $oo.resource.issue[0].details.text }
    }
    return ""
}

function Get-Header($headers, [string]$name) {
    if ($null -eq $headers) { return $null }
    $v = $headers[$name]
    if ($v -is [array]) { $v = $v[0] }
    return $v
}

function Save-Model($binary, [string]$label) {
    $bytes = [Convert]::FromBase64String($binary.data)
    $ext = if ($binary.contentType -eq "application/ply") { "ply" } else { "stl" }
    $file = Join-Path $OutDir ("scan_{0}.{1}" -f $label, $ext)
    [IO.File]::WriteAllBytes($file, $bytes)
    if ($ext -eq "stl") {
        $faces = [BitConverter]::ToUInt32($bytes, 80)
        Check "STL size matches its face count" ($bytes.Length -eq 84 + 50 * $faces) "$faces faces, $($bytes.Length) bytes -> $file"
        Log ("  STL header: " + [Text.Encoding]::ASCII.GetString($bytes, 0, 80).TrimEnd([char]0))
    } else {
        $text = [Text.Encoding]::ASCII.GetString($bytes, 0, [Math]::Min(4096, $bytes.Length))
        $header = $text.Substring(0, [Math]::Max(0, $text.IndexOf("end_header")))
        Check "PLY header has scan metadata comments" ($header -match "comment scan_type: ") "-> $file"
        ($header -split "`n" | Where-Object { $_ -like "comment *" }) | ForEach-Object { Log "  $_" }
    }
}

function Scan-Body([string]$type, [string]$frame) {
    $params = @(@{ name = "scanType"; valueCode = $type })
    if ($frame) { $params += @{ name = "frame"; valueCode = $frame } }
    $params += @{ name = "format"; valueCode = $Format }
    return (@{ resourceType = "Parameters"; parameter = $params } | ConvertTo-Json -Depth 5)
}

Log "BFD9010 OI3D API test against $BaseUrl, device $DeviceId, output $OutDir"

# ---- read-only checks -------------------------------------------------------------------------------
$dev = Invoke-Fhir GET "/Device/$DeviceId" -TimeoutSec 30
Check "GET Device returns 200" ($dev.Status -eq 200) "status $($dev.Status)"
if ($dev.Status -eq 200) {
    Check "Device resource" ($dev.Json.resourceType -eq "Device") "serial $($dev.Json.serialNumber)"
    $fmt = $dev.Json.property | Where-Object { $_.type.text -eq "Output format" }
    Check "Device output format is model/stl" ($null -ne $fmt) ""
    $mode = $dev.Json.property | Where-Object { $_.type.text -eq "Mode" }
    if ($mode) { Log "NOTE simulation mode: $($mode.valueCodeableConcept.text)" }
}

$st = Invoke-Fhir GET "/Device/$DeviceId/`$status" -TimeoutSec 30
Check "GET `$status returns Parameters" ($st.Status -eq 200 -and $st.Json.resourceType -eq "Parameters") "state $(($st.Json.parameter | Where-Object name -eq 'state').valueCode)"

foreach ($op in @("calibrate", "eject")) {
    $r = Invoke-Fhir POST "/Device/$DeviceId/`$$op" -TimeoutSec 30
    Check "POST `$$op is not supported (501)" ($r.Status -eq 501) "status $($r.Status)"
}

$bad = Invoke-Fhir POST "/Device/$DeviceId/`$scan" (Scan-Body "imp" "") -TimeoutSec 30
Check "POST `$scan with unsupported scanType returns 400 (scanner not started)" ($bad.Status -eq 400) (Outcome-Text $bad.Json)

$cancelIdle = Invoke-Fhir POST "/Device/$DeviceId/`$cancel" -TimeoutSec 30
Check "POST `$cancel with no scan running returns 409" ($cancelIdle.Status -eq 409) ""

# ---- scan -------------------------------------------------------------------------------------------
if ($RunScan -and -not $Async) {
    Log "Starting scan: scanType=$ScanType frame=$(if ($Frame) { $Frame } else { '(default)' })"
    $body = Scan-Body $ScanType $Frame
    $job = Start-Job -ScriptBlock {
        param($uri, $body)
        try {
            $r = Invoke-WebRequest -Uri $uri -Method POST -Body $body -ContentType "application/fhir+json" -TimeoutSec 1800 -UseBasicParsing
            $c = $r.Content
            if ($c -is [byte[]]) { $c = [Text.Encoding]::UTF8.GetString($c) }
            [pscustomobject]@{ Status = [int]$r.StatusCode; Raw = $c }
        } catch {
            $resp = $_.Exception.Response
            if ($null -eq $resp) { [pscustomobject]@{ Status = 0; Raw = $_.Exception.Message } }
            else { [pscustomobject]@{ Status = [int]$resp.StatusCode; Raw = $_.ErrorDetails.Message } }
        }
    } -ArgumentList "$BaseUrl/Device/$DeviceId/`$scan", $body

    $started = Get-Date
    $sawScanning = $false; $cancelSent = $false; $busyChecked = $false
    while ($job.State -eq "Running") {
        Start-Sleep -Milliseconds 1000
        $s = Invoke-Fhir GET "/Device/$DeviceId/`$status" -TimeoutSec 30
        $state = ($s.Json.parameter | Where-Object name -eq "state").valueCode
        $last = ($s.Json.parameter | Where-Object name -eq "lastStatus").valueString
        if ($state -eq "scanning") { $sawScanning = $true }
        Log ("  status: {0} {1}" -f $state, $last)

        if ($TestBusy -and $sawScanning -and -not $busyChecked) {
            $busy = Invoke-Fhir POST "/Device/$DeviceId/`$scan" (Scan-Body $ScanType $Frame) -TimeoutSec 30
            Check "Second `$scan while scanning returns 409" ($busy.Status -eq 409) (Outcome-Text $busy.Json)
            $busyChecked = $true
        }
        if ($TestCancel -and -not $cancelSent -and ((Get-Date) - $started).TotalSeconds -ge $CancelAfterSeconds) {
            $c = Invoke-Fhir POST "/Device/$DeviceId/`$cancel" -TimeoutSec 30
            Check "POST `$cancel during scan returns 202" ($c.Status -eq 202) (Outcome-Text $c.Json)
            $cancelSent = $true
        }
    }
    $res = Receive-Job $job; Remove-Job $job
    Check "`$status reported 'scanning' during the scan" $sawScanning ""
    $json = $null; try { $json = $res.Raw | ConvertFrom-Json } catch { }
    Set-Content -Path (Join-Path $OutDir "scan_response.json") -Value ($res.Raw -replace '"data":\s*"[^"]{200,}"', '"data": "<base64 omitted>"')

    if ($TestCancel) {
        Check "Cancelled scan returns 409" ($res.Status -eq 409) (Outcome-Text $json)
    } else {
        Check "`$scan returns 200" ($res.Status -eq 200) "status $($res.Status): $(Outcome-Text $json)"
        if ($res.Status -eq 200) {
            $bin = $json.entry | Where-Object { $_.resource.resourceType -eq "Binary" } | Select-Object -First 1
            $expectedType = if ($Format -eq "ply") { "application/ply" } else { "model/stl" }
            Check "Bundle has Binary $expectedType" ($null -ne $bin -and $bin.resource.contentType -eq $expectedType) ""
            if ($bin) { Save-Model $bin.resource $ScanType }
        }
    }
}

if ($RunScan -and $Async) {
    Log "Starting async scan: scanType=$ScanType frame=$(if ($Frame) { $Frame } else { '(default)' }) format=$Format"
    $kick = Invoke-Fhir POST "/Device/$DeviceId/`$scan" (Scan-Body $ScanType $Frame) -TimeoutSec 30 -Headers @{ Prefer = "respond-async" }
    $statusUrl = Get-Header $kick.Headers "Content-Location"
    Check "Kick-off returns 202 with Content-Location" ($kick.Status -eq 202 -and $statusUrl) "status $($kick.Status), $statusUrl"
    if ($kick.Status -eq 202 -and $statusUrl) {
        if ($TestBusy) {
            $busy = Invoke-Fhir POST "/Device/$DeviceId/`$scan" (Scan-Body $ScanType $Frame) -TimeoutSec 30 -Headers @{ Prefer = "respond-async" }
            Check "Second async kick-off while scanning returns 409" ($busy.Status -eq 409) (Outcome-Text $busy.Json)
        }
        $started = Get-Date
        $saw202 = $false
        while ($true) {
            if ($TestCancel -and ((Get-Date) - $started).TotalSeconds -ge $CancelAfterSeconds) {
                $del = Invoke-Fhir DELETE $statusUrl -TimeoutSec 30
                Check "DELETE status URL returns 202" ($del.Status -eq 202) (Outcome-Text $del.Json)
                Start-Sleep -Seconds 1
                $after = Invoke-Fhir GET $statusUrl -TimeoutSec 30
                Check "Status URL returns 404 after DELETE" ($after.Status -eq 404) ""
                break
            }
            $poll = Invoke-Fhir GET $statusUrl -TimeoutSec 30
            if ($poll.Status -eq 202) {
                $saw202 = $true
                $retry = Get-Header $poll.Headers "Retry-After"
                Log ("  202 X-Progress: {0} (Retry-After {1})" -f (Get-Header $poll.Headers "X-Progress"), $retry)
                Start-Sleep -Seconds ([Math]::Min(5, [Math]::Max(1, [int]("0" + $retry))))
                continue
            }
            Check "Poll returned 202 while scanning" $saw202 ""
            Check "Completed poll returns 200 batch-response" ($poll.Status -eq 200 -and $poll.Json.type -eq "batch-response") "status $($poll.Status)"
            Set-Content -Path (Join-Path $OutDir "async_response.json") -Value ($poll.Raw -replace '"data":\s*"[^"]{200,}"', '"data": "<base64 omitted>"')
            $entry = $poll.Json.entry[0]
            Check "Scan outcome is 200 OK" ($entry.response.status -like "200*") "$($entry.response.status) $(Outcome-Text $entry.response.outcome)"
            if ($entry.resource) {
                $bin = $entry.resource.entry | Where-Object { $_.resource.resourceType -eq "Binary" } | Select-Object -First 1
                if ($bin) { Save-Model $bin.resource "$ScanType-async" }
                (Outcome-Text $entry.resource) | ForEach-Object { Log "  $_" }
            }
            break
        }
    }
}

$results | Format-Table -AutoSize | Out-String | Tee-Object -FilePath (Join-Path $OutDir "summary.txt")
$failed = @($results | Where-Object { -not $_.Passed }).Count
Log ("{0} checks, {1} failed. Log: {2}" -f $results.Count, $failed, $log)
exit $failed
