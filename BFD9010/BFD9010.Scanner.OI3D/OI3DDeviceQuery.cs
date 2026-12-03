using System.Text;

namespace BFD9010.Scanner.OI3D;

/// <summary>Scanner identity and calibration state read from the device.</summary>
public sealed record OI3DDeviceInfo(
    string Port,
    string ProductId,
    string MainboardFirmware,
    string MechanicalId,
    string SerialNumber,
    string CameraType,
    string CameraSerial,
    string ManufactureDate,
    bool HasPreciseCalibration,
    string? PreciseCalibrationTimestamp,
    string? PreciseCalibrationTemperature,
    bool CalibrationVerified,
    bool Simulated);

/// <summary>
/// Read-only device queries, using the vendor tools exactly as the vendor scan script does.
/// Only these commands are sent (verified safe on hardware, they never move, light or write anything):
///   MotorTest -dumpserials (USB enumeration only, the port is not opened),
///   MotorTest &lt;port&gt; 32 -raw 11 (GET_PRODUCT), -raw 10 (GET_VERSION),
///   MotorTest &lt;port&gt; 32 -readrom / -readnvram (ABORT_USER_STORAGE_WRITE_TRANSACTION, GET_USER_STORAGE_SIZE, READ_USER_STORAGE),
///   DataPacker --unpack (offline decoding).
/// </summary>
public static class OI3DDeviceQuery
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(20);

    public static OI3DDeviceInfo Simulated() => new(
        "SIMULATED", "8", "2.2.1", "8", "SIMULATED", "1", "SIMULATED", "n/a", true, "n/a", "n/a", true, true);

    public static async Task<OI3DDeviceInfo> ReadAsync(OI3DOptions options, CancellationToken cancellationToken = default)
    {
        if (options.IsSimulation) return Simulated();
        string dir = options.ScannerDirectory;
        string motorTest = Path.Combine(dir, "MotorTest.exe");
        string dataPacker = Path.Combine(dir, "DataPacker.exe");
        if (!File.Exists(motorTest)) throw new FileNotFoundException("Ortho Insight 3D scanner tools not found (is OI3D installed?)", motorTest);
        if (OI3DScanner.IsOI3DGuiRunning()) throw new InvalidOperationException("Ortho Insight 3D is running; close it so BFD9010 can use the scanner.");

        string[] ports = Lines(await Run(motorTest, new[] { "-dumpserials", OI3DOptions.ScannerVidPid }, null));
        if (ports.Length != 1) throw new InvalidOperationException($"Expected exactly one Ortho Insight 3D scanner, found {ports.Length}.");
        string port = ports[0];

        string product = Text(await Run(motorTest, new[] { port, "32", "-raw", "11" }, null));
        string firmware = Text(await Run(motorTest, new[] { port, "32", "-raw", "10" }, null));

        byte[] romRaw = await Run(motorTest, new[] { port, "32", "-readrom" }, null);
        string[] rom = Lines(await Run(dataPacker, new[] { "--unpack" }, romRaw));
        if (rom.Length < 6 || rom[0] != "50") throw new InvalidDataException("Scanner ROM structure not recognised.");

        byte[] nvRaw = await Run(motorTest, new[] { port, "32", "-readnvram" }, null);
        string[] nv = Lines(await Run(dataPacker, new[] { "--unpack", rom[1] }, nvRaw), keepEmpty: true);
        bool nvValid = nv.Length > 15 && nv[0] == "100";

        return new OI3DDeviceInfo(
            Port: port,
            ProductId: product,
            MainboardFirmware: firmware.Replace(' ', '.'),
            MechanicalId: rom[1],
            SerialNumber: rom[2],
            CameraType: rom[3],
            CameraSerial: rom[4],
            ManufactureDate: rom[5],
            HasPreciseCalibration: nvValid && nv.Length > 42 && nv[42] == "153",
            PreciseCalibrationTimestamp: nvValid ? nv[4] : null,
            PreciseCalibrationTemperature: nvValid ? nv[5] : null,
            CalibrationVerified: nvValid && nv[14].Equals("true", StringComparison.OrdinalIgnoreCase),
            Simulated: false);

        async Task<byte[]> Run(string exe, string[] args, byte[]? stdin)
        {
            var (code, stdout, stderr) = await ProcessRunner.RunAsync(exe, args, dir, stdin, StepTimeout, cancellationToken);
            if (code != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)} {string.Join(' ', args)} failed ({code}): {stderr.Trim()}");
            return stdout;
        }
    }

    private static string Text(byte[] b) => Encoding.ASCII.GetString(b).Trim();

    private static string[] Lines(byte[] b, bool keepEmpty = false)
    {
        var lines = Encoding.ASCII.GetString(b).Replace("\r", string.Empty).Split('\n').Select(l => l.Trim());
        if (!keepEmpty) lines = lines.Where(l => l.Length > 0);
        return lines.ToArray();
    }
}
