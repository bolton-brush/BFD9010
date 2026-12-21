namespace BFD9010.Scanner.OI3D;

/// <summary>Scan programs of the vendor FastModelScan script that this driver exposes.</summary>
public enum OI3DScanType
{
    /// <summary>"mod": single trimmed model (OI3D "Upper/Lower Trimmed Model"). Verified on hardware.</summary>
    Mod,
    /// <summary>"articulated": both models in occlusion (OI3D "Models in CO"). Verified on hardware.</summary>
    Articulated,
    /// <summary>"modbaseless": baseless model. Same script path as Mod plus base cropping; not yet tested on hardware.</summary>
    ModBaseless,
}

/// <summary>Coordinate frame of the returned mesh.</summary>
public enum OI3DFrame
{
    /// <summary>Scanner frame, exactly as produced by the vendor post-processing (S.ply).</summary>
    Scanner,
    /// <summary>Frame OI3D uses when it saves an upper model.</summary>
    Upper,
    /// <summary>Frame OI3D uses when it saves a lower model.</summary>
    Lower,
    /// <summary>Frame OI3D uses when it saves "Models in CO".</summary>
    CO,
}

/// <summary>File format of the model returned by the API.</summary>
public enum OI3DOutputFormat
{
    /// <summary>Binary STL (geometry only; scan metadata in the 80-byte header, abbreviated).</summary>
    Stl,
    /// <summary>Binary PLY with per-vertex colour; scan metadata as "comment" lines in the header.</summary>
    Ply,
}

public static class OI3DScanTypeExtensions
{
    public static string ToScriptName(this OI3DScanType type) => type switch
    {
        OI3DScanType.Mod => "mod",
        OI3DScanType.Articulated => "articulated",
        OI3DScanType.ModBaseless => "modbaseless",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static bool TryParseScanType(string? value, out OI3DScanType type)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "mod": type = OI3DScanType.Mod; return true;
            case "articulated": type = OI3DScanType.Articulated; return true;
            case "modbaseless": type = OI3DScanType.ModBaseless; return true;
            default: type = OI3DScanType.Mod; return false;
        }
    }

    public static bool TryParseFrame(string? value, out OI3DFrame frame)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "none":
            case "scanner": frame = OI3DFrame.Scanner; return true;
            case "upper": frame = OI3DFrame.Upper; return true;
            case "lower": frame = OI3DFrame.Lower; return true;
            case "co": frame = OI3DFrame.CO; return true;
            default: frame = OI3DFrame.Scanner; return false;
        }
    }

    public static bool TryParseFormat(string? value, out OI3DOutputFormat format)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "stl":
            case "model/stl": format = OI3DOutputFormat.Stl; return true;
            case "ply":
            case "application/ply": format = OI3DOutputFormat.Ply; return true;
            default: format = OI3DOutputFormat.Stl; return false;
        }
    }

    /// <summary>MIME type used for the FHIR Binary.contentType.</summary>
    public static string ContentType(this OI3DOutputFormat format) =>
        format == OI3DOutputFormat.Ply ? "application/ply" : "model/stl";

    /// <summary>Default output frame: CO frame for articulated scans, scanner frame otherwise.</summary>
    public static OI3DFrame DefaultFrame(this OI3DScanType type) =>
        type == OI3DScanType.Articulated ? OI3DFrame.CO : OI3DFrame.Scanner;
}

/// <summary>Settings for the Ortho Insight 3D scanner driver.</summary>
public sealed class OI3DOptions
{
    /// <summary>VID/PID of the scanner control board, as used by the vendor scripts.</summary>
    public const string ScannerVidPid = "0x040395C0";

    /// <summary>Path of the vendor entry script inside the OI3D Cygwin installation (/approot is mounted by OI3D's Cygwin).</summary>
    public const string VendorScriptPath = "/approot/OI3DScanner/ScanOperation.sh";

    /// <summary>Ortho Insight 3D installation directory. OI3D must be installed; its GUI is not used.</summary>
    public string InstallPath { get; set; } = @"C:\Program Files (x86)\Ortho Insight 3D";

    /// <summary>Directory where every scan gets its own sub-folder (raw vendor output + converted STL/PLY).</summary>
    public string OutputPath { get; set; } = @"~\Desktop\OI3DScans";

    /// <summary>Scan program used when the $scan request does not specify one.</summary>
    public OI3DScanType DefaultScanType { get; set; } = OI3DScanType.Mod;

    /// <summary>Laser exposure passed to the vendor script (value OI3D uses: 0.003).</summary>
    public string LaserExposure { get; set; } = "0.003";

    /// <summary>Quality level 1-3 passed to the vendor script (value OI3D uses: 3).</summary>
    public int Quality { get; set; } = 3;

    /// <summary>Overall time limit for one scan; after it the scan is cancelled and the process tree killed.</summary>
    public TimeSpan ScanTimeout { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>
    /// When set, no hardware is used: scans are simulated by replaying the vendor message sequence and
    /// returning this PLY file (for example an S.ply from an earlier real scan).
    /// </summary>
    public string? SimulationPlyPath { get; set; }

    public bool IsSimulation => !string.IsNullOrWhiteSpace(SimulationPlyPath);

    public string ScannerDirectory => Path.Combine(InstallPath, "OI3DScanner");

    public string BashPath => Path.Combine(InstallPath, "cygwin", "bin", "bash.exe");

    /// <summary>Expands %VARS% and a leading ~ the same way ScanConfig does.</summary>
    public static string ExpandPath(string path)
    {
        string p = Environment.ExpandEnvironmentVariables(path.Trim());
        if (p.StartsWith('~'))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            p = Path.Combine(home, p.Length == 1 ? string.Empty : p.Substring(1).TrimStart('\\', '/'));
        }
        return Path.GetFullPath(p);
    }
}
