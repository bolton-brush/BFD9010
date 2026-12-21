using System.Collections.Concurrent;
using BFD9010.Scanner.OI3D;
using Microsoft.Extensions.Logging;

// Ortho Insight 3D desktop scanner service: device info, one scan at a time, cancel, progress.
namespace BFD9010.FhirApi.Services;

public class OI3DScannerService : IScannerStatusSource
{
    private readonly ILogger<OI3DScannerService> _logger;
    private readonly OI3DOptions _options;
    private readonly OI3DScanner _scanner;
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly object _statusLock = new();
    private CancellationTokenSource? _currentScan;
    private ScannerStatus _currentStatus = ScannerStatus.Initializing;

    public OI3DScannerService(ILogger<OI3DScannerService> logger, OI3DOptions options)
    {
        _logger = logger;
        _options = options;
        _scanner = new OI3DScanner(options, logger: logger);
        _scanner.Progress += line =>
        {
            LastMessage = line;
            if (line.StartsWith("Status ", StringComparison.Ordinal))
            {
                LastStatusText = line.Substring(7);
                StatusChanged?.Invoke(_currentStatus, LastStatusText);
            }
        };
    }

    public OI3DOptions Options => _options;
    public OI3DDeviceInfo? DeviceInfo { get; private set; }
    public bool IsInitialized => DeviceInfo != null;
    public bool IsScanning => _currentScan != null;
    public DateTime? ScanStartedAt { get; private set; }
    public OI3DScanType? CurrentScanType { get; private set; }
    public string? LastMessage { get; private set; }
    public string? LastStatusText { get; private set; }
    public OI3DScanResult? LastResult { get; private set; }

    public ScannerStatus CurrentStatus { get { lock (_statusLock) return _currentStatus; } }

    public event Action<ScannerStatus, string?>? StatusChanged;

    /// <summary>Reads device identity and calibration state (read-only commands only).</summary>
    public async Task<bool> InitializeAsync()
    {
        UpdateStatus(ScannerStatus.Initializing, "Reading Ortho Insight 3D scanner information...");
        try
        {
            DeviceInfo = await OI3DDeviceQuery.ReadAsync(_options);
            _logger.LogInformation("OI3D scanner ready: serial {Serial}, firmware {Firmware}, calibration verified {Verified}",
                DeviceInfo.SerialNumber, DeviceInfo.MainboardFirmware, DeviceInfo.CalibrationVerified);
            UpdateStatus(ScannerStatus.Ready, DeviceInfo.Simulated ? "Simulation mode (no hardware)" : "Scanner ready");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OI3D scanner information could not be read");
            UpdateStatus(ScannerStatus.Error, ex.Message);
            return false;
        }
    }

    /// <summary>Runs one scan and waits for it. Returns null if another scan is already running.</summary>
    public async Task<OI3DScanResult?> ScanAsync(OI3DScanRequest request)
    {
        if (!await _scanLock.WaitAsync(0)) return null;
        return await RunLockedAsync(request);
    }

    // ---- asynchronous scans (FHIR async request pattern) ----

    private const int MaxJobs = 20;
    private readonly ConcurrentDictionary<string, OI3DScanJob> _jobs = new();

    /// <summary>Starts a scan in the background. Returns null if another scan is already running.</summary>
    public OI3DScanJob? StartJob(OI3DScanRequest request)
    {
        if (!_scanLock.Wait(0)) return null;
        var job = new OI3DScanJob(Guid.NewGuid().ToString("N"), request);
        _jobs[job.Id] = job;
        PruneJobs();
        job.Task = Task.Run(() => RunLockedAsync(request));
        return job;
    }

    /// <summary>Returns the job, or null if it does not exist or was deleted.</summary>
    public OI3DScanJob? GetJob(string id) => _jobs.TryGetValue(id, out OI3DScanJob? job) ? job : null;

    /// <summary>Deletes a job; a running scan is cancelled. Returns false if the job does not exist.</summary>
    public bool DeleteJob(string id)
    {
        if (!_jobs.TryRemove(id, out OI3DScanJob? job)) return false;
        if (!job.IsCompleted) RequestCancel();
        return true;
    }

    private void PruneJobs()
    {
        foreach (OI3DScanJob old in _jobs.Values.Where(j => j.IsCompleted).OrderBy(j => j.Created).SkipLast(MaxJobs - 1).ToList())
        {
            _jobs.TryRemove(old.Id, out _);
        }
    }

    /// <summary>Runs a scan; the caller must hold _scanLock, which is released here.</summary>
    private async Task<OI3DScanResult> RunLockedAsync(OI3DScanRequest request)
    {
        try
        {
            if (!IsInitialized) await InitializeAsync();
            AddDeviceMetadata(request);
            _currentScan = new CancellationTokenSource();
            ScanStartedAt = DateTime.Now;
            CurrentScanType = request.ScanType;
            LastMessage = null;
            LastStatusText = null;
            UpdateStatus(ScannerStatus.Scanning, $"Scanning ({request.ScanType.ToScriptName()})...");

            OI3DScanResult result = await _scanner.ScanAsync(request, _currentScan.Token);
            LastResult = result;
            if (result.Success)
            {
                _logger.LogInformation("OI3D scan finished: {Vertices} vertices, {Faces} faces, {Folder}", result.Vertices, result.Faces, result.Folder);
                UpdateStatus(ScannerStatus.Ready, "Scan completed");
            }
            else if (result.Cancelled)
            {
                UpdateStatus(ScannerStatus.Ready, result.Error);
            }
            else
            {
                _logger.LogError("OI3D scan failed: {Error}", result.Error);
                UpdateStatus(ScannerStatus.Error, result.Error);
            }
            return result;
        }
        finally
        {
            _currentScan?.Dispose();
            _currentScan = null;
            _scanLock.Release();
        }
    }

    /// <summary>Requests cancellation of the running scan (vendor behaviour: motors and laser are powered off at once).</summary>
    public bool RequestCancel()
    {
        CancellationTokenSource? cts = _currentScan;
        if (cts == null) return false;
        try { cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        _logger.LogWarning("OI3D scan cancel requested");
        return true;
    }

    // Scanner identity and calibration go into the PLY/STL headers, so the model file itself says where it came from.
    private void AddDeviceMetadata(OI3DScanRequest request)
    {
        if (DeviceInfo is not OI3DDeviceInfo d || request.Metadata.Any(kv => kv.Key == "scanner_serial")) return;
        request.Metadata.Add(new("scanner", "Ortho Insight 3D (MotionView)"));
        request.Metadata.Add(new("scanner_serial", d.SerialNumber));
        request.Metadata.Add(new("scanner_firmware", d.MainboardFirmware));
        request.Metadata.Add(new("camera_serial", d.CameraSerial));
        request.Metadata.Add(new("calibration", d.HasPreciseCalibration
            ? $"{d.PreciseCalibrationTimestamp} ({d.PreciseCalibrationTemperature} C), verified={(d.CalibrationVerified ? "yes" : "no")}"
            : "missing"));
    }

    private void UpdateStatus(ScannerStatus status, string? details)
    {
        lock (_statusLock) _currentStatus = status;
        StatusChanged?.Invoke(status, details);
    }
}

/// <summary>A scan started with the FHIR async pattern (Prefer: respond-async).</summary>
public sealed class OI3DScanJob
{
    public OI3DScanJob(string id, OI3DScanRequest request)
    {
        Id = id;
        Request = request;
    }

    public string Id { get; }
    public OI3DScanRequest Request { get; }
    public DateTime Created { get; } = DateTime.Now;
    public Task<OI3DScanResult>? Task { get; internal set; }
    public bool IsCompleted => Task?.IsCompleted == true;
}
