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

  In simulation mode (OI3DSimulationPly set in scan_config.ini) -RunScan never touches the hardware.
  With real hardware, -RunScan moves the turntable and arm and turns on the laser: confirm the scanner is
  ready (model on the table, door closed, OI3D application closed) before running it.

.EXAMPLE
  .\Test-OI3DApi.ps1                                   # read-only checks
  .\Test-OI3DApi.ps1 -RunScan -ScanType mod -Frame upper
  .\Test-OI3DApi.ps1 -RunScan -TestCancel -CancelAfterSeconds 5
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

function Invoke-Fhir([string]$Method, [string]$Path, [string]$Body = $null, [int]$TimeoutSec = 1800) {
    $uri = "$BaseUrl$Path"
    $p = @{ Uri = $uri; Method = $Method; TimeoutSec = $TimeoutSec; UseBasicParsing = $true
            Headers = @{ Accept = "application/fhir+json" } }
    if ($Body) { $p.Body = $Body; $p.ContentType = "application/fhir+json" }
    try {
        $r = Invoke-WebRequest @p
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Json = ($r.Content | ConvertFrom-Json); Raw = $r.Content }
    } catch {
        # Windows PowerShell 5.1 (WebException) and PowerShell 7 (HttpResponseException) both put the body in ErrorDetails
        $resp = $_.Exception.Response
        if ($null -eq $resp) { throw }
        $content = $_.ErrorDetails.Message
        $json = $null; try { $json = $content | ConvertFrom-Json } catch { }
        return [pscustomobject]@{ Status = [int]$resp.StatusCode; Json = $json; Raw = $content }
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

function Scan-Body([string]$type, [string]$frame) {
    $params = @(@{ name = "scanType"; valueCode = $type })
    if ($frame) { $params += @{ name = "frame"; valueCode = $frame } }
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
if ($RunScan) {
    Log "Starting scan: scanType=$ScanType frame=$(if ($Frame) { $Frame } else { '(default)' })"
    $body = Scan-Body $ScanType $Frame
    $job = Start-Job -ScriptBlock {
        param($uri, $body)
        try {
            $r = Invoke-WebRequest -Uri $uri -Method POST -Body $body -ContentType "application/fhir+json" -TimeoutSec 1800 -UseBasicParsing
            [pscustomobject]@{ Status = [int]$r.StatusCode; Raw = $r.Content }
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
            Check "Bundle has Binary model/stl" ($null -ne $bin -and $bin.resource.contentType -eq "model/stl") ""
            if ($bin) {
                $bytes = [Convert]::FromBase64String($bin.resource.data)
                $stl = Join-Path $OutDir ("scan_{0}.stl" -f $ScanType)
                [IO.File]::WriteAllBytes($stl, $bytes)
                $faces = [BitConverter]::ToUInt32($bytes, 80)
                Check "STL size matches its face count" ($bytes.Length -eq 84 + 50 * $faces) "$faces faces, $($bytes.Length) bytes -> $stl"
            }
        }
    }
}

$results | Format-Table -AutoSize | Out-String | Tee-Object -FilePath (Join-Path $OutDir "summary.txt")
$failed = @($results | Where-Object { -not $_.Passed }).Count
Log ("{0} checks, {1} failed. Log: {2}" -f $results.Count, $failed, $log)
exit $failed
