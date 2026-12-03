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

    /// <summary>Runs one scan. Returns null if another scan is already running.</summary>
    public async Task<OI3DScanResult?> ScanAsync(OI3DScanRequest request)
    {
        if (!await _scanLock.WaitAsync(0)) return null;
        try
        {
            if (!IsInitialized) await InitializeAsync();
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

    private void UpdateStatus(ScannerStatus status, string? details)
    {
        lock (_statusLock) _currentStatus = status;
        StatusChanged?.Invoke(status, details);
    }
}
