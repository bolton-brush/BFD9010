# Ortho Insight 3D scanner support (issue #28)

BFD9010 can drive the MotionView **Ortho Insight 3D** (OI3D) desktop model scanner through the same FHIR API that
it offers for the Vidar film scanner. BFD9000 (or any FHIR client) starts a scan with `POST /Device/{id}/$scan` and
gets the 3D model back as an STL in a `Binary` resource. The OI3D application window is not used.

## How it works

The driver runs the vendor's own scan pipeline. This is the program chain OI3D itself uses, verified on hardware with
OI3D 7.8.1955:

```
BFD9010 (named-pipe host, replaces the OI3D GUI)
  └─ <OI3D>\cygwin\bin\bash.exe --login -i /approot/OI3DScanner/ScanOperation.sh <PIPE> -scan auto <type> 0 <laser> <quality> S.ply S.bnpts S.txt
       └─ ScanOperationMain / FastModelScan → MotorTest, CaptureMovingCloud (hardware) → PoissonRecon etc. (offline)
```

The scan script reports progress over a named pipe that BFD9010 owns, one line per message. BFD9010 answers the
point-cloud preview prompt with `Continue` and treats `FailureCode` and `Terminate` as the result of the scan.
It cancels a scan by writing `Cancel` to the script's cancel pipe; this is what the OI3D Cancel button does.

BFD9010 sends only these commands to the device:

| When | Command | Effect |
|---|---|---|
| Startup (`GET /Device`) | `MotorTest -dumpserials`, `-raw 11`, `-raw 10`, `-readrom`, `-readnvram`, `DataPacker --unpack` | Read-only: USB enumeration, product ID, firmware, ROM/NVRAM identity and calibration |
| `$scan` | the vendor scan script above | Moves the turntable and arm, turns on the laser, captures the model |
| `$cancel` | `Cancel` on the script's cancel pipe | The vendor script powers off motors and laser immediately |

BFD9010 never calibrates, writes NVRAM, flashes firmware or runs the vendor's drive tests. Calibration stays in the
OI3D application.

## Lab PC requirements

* Windows with Ortho Insight 3D installed. The driver uses `OI3DScanner\`, the bundled `cygwin\`, and the FTDI and
  PixeLINK drivers from the OI3D installer. A valid OI3D licence for that PC is the lab's responsibility.
* The scanner has been calibrated in OI3D. The NVRAM must hold a verified precise calibration; `GET /Device` shows
  this.
* **The OI3D application must be closed.** Only one program can own the scanner. BFD9010 refuses to scan while
  `OI3DFull.exe`/`OIFull.exe` are running.
* BFD9010 is built for x86, like the Vidar build.

## Configuration (`scan_config.ini`)

**On a lab PC with OI3D installed, no configuration is needed.** BFD9010 creates `scan_config.ini` next to the exe on
first start with `ScannerType = Auto`. Auto selects OI3D when `OI3DScanner\MotorTest.exe` exists under
`OI3DInstallPath` (the OI3D default install folder), and Vidar otherwise. Users who download BFD9010 into their own
profile (for example, a new download per student login) just unzip and start `bfd9010.exe`.

```ini
[Scanner]
ScannerType = Auto
OI3DInstallPath = C:\Program Files (x86)\Ortho Insight 3D
OI3DOutputPath = ~\Desktop\OI3DScans
OI3DDefaultScanType = mod
OI3DLaserExposure = 0.003
OI3DQuality = 3
OI3DScanTimeoutMinutes = 25
OI3DSimulationPly =
```

* `ScannerType = Auto` (the default) picks OI3D or Vidar as above. A simulation PLY (below) also selects OI3D.
  `ScannerType = OI3D` or `ScannerType = Vidar` forces the choice, for example on a PC that has both. On a Vidar PC
  without OI3D, Auto keeps the existing Vidar behaviour unchanged.
* `OI3DOutputPath` gets one folder per scan, `yyyyMMdd-HHmmss_<type>`. Each folder holds:
  * the vendor output `S.ply`, `S.bnpts` and `S.txt`, kept unchanged;
  * `session.log`, a transcript of every pipe message;
  * `script_console.log`;
  * the converted `scan_<type>_<frame>.ply` and `.stl`.
* `OI3DLaserExposure` (0.003) and `OI3DQuality` (3) are the values OI3D itself uses.
* `OI3DSimulationPly`: set this to the path of a PLY from an earlier scan, for example a `S.ply` from a scan folder.
  This turns on **simulation mode**: no hardware is accessed, `GET /Device` reports a simulated device, and `$scan`
  replays the recorded pipe message sequence and returns that PLY. Use simulation mode to test BFD9000 integration on
  any PC.

## API

Routes are the same as for the Vidar scanner. `{id}` is not checked; BFD9000 uses `scanner-001` by default.

### `GET /Device/{id}`

Returns a FHIR `Device` with the following fields:

* serial number and mainboard firmware;
* properties: camera serial, manufacture date, precise calibration timestamp/temperature, calibration verified, and
  `Output format = model/stl`;
* `Mode = SIMULATION` in simulation mode.

Returns `503` if the scanner could not be read: it is off, in use, or OI3D is running.

### `POST /Device/{id}/$scan`

The body is optional. It is a FHIR `Parameters` resource; query parameters `?scanType=…&frame=…&format=…` also work.

```json
{ "resourceType": "Parameters",
  "parameter": [ { "name": "scanType", "valueCode": "mod" },
                 { "name": "frame",    "valueCode": "upper" },
                 { "name": "format",   "valueCode": "stl" } ] }
```

| scanType | OI3D menu item |
|---|---|
| `mod` (default) | Upper model / Lower model (trimmed). The vendor pipeline is identical for upper and lower. |
| `articulated` | Models in CO (occlusion) |
| `modbaseless` | Model without base |

Impression and wax-bite scans are not supported. They need interactive steps such as the door prompt and frame
preview; if the script asks for one of those, the driver cancels the scan.

`format` selects the file returned in the `Binary`:

* `stl` (default): binary STL, `contentType: model/stl`. Geometry only.
* `ply`: binary PLY, `contentType: application/ply`. Keeps the per-vertex colour from the scanner.

Both files are always written to the scan folder.

`frame` sets the **coordinate system** (orientation and origin) of the returned model; it is not a file format:

* `scanner` (raw scanner coordinates) is the default for `mod`.
* `co` is the default for `articulated`.
* `upper` and `lower` rotate and centre the model the way OI3D does when it saves the model. The rotations and the
  x/z centring match OI3D exactly. The vertical offset used for upper and lower was fitted on one sample (to within
  0.0001 mm); for CO it is exact.

A scan takes about 2–4 minutes for `mod` and longer for `articulated`. Clients should use the **asynchronous** form
(next section). Without the `Prefer: respond-async` header the call is **synchronous**: it returns when the scan is
finished, and the client needs an HTTP timeout of at least `OI3DScanTimeoutMinutes`. The synchronous form has the
same response shape as the Vidar scanner.

Synchronous responses:

| Status | Body |
|---|---|
| 200 | `Bundle` (collection): `Binary` (base64 STL or PLY) + `OperationOutcome` (information: summary, then one issue per metadata entry, see below) |
| 400 | invalid `scanType`/`frame`/`format`; the scanner is not started |
| 409 | another scan is running, or the scan was cancelled |
| 500 | scan failed. The OperationOutcome text gives the vendor failure: disk space, camera, scanner not found, no data, missing calibration |

### Asynchronous scan (FHIR async request pattern)

BFD9010 follows the FHIR R5 [asynchronous request pattern](https://hl7.org/fhir/R5/async-bundle.html):

1. **Kick-off**: `POST /Device/{id}/$scan` with header `Prefer: respond-async` and the same body as above.
   * `202 Accepted`, header `Content-Location: http://localhost:5000/async/{jobId}`, body an informational
     `OperationOutcome`. The scan is running.
   * `400` for invalid parameters, `409` if another scan is running. The scanner is not started.
2. **Poll**: `GET {Content-Location}`.
   * `202 Accepted` while scanning. Headers `X-Progress` (the vendor status line, for example "Building mesh...")
     and `Retry-After: 5` (seconds).
   * `200 OK` when the scan has ended, successfully or not. The body is a `Bundle` of type `batch-response` with one
     entry:
     * success: `entry[0].response.status = "200 OK"` and `entry[0].resource` = the same collection Bundle as the
       synchronous 200 response (`Binary` + `OperationOutcome`);
     * failure or cancel: `entry[0].response.status = "500 Internal Server Error"` or `"409 Conflict"`, and
       `entry[0].response.outcome` = the `OperationOutcome` with the reason.
   * `404` for an unknown or deleted job. The last 20 finished jobs are kept until BFD9010 restarts.
3. **Cancel**: `DELETE {Content-Location}` returns `202`. A running scan is cancelled (motors and laser stop at once;
   the turntable is not returned to its start angle). Later polls of that URL return `404`.

`Content-Location`, `X-Progress` and `Retry-After` are exposed through CORS, so a browser client can read them.

### Scan metadata

Scan metadata travels in the model file and in the FHIR response; no other file format is involved.

* **PLY**: one `comment key: value` header line per entry, after the `format` line.
* **STL**: the 80-byte header holds a short form: `BFD9010 OI3D <scanType> <frame> <scan time UTC> mm SN <serial>`.
* **FHIR**: the `OperationOutcome` in the result Bundle lists every entry as an informational issue, `key: value`.

| key | value |
|---|---|
| `bfd9010_version` | BFD9010 version |
| `scan_time_utc` | start of the scan, ISO 8601 UTC |
| `scan_type`, `frame` | as requested (or defaulted) |
| `units` | `mm` |
| `laser_exposure`, `quality` | vendor scan settings |
| `scanner`, `scanner_serial`, `scanner_firmware`, `camera_serial` | scanner identity read from the device ROM |
| `calibration` | precise calibration timestamp and temperature, and whether it is verified |
| `simulated` | `true` in simulation mode only |

### `GET /Device/{id}/$status`

Returns `Parameters` with these values:

* `state`: `scanning` / `ready` / `error` / `initializing`;
* `scanType` and `elapsedSeconds` while scanning;
* `lastStatus`: the vendor's status line, for example "Building mesh...";
* `lastResult`.

This describes the scanner, not a job. Clients using the asynchronous form get progress from the job's status URL.

### `POST /Device/{id}/$cancel`

Cancels whatever scan is running, for clients of the synchronous form. Async clients use `DELETE` on the status URL.

* `202`: cancel sent. The scanner stops motors and laser at once. **The turntable is not returned to its start
  angle**; turn it back by hand or run another scan. `$scan` then returns 409.
* `409`: no scan is running.

### `POST /Device/{id}/$calibrate`, `$eject`

`501 not-supported`. Calibrate in the OI3D application.

## Connecting BFD9000

The frontend reads `Binary` → `File`. To accept OI3D models it needs the following changes:

1. Map `model/stl` to `.stl` (and `application/ply` to `.ply` if PLY is used) in `binaryToFile`; today it only maps
   `image/png`. Skip image resizing for models.
2. Send `scanType` (and optionally `frame`, `format`) in the `$scan` body. Use `frame = upper` / `lower` / `co` when
   the model should be stored in the same orientation as OI3D's own models.
3. Use the asynchronous form: send `Prefer: respond-async`, poll the `Content-Location` URL (honour `Retry-After`,
   show `X-Progress`), take the result from `entry[0]` of the `batch-response` Bundle, and offer cancel with `DELETE`.
4. The backend already accepts STL uploads.

The device ID (`SCANNER_DEVICE_ID`) and base URL (`SCANNER_API_BASE`, `http://localhost:5000`) do not change. CORS is
configured with `CorsOrigin` as before.

## Testing

### Unit tests (no hardware)

```bat
dotnet test BFD9010\BFD9010.sln
```

`OI3DTests` covers the following:

* PLY parsing and conversion, STL layout and the OI3D frames;
* parameter parsing and the config keys;
* the full pipe protocol against `SimulatedScriptLauncher`: success, vendor failure code, cancel, and a script that
  exits without `Terminate`;
* metadata in the PLY/STL headers, and the async job lifecycle (completion Bundle, one scan at a time, cancel by
  delete).

### API test in simulation mode (no hardware)

1. In `scan_config.ini`, set `OI3DSimulationPly = <path of an earlier S.ply>` (with `ScannerType = Auto` or `OI3D`).
2. Start BFD9010 (GUI, or CLI → `F`).
3. Run the API checks:

```powershell
BFD9010\tools\Test-OI3DApi.ps1                       # read-only checks
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -Frame upper  # simulated scan, saves the STL
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -TestBusy
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -TestCancel -CancelAfterSeconds 2
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -Async -Format ply           # async pattern, PLY with metadata comments
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -Async -TestBusy
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -Async -TestCancel -CancelAfterSeconds 2
```

### API test with the scanner (lab PC)

Clear `OI3DSimulationPly`, close OI3D, then work through this list:

1. Run the read-only check `Test-OI3DApi.ps1` without `-RunScan`. It only reads identity and calibration, and nothing
   moves. Confirm that the serial number and "Calibration verified = yes" are shown.
2. **Before any scan**: put the model on the table, close the door, and keep clear of the scanner.
   `-RunScan` moves the table and arm and turns on the laser.
3. Run `Test-OI3DApi.ps1 -RunScan -ScanType mod -Frame upper`. Open the saved STL and compare it with the same model
   scanned and saved in OI3D.
4. Run `Test-OI3DApi.ps1 -RunScan -Async -ScanType articulated -Format ply`.
5. Optionally run `Test-OI3DApi.ps1 -RunScan -TestCancel -CancelAfterSeconds 5`. Return the turntable afterwards.

### Manual API checks (no script)

Some managed PCs only run signed PowerShell scripts, so `Test-OI3DApi.ps1` is refused even with
`-ExecutionPolicy Bypass`. Commands typed at the prompt are not affected. First try `Unblock-File .\Test-OI3DApi.ps1`;
if the script is still refused, paste the commands below **one line at a time** (press Enter after each line). They
work in Windows PowerShell 5.1.

Windows PowerShell 5.1 returns `application/fhir+json` bodies from `Invoke-WebRequest` as bytes, so
`$r.Content | ConvertFrom-Json` gives nothing. Use `Invoke-RestMethod` to read JSON, as below.

Read-only, nothing moves:

```powershell
Invoke-RestMethod http://localhost:5000/Device/scanner-001 | ConvertTo-Json -Depth 8
Invoke-RestMethod 'http://localhost:5000/Device/scanner-001/$status' | ConvertTo-Json -Depth 8
```

Asynchronous scan. **The first line starts the scanner**: model on the table, door closed, hands clear, OI3D closed.
It should print `202` and the status URL:

```powershell
$body = '{"resourceType":"Parameters","parameter":[{"name":"scanType","valueCode":"mod"},{"name":"frame","valueCode":"upper"}]}'; $r = Invoke-WebRequest 'http://localhost:5000/Device/scanner-001/$scan' -Method POST -Body $body -ContentType 'application/fhir+json' -Headers @{Prefer='respond-async'} -UseBasicParsing; $r.StatusCode; $url = $r.Headers['Content-Location']; $url
```

Poll every 5 seconds until the scan has ended. It prints `202 <progress>` lines, then `200`:

```powershell
do { Start-Sleep 5; $p = Invoke-WebRequest $url -UseBasicParsing; "$($p.StatusCode)  $($p.Headers['X-Progress'])" } while ($p.StatusCode -eq 202)
```

Read the result (the job is kept, so this does not scan again):

```powershell
$j = Invoke-RestMethod $url
$j.entry[0].response.status
[IO.File]::WriteAllBytes("$HOME\Desktop\bfd9010_scan.stl", [Convert]::FromBase64String($j.entry[0].resource.entry[0].resource.data))
$j.entry[0].resource.entry[1].resource.issue | % { $_.details.text }
```

The second line should print `200 OK`. The last line lists the summary and the scan metadata. The same files are in the
scan folder under `OI3DOutputPath`.

To cancel a running scan (from any PowerShell window; paste the status URL in place of `$url` if it is a new window):

```powershell
Invoke-WebRequest $url -Method DELETE -UseBasicParsing
```

For other scan types, change `"mod"`/`"upper"` in `$body`, for example `"articulated"` with frame `"co"`. Add
`,{"name":"format","valueCode":"ply"}` inside the `parameter` list to get the PLY with colours.

First verified on the lab PC on 2026-12-07: an asynchronous `mod`/`upper` scan returned `200 OK` with the full
metadata, and the STL was a closed, consistently oriented mesh of about 210,000 triangles.

## Known limitations

* One scan at a time, and only while OI3D is closed.
* No `.oi3d` file is written. By design, everything a client needs is in the PLY/STL header or the FHIR response.
* After a cancel, the turntable stays at its last angle.
* The upper/lower vertical offset is fitted on one sample (see `frame` above).
