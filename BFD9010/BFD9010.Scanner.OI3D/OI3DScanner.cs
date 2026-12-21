using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace BFD9010.Scanner.OI3D;

public sealed class OI3DScanRequest
{
    public OI3DScanType ScanType { get; set; } = OI3DScanType.Mod;
    /// <summary>Output frame; null = default for the scan type.</summary>
    public OI3DFrame? Frame { get; set; }
    /// <summary>Format of the model returned to the client. Both STL and PLY are always written to the scan folder.</summary>
    public OI3DOutputFormat Format { get; set; } = OI3DOutputFormat.Stl;
    /// <summary>Extra metadata (scanner identity, calibration) written into the PLY header comments.</summary>
    public List<KeyValuePair<string, string>> Metadata { get; } = new();
}

public sealed class OI3DScanResult
{
    public bool Success { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public int? FailureCode { get; set; }
    public string Folder { get; set; } = string.Empty;
    public OI3DScanType ScanType { get; set; }
    public OI3DFrame Frame { get; set; }
    public string? PlyPath { get; set; }
    public string? StlPath { get; set; }
    public byte[]? Stl { get; set; }
    public byte[]? Ply { get; set; }
    public OI3DOutputFormat Format { get; set; }
    /// <summary>Scan metadata as written into the PLY header (also returned to FHIR clients).</summary>
    public List<KeyValuePair<string, string>> Metadata { get; } = new();
    /// <summary>The model in the requested format.</summary>
    public byte[]? Model => Format == OI3DOutputFormat.Ply ? Ply : Stl;
    public int Vertices { get; set; }
    public int Faces { get; set; }
    public TimeSpan Duration { get; set; }
}

/// <summary>
/// Runs one scan through the vendor scripts (as OI3D does) and converts the result to STL.
/// Only the vendor's normal scan path is used: no firmware, motor-data, register or NVRAM writes and no calibration scan.
/// </summary>
public sealed class OI3DScanner
{
    private readonly OI3DOptions _options;
    private readonly IOI3DScriptLauncher _launcher;
    private readonly ILogger? _logger;

    public OI3DScanner(OI3DOptions options, IOI3DScriptLauncher? launcher = null, ILogger? logger = null)
    {
        _options = options;
        _logger = logger;
        _launcher = launcher ?? (options.IsSimulation
            ? new SimulatedScriptLauncher(options.SimulationPlyPath!)
            : new CygwinScriptLauncher(options));
    }

    /// <summary>Every line the vendor script sends (status text etc.).</summary>
    public event Action<string>? Progress;

    public static bool IsOI3DGuiRunning()
    {
        foreach (string name in new[] { "OI3DFull", "OIFull" })
        {
            Process[] p = Process.GetProcessesByName(name);
            bool running = p.Length > 0;
            foreach (Process x in p) x.Dispose();
            if (running) return true;
        }
        return false;
    }

    public static string DescribeFailureCode(int code) => code switch
    {
        0 => "Success",
        1 => "Not enough free disk space",
        2 => "Camera / capture failure",
        3 => "Scanner not attached or in use",
        4 => "No data acquired: check that an object is on the table and the scanner is calibrated",
        5 => "Scanner calibration missing or not verified",
        _ => $"Vendor failure code {code}",
    };

    public async Task<OI3DScanResult> ScanAsync(OI3DScanRequest request, CancellationToken cancel = default)
    {
        var started = DateTime.Now;
        OI3DFrame frame = request.Frame ?? request.ScanType.DefaultFrame();
        string root = OI3DOptions.ExpandPath(_options.OutputPath);
        string folder = Path.Combine(root, $"{started:yyyyMMdd-HHmmss}_{request.ScanType.ToScriptName()}");
        var result = new OI3DScanResult { Folder = folder, ScanType = request.ScanType, Frame = frame, Format = request.Format };

        if (!_options.IsSimulation)
        {
            if (!File.Exists(_options.BashPath) || !Directory.Exists(_options.ScannerDirectory))
                return Fail(result, started, $"Ortho Insight 3D installation not found at {_options.InstallPath}");
            if (IsOI3DGuiRunning())
                return Fail(result, started, "Ortho Insight 3D is running; close it before scanning from BFD9010.");
        }
        Directory.CreateDirectory(folder);

        string ply = Path.Combine(folder, "S.ply");
        var args = new List<string>
        {
            "-scan", "auto", request.ScanType.ToScriptName(),
            "0",                                   // lamp exposure 0: skip the camera preview step
            _options.LaserExposure,
            _options.Quality.ToString(CultureInfo.InvariantCulture),
            ply, Path.Combine(folder, "S.bnpts"), Path.Combine(folder, "S.txt"),
        };

        var session = new OI3DPipeSession(_launcher, _logger)
        {
            ProcessSweepDirectory = _options.IsSimulation ? null : _options.InstallPath,
        };
        session.MessageReceived += line => Progress?.Invoke(line);
        await File.AppendAllTextAsync(Path.Combine(folder, "session.log"),
            $"{started:o} start {string.Join(' ', args)}{Environment.NewLine}", CancellationToken.None);
        session.MessageReceived += line =>
        {
            try { File.AppendAllText(Path.Combine(folder, "session.log"), $"{DateTime.Now:o} recv {line}{Environment.NewLine}"); } catch { }
        };

        OI3DSessionResult s = await session.RunAsync(args, folder, _options.ScanTimeout, cancel);
        result.FailureCode = s.FailureCode;
        _logger?.LogInformation("OI3D session ended: outcome={Outcome} failure={Failure} killed={Killed}", s.Outcome, s.FailureCode, s.Killed);

        if (s.CancelSent || cancel.IsCancellationRequested)
        {
            result.Cancelled = true;
            return Fail(result, started, s.Outcome == "timeout" ? "Scan timed out and was cancelled" : "Scan cancelled");
        }
        if (s.FailureCode is int code && code != 0) return Fail(result, started, DescribeFailureCode(code));
        if (s.Outcome != "completed" || s.FailureCode != 0 || !File.Exists(ply))
            return Fail(result, started, $"Scan did not complete (outcome {s.Outcome}, failure code {s.FailureCode?.ToString() ?? "none"})");

        PlyMesh mesh = PlyMesh.Read(ply);
        mesh.ApplyFrame(frame);
        string baseName = Path.Combine(folder, $"scan_{request.ScanType.ToScriptName()}_{frame.ToString().ToLowerInvariant()}");
        result.PlyPath = baseName + ".ply";
        result.StlPath = baseName + ".stl";
        string scanTime = started.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        result.Metadata.Add(new("bfd9010_version", typeof(OI3DScanner).Assembly.GetName().Version?.ToString() ?? "unknown"));
        result.Metadata.Add(new("scan_time_utc", scanTime));
        result.Metadata.Add(new("scan_type", request.ScanType.ToScriptName()));
        result.Metadata.Add(new("frame", frame.ToString().ToLowerInvariant()));
        result.Metadata.Add(new("units", "mm"));
        result.Metadata.Add(new("laser_exposure", _options.LaserExposure));
        result.Metadata.Add(new("quality", _options.Quality.ToString(CultureInfo.InvariantCulture)));
        if (_options.IsSimulation) result.Metadata.Add(new("simulated", "true"));
        result.Metadata.AddRange(request.Metadata);

        result.Ply = mesh.ToPly(result.Metadata);
        await File.WriteAllBytesAsync(result.PlyPath, result.Ply, CancellationToken.None);
        string serial = request.Metadata.FirstOrDefault(kv => kv.Key == "scanner_serial").Value ?? "";
        result.Stl = mesh.ToBinaryStl($"BFD9010 OI3D {request.ScanType.ToScriptName()} {frame.ToString().ToLowerInvariant()} {scanTime} mm SN {serial}");
        await File.WriteAllBytesAsync(result.StlPath, result.Stl, CancellationToken.None);
        result.Vertices = mesh.VertexCount;
        result.Faces = mesh.FaceCount;
        result.Success = true;
        result.Duration = DateTime.Now - started;
        return result;
    }

    private static OI3DScanResult Fail(OI3DScanResult r, DateTime started, string error)
    {
        r.Success = false;
        r.Error = error;
        r.Duration = DateTime.Now - started;
        return r;
    }
}
