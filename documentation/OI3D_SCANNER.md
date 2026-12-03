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

```ini
[Scanner]
ScannerType = OI3D
OI3DInstallPath = C:\Program Files (x86)\Ortho Insight 3D
OI3DOutputPath = ~\Desktop\OI3DScans
OI3DDefaultScanType = mod
OI3DLaserExposure = 0.003
OI3DQuality = 3
OI3DScanTimeoutMinutes = 25
OI3DSimulationPly =
```

* `ScannerType = Vidar` (the default) keeps the existing Vidar behaviour unchanged.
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

The body is optional. It is a FHIR `Parameters` resource; query parameters `?scanType=…&frame=…` also work.

```json
{ "resourceType": "Parameters",
  "parameter": [ { "name": "scanType", "valueCode": "mod" },
                 { "name": "frame",    "valueCode": "upper" } ] }
```

| scanType | OI3D menu item |
|---|---|
| `mod` (default) | Upper model / Lower model (trimmed). The vendor pipeline is identical for upper and lower. |
| `articulated` | Models in CO (occlusion) |
| `modbaseless` | Model without base |

Impression and wax-bite scans are not supported. They need interactive steps such as the door prompt and frame
preview; if the script asks for one of those, the driver cancels the scan.

`frame` sets the coordinate frame of the returned model:

* `scanner` (raw scanner coordinates) is the default for `mod`.
* `co` is the default for `articulated`.
* `upper` and `lower` rotate and centre the model the way OI3D does when it saves the model. The rotations and the
  x/z centring match OI3D exactly. The vertical offset used for upper and lower was fitted on one sample (to within
  0.0001 mm); for CO it is exact.

The call is **synchronous**. It returns when the scan is finished, which takes about 2–4 minutes for `mod` and longer
for `articulated`. Clients need an HTTP timeout of at least `OI3DScanTimeoutMinutes`.

Responses:

| Status | Body |
|---|---|
| 200 | `Bundle` (collection): `Binary` (`contentType: model/stl`, base64 binary STL) + `OperationOutcome` (information: vertices, faces, duration, folder) |
| 400 | invalid `scanType`/`frame`; the scanner is not started |
| 409 | another scan is running, or the scan was cancelled |
| 500 | scan failed. The OperationOutcome text gives the vendor failure: disk space, camera, scanner not found, no data, missing calibration |

### `GET /Device/{id}/$status`

Returns `Parameters` with these values:

* `state`: `scanning` / `ready` / `error` / `initializing`;
* `scanType` and `elapsedSeconds` while scanning;
* `lastStatus`: the vendor's status line, for example "Building mesh...";
* `lastResult`.

BFD9000 can poll this while `$scan` is pending to show progress.

### `POST /Device/{id}/$cancel`

* `202`: cancel sent. The scanner stops motors and laser at once. **The turntable is not returned to its start
  angle**; turn it back by hand or run another scan. `$scan` then returns 409.
* `409`: no scan is running.

### `POST /Device/{id}/$calibrate`, `$eject`

`501 not-supported`. Calibrate in the OI3D application.

## Connecting BFD9000

The frontend reads `Binary` → `File`. To accept OI3D models it needs the following changes:

1. Map `model/stl` to a `.stl` file in `binaryToFile`; today it only maps `image/png`. Skip image resizing for STL.
2. Send `scanType` (and optionally `frame`) in the `$scan` body. Use `frame = upper` / `lower` / `co` when the model
   should be stored in the same frame as OI3D files.
3. Use a long request timeout. Optionally poll `$status` for progress and offer `$cancel`.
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
  exits without `Terminate`.

### API test in simulation mode (no hardware)

1. In `scan_config.ini`, set `ScannerType = OI3D` and `OI3DSimulationPly = <path of an earlier S.ply>`.
2. Start BFD9010 (GUI, or CLI → `F`).
3. Run the API checks:

```powershell
BFD9010\tools\Test-OI3DApi.ps1                       # read-only checks
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -Frame upper  # simulated scan, saves the STL
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -TestBusy
BFD9010\tools\Test-OI3DApi.ps1 -RunScan -TestCancel -CancelAfterSeconds 2
```

### API test with the scanner (lab PC)

Clear `OI3DSimulationPly`, close OI3D, then work through this list:

1. Run the read-only check `Test-OI3DApi.ps1` without `-RunScan`. It only reads identity and calibration, and nothing
   moves. Confirm that the serial number and "Calibration verified = yes" are shown.
2. **Before any scan**: put the model on the table, close the door, and keep clear of the scanner.
   `-RunScan` moves the table and arm and turns on the laser.
3. Run `Test-OI3DApi.ps1 -RunScan -ScanType mod -Frame upper`. Open the saved STL and compare it with the same model
   scanned and saved in OI3D.
4. Run `Test-OI3DApi.ps1 -RunScan -ScanType articulated`.
5. Optionally run `Test-OI3DApi.ps1 -RunScan -TestCancel -CancelAfterSeconds 5`. Return the turntable afterwards.

## Known limitations

* One scan at a time, and only while OI3D is closed.
* The `.oi3d` patient archive is not written yet. The STL/PLY and the vendor output are kept in the scan folder.
* After a cancel, the turntable stays at its last angle.
* The upper/lower vertical offset is fitted on one sample (see `frame` above).
