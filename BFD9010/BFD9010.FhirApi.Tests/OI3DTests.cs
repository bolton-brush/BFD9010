using System.Text;
using BFD9010.FhirApi;
using BFD9010.FhirApi.Services;
using Microsoft.Extensions.Logging.Abstractions;
using BFD9010.Scanner.OI3D;
using Hl7.Fhir.Model;

namespace BFD9010.FhirApi.Tests;

/// <summary>
/// Tests for the Ortho Insight 3D driver. Nothing here touches the scanner: the pipe-protocol tests use
/// SimulatedScriptLauncher, which plays the vendor scan script and its PipeBuffer in-process.
/// </summary>
public class OI3DTests : IDisposable
{
    private readonly string _dir;

    public OI3DTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "BFD9010_OI3DTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // A small binary PLY in the vendor layout: float xyz + uchar rgb per vertex, triangle faces as "list uchar int".
    internal static byte[] MakePly(float[][] vertices, int[][] faces)
    {
        string header =
            "ply\nformat binary_little_endian 1.0\ncomment test\n" +
            $"element vertex {vertices.Length}\nproperty float x\nproperty float y\nproperty float z\n" +
            "property uchar red\nproperty uchar green\nproperty uchar blue\n" +
            $"element face {faces.Length}\nproperty list uchar int vertex_indices\nend_header\n";
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes(header));
        foreach (float[] v in vertices)
        {
            w.Write(v[0]); w.Write(v[1]); w.Write(v[2]);
            w.Write((byte)200); w.Write((byte)100); w.Write((byte)50);
        }
        foreach (int[] f in faces)
        {
            w.Write((byte)3); w.Write(f[0]); w.Write(f[1]); w.Write(f[2]);
        }
        w.Flush();
        return ms.ToArray();
    }

    internal static byte[] Tetrahedron() => MakePly(
        new[] { new[] { 10f, 20f, 30f }, new[] { 14f, 20f, 30f }, new[] { 10f, 26f, 30f }, new[] { 10f, 20f, 38f } },
        new[] { new[] { 0, 2, 1 }, new[] { 0, 1, 3 }, new[] { 0, 3, 2 }, new[] { 1, 2, 3 } });

    private string WriteTetrahedron()
    {
        string path = Path.Combine(_dir, "source.ply");
        File.WriteAllBytes(path, Tetrahedron());
        return path;
    }

    // ---------------------------------------------------------------- PLY / STL

    [Fact]
    public void PlyMesh_Parse_ReadsVerticesAndFaces()
    {
        PlyMesh mesh = PlyMesh.Parse(Tetrahedron());
        Assert.Equal(4, mesh.VertexCount);
        Assert.Equal(4, mesh.FaceCount);
        Assert.Equal(14f, mesh.X[1]);
        Assert.Equal(26f, mesh.Y[2]);
        Assert.Equal(38f, mesh.Z[3]);
        Assert.Equal(new[] { 0, 2, 1 }, mesh.Faces.Take(3).ToArray());
    }

    [Fact]
    public void PlyMesh_ScannerFrame_RoundTripsByteForByte()
    {
        byte[] source = Tetrahedron();
        PlyMesh mesh = PlyMesh.Parse(source);
        mesh.ApplyFrame(OI3DFrame.Scanner);
        Assert.Equal(source, mesh.ToPly());
    }

    [Fact]
    public void PlyMesh_RejectsAsciiAndBadIndices()
    {
        byte[] ascii = Encoding.ASCII.GetBytes("ply\nformat ascii 1.0\nelement vertex 0\nproperty float x\nproperty float y\nproperty float z\nend_header\n");
        Assert.Throws<InvalidDataException>(() => PlyMesh.Parse(ascii));

        byte[] bad = MakePly(new[] { new[] { 0f, 0f, 0f } }, new[] { new[] { 0, 0, 5 } });
        Assert.Throws<InvalidDataException>(() => PlyMesh.Parse(bad));

        byte[] trailing = Tetrahedron().Concat(new byte[] { 1, 2 }).ToArray();
        Assert.Throws<InvalidDataException>(() => PlyMesh.Parse(trailing));
    }

    [Fact]
    public void PlyMesh_UpperFrame_RotatesAndPlacesModel()
    {
        PlyMesh mesh = PlyMesh.Parse(Tetrahedron());
        mesh.ApplyFrame(OI3DFrame.Upper);
        // x' = x, y' = -z, z' = y, then x/z centred on the bounding box and the lowest point at y = +0.4597
        Assert.Equal(0.0, (mesh.X.Min() + mesh.X.Max()) / 2.0, 4);
        Assert.Equal(0.0, (mesh.Z.Min() + mesh.Z.Max()) / 2.0, 4);
        Assert.Equal(0.4597, mesh.Y.Min(), 4);
        Assert.Equal(8.0, mesh.Y.Max() - mesh.Y.Min(), 4);   // old z extent
        Assert.Equal(6.0, mesh.Z.Max() - mesh.Z.Min(), 4);   // old y extent
        Assert.True(mesh.X[1] > mesh.X[0]);                   // x keeps its direction
    }

    [Fact]
    public void PlyMesh_LowerAndCOFrames_MirrorXAndPlaceModel()
    {
        PlyMesh lower = PlyMesh.Parse(Tetrahedron());
        lower.ApplyFrame(OI3DFrame.Lower);
        Assert.Equal(-0.4349, lower.Y.Max(), 4);
        Assert.True(lower.X[1] < lower.X[0]);                 // x' = -x

        PlyMesh co = PlyMesh.Parse(Tetrahedron());
        co.ApplyFrame(OI3DFrame.CO);
        Assert.Equal(0.0, (co.X.Min() + co.X.Max()) / 2.0, 4);
        Assert.Equal(0.0, (co.Y.Min() + co.Y.Max()) / 2.0, 4);
        Assert.Equal(0.0, (co.Z.Min() + co.Z.Max()) / 2.0, 4);
    }

    [Fact]
    public void PlyMesh_ToBinaryStl_HasValidLayout()
    {
        PlyMesh mesh = PlyMesh.Parse(Tetrahedron());
        byte[] stl = mesh.ToBinaryStl("solid-looking header");
        Assert.Equal(84 + 50 * 4, stl.Length);
        Assert.Equal(4u, BitConverter.ToUInt32(stl, 80));
        Assert.NotEqual((byte)'s', stl[0]);                   // binary STL must not start with "solid"
        // first facet: vertex a is (10,20,30)
        Assert.Equal(10f, BitConverter.ToSingle(stl, 84 + 12));
        Assert.Equal(20f, BitConverter.ToSingle(stl, 84 + 16));
        Assert.Equal(30f, BitConverter.ToSingle(stl, 84 + 20));
    }

    // ---------------------------------------------------------------- parameters

    [Theory]
    [InlineData("mod", OI3DScanType.Mod)]
    [InlineData("ARTICULATED", OI3DScanType.Articulated)]
    [InlineData(" modbaseless ", OI3DScanType.ModBaseless)]
    public void ScanType_Parses(string text, OI3DScanType expected)
    {
        Assert.True(OI3DScanTypeExtensions.TryParseScanType(text, out OI3DScanType t));
        Assert.Equal(expected, t);
        Assert.Equal(text.Trim().ToLowerInvariant(), t.ToScriptName());
    }

    [Fact]
    public void ScanType_RejectsUnsupportedVendorTypes()
    {
        // impression / wax-bite scans need interactive steps the driver does not support
        Assert.False(OI3DScanTypeExtensions.TryParseScanType("imp", out _));
        Assert.False(OI3DScanTypeExtensions.TryParseScanType("wb", out _));
        Assert.False(OI3DScanTypeExtensions.TryParseScanType(null, out _));
    }

    [Fact]
    public void DefaultFrame_IsCOForArticulatedOnly()
    {
        Assert.Equal(OI3DFrame.CO, OI3DScanType.Articulated.DefaultFrame());
        Assert.Equal(OI3DFrame.Scanner, OI3DScanType.Mod.DefaultFrame());
        Assert.Equal(OI3DFrame.Scanner, OI3DScanType.ModBaseless.DefaultFrame());
    }

    [Fact]
    public void BuildScanRequest_UsesDefaultsAndValidates()
    {
        var options = new OI3DOptions { DefaultScanType = OI3DScanType.Articulated };

        OI3DScanRequest r1 = OI3DEndpoints.BuildScanRequest(null, null, options);
        Assert.Equal(OI3DScanType.Articulated, r1.ScanType);
        Assert.Null(r1.Frame);

        OI3DScanRequest r2 = OI3DEndpoints.BuildScanRequest("mod", "upper", options);
        Assert.Equal(OI3DScanType.Mod, r2.ScanType);
        Assert.Equal(OI3DFrame.Upper, r2.Frame);

        Assert.Throws<ArgumentException>(() => OI3DEndpoints.BuildScanRequest("imp", null, options));
        Assert.Throws<ArgumentException>(() => OI3DEndpoints.BuildScanRequest("mod", "sideways", options));
    }

    [Fact]
    public void BuildDevice_DescribesScanner()
    {
        Device device = OI3DEndpoints.BuildDevice("oi3d-001", OI3DDeviceQuery.Simulated());
        Assert.Equal("oi3d-001", device.Id);
        Assert.Equal("SIMULATED", device.SerialNumber);
        Assert.Single(device.Version);
        Assert.Contains(device.Property, p => p.Type.Text == "Output format");
        Assert.Contains(device.Property, p => p.Type.Text == "Mode");
    }

    // ---------------------------------------------------------------- configuration

    [Fact]
    public void ScanConfig_OI3DKeys_LoadAndMapToOptions()
    {
        string ini = Path.Combine(_dir, "scan_config.ini");
        File.WriteAllText(ini,
            "[Scanner]\nScannerType = OI3D\nOI3DInstallPath = D:\\OI3D\nOI3DOutputPath = D:\\Scans\n" +
            "OI3DDefaultScanType = articulated\nOI3DLaserExposure = 0.004\nOI3DQuality = 2\n" +
            "OI3DScanTimeoutMinutes = 10\nOI3DSimulationPly = D:\\sim\\S.ply\n");

        var config = BFD9010.Scanner.ScanConfig.Load(ini);
        Assert.True(FhirServerConfiguration.IsOI3D(config));

        OI3DOptions o = FhirServerConfiguration.CreateOI3DOptions(config);
        Assert.Equal(@"D:\OI3D", o.InstallPath);
        Assert.Equal(@"D:\Scans", o.OutputPath);
        Assert.Equal(OI3DScanType.Articulated, o.DefaultScanType);
        Assert.Equal("0.004", o.LaserExposure);
        Assert.Equal(2, o.Quality);
        Assert.Equal(TimeSpan.FromMinutes(10), o.ScanTimeout);
        Assert.True(o.IsSimulation);
    }

    [Fact]
    public void ScanConfig_DefaultsToVidar_AndSavesOI3DSection()
    {
        string ini = Path.Combine(_dir, "new_config.ini");
        var config = BFD9010.Scanner.ScanConfig.Load(ini);          // creates the file with defaults
        config.OI3DInstallPath = Path.Combine(_dir, "no-oi3d-here");
        Assert.False(FhirServerConfiguration.IsOI3D(config));      // Auto without OI3D installed -> Vidar
        string text = File.ReadAllText(ini);
        Assert.Contains("ScannerType = Auto", text);
        Assert.Contains("OI3DDefaultScanType = mod", text);

        var reloaded = BFD9010.Scanner.ScanConfig.Load(ini);
        Assert.Equal(@"C:\Program Files (x86)\Ortho Insight 3D", reloaded.OI3DInstallPath);
        Assert.False(FhirServerConfiguration.CreateOI3DOptions(reloaded).IsSimulation);
    }

    [Fact]
    public void ScanConfig_AutoSelectsOI3DWhenInstalled()
    {
        string install = Path.Combine(_dir, "Ortho Insight 3D");
        var config = new BFD9010.Scanner.ScanConfig { ScannerType = "Auto", OI3DInstallPath = install };
        Assert.False(FhirServerConfiguration.IsOI3D(config));

        Directory.CreateDirectory(Path.Combine(install, "OI3DScanner"));
        File.WriteAllBytes(Path.Combine(install, "OI3DScanner", "MotorTest.exe"), Array.Empty<byte>());
        Assert.True(FhirServerConfiguration.IsOI3D(config));

        config.ScannerType = "Vidar";                               // an explicit choice wins
        Assert.False(FhirServerConfiguration.IsOI3D(config));
        config.ScannerType = "oi3d";
        config.OI3DInstallPath = Path.Combine(_dir, "elsewhere");
        Assert.True(FhirServerConfiguration.IsOI3D(config));
    }

    // ---------------------------------------------------------------- simulated scans (pipe protocol)

    private (OI3DScanner Scanner, SimulatedScriptLauncher Launcher) SimulatedScanner()
    {
        string ply = WriteTetrahedron();
        var options = new OI3DOptions
        {
            OutputPath = Path.Combine(_dir, "out"),
            SimulationPlyPath = ply,
            ScanTimeout = TimeSpan.FromMinutes(2),
        };
        var launcher = new SimulatedScriptLauncher(ply, TimeSpan.FromMilliseconds(20));
        return (new OI3DScanner(options, launcher), launcher);
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulatedScan_Succeeds_AndWritesFiles()
    {
        var (scanner, _) = SimulatedScanner();
        var messages = new List<string>();
        scanner.Progress += m => { lock (messages) messages.Add(m); };

        OI3DScanResult r = await scanner.ScanAsync(new OI3DScanRequest { ScanType = OI3DScanType.Mod, Frame = OI3DFrame.Upper });

        Assert.True(r.Success, r.Error);
        Assert.False(r.Cancelled);
        Assert.Equal(0, r.FailureCode);
        Assert.Equal(4, r.Vertices);
        Assert.Equal(4, r.Faces);
        Assert.NotNull(r.Stl);
        Assert.Equal(84 + 50 * 4, r.Stl!.Length);
        Assert.True(File.Exists(r.StlPath));
        Assert.True(File.Exists(r.PlyPath));
        Assert.True(File.Exists(Path.Combine(r.Folder, "S.ply")));          // vendor output kept as-is
        Assert.True(File.Exists(Path.Combine(r.Folder, "session.log")));
        Assert.EndsWith("scan_mod_upper.stl", r.StlPath);
        lock (messages) Assert.Contains(messages, m => m.StartsWith("PreviewCloud", StringComparison.Ordinal));
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulatedScan_ArticulatedDefaultsToCOFrame()
    {
        var (scanner, _) = SimulatedScanner();
        OI3DScanResult r = await scanner.ScanAsync(new OI3DScanRequest { ScanType = OI3DScanType.Articulated });
        Assert.True(r.Success, r.Error);
        Assert.Equal(OI3DFrame.CO, r.Frame);
        Assert.EndsWith("scan_articulated_co.stl", r.StlPath);
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulatedScan_ReportsVendorFailureCode()
    {
        var (scanner, launcher) = SimulatedScanner();
        launcher.FailureCode = 4;
        OI3DScanResult r = await scanner.ScanAsync(new OI3DScanRequest());
        Assert.False(r.Success);
        Assert.False(r.Cancelled);
        Assert.Equal(4, r.FailureCode);
        Assert.Equal(OI3DScanner.DescribeFailureCode(4), r.Error);
        Assert.Null(r.Stl);
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulatedScan_CanBeCancelled()
    {
        var (scanner, _) = SimulatedScanner();
        using var cts = new CancellationTokenSource();
        scanner.Progress += m => { if (m == "Status Scanning...") cts.Cancel(); };

        OI3DScanResult r = await scanner.ScanAsync(new OI3DScanRequest(), cts.Token);

        Assert.False(r.Success);
        Assert.True(r.Cancelled);
        Assert.Null(r.Stl);
        Assert.False(File.Exists(Path.Combine(r.Folder, "S.ply")));
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulatedScan_ScriptExitingWithoutTerminate_IsNotTreatedAsSuccess()
    {
        var (scanner, launcher) = SimulatedScanner();
        launcher.ExitWithoutTerminate = true;
        OI3DScanResult r = await scanner.ScanAsync(new OI3DScanRequest());
        Assert.False(r.Success);
        Assert.Contains("exited-without-terminate", r.Error);
    }

    [Fact]
    public async System.Threading.Tasks.Task PipeSession_SendsContinueAndCompletes()
    {
        string ply = WriteTetrahedron();
        string work = Path.Combine(_dir, "work");
        Directory.CreateDirectory(work);
        var session = new OI3DPipeSession(new SimulatedScriptLauncher(ply, TimeSpan.FromMilliseconds(10)));
        var args = new[] { "-scan", "auto", "mod", "0", "0.003", "3",
                           Path.Combine(work, "S.ply"), Path.Combine(work, "S.bnpts"), Path.Combine(work, "S.txt") };

        OI3DSessionResult s = await session.RunAsync(args, work, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal("completed", s.Outcome);
        Assert.True(s.Terminated);
        Assert.False(s.CancelSent);
        Assert.False(s.Killed);
        Assert.Equal(0, s.FailureCode);
        Assert.Contains("Status The scan has completed.", s.Messages);
        Assert.True(File.Exists(Path.Combine(work, "S.ply")));
    }

    // ---------------------------------------------------------------- metadata in the model files

    [Fact]
    public void PlyMesh_ToPly_AddsMetadataComments()
    {
        PlyMesh mesh = PlyMesh.Parse(Tetrahedron());
        byte[] ply = mesh.ToPly(new[]
        {
            new KeyValuePair<string, string>("scanner_serial", "ABC123"),
            new KeyValuePair<string, string>("note", "line1\nline2"),
        });

        string header = Encoding.ASCII.GetString(ply, 0, ply.Length).Split("end_header\n")[0];
        string[] lines = header.Split('\n');
        Assert.Equal("ply", lines[0]);
        Assert.StartsWith("format binary_little_endian", lines[1]);
        Assert.Equal("comment scanner_serial: ABC123", lines[2]);
        Assert.Equal("comment note: line1_line2", lines[3]);    // no newline can break the header

        PlyMesh reread = PlyMesh.Parse(ply);
        Assert.Equal(mesh.VertexCount, reread.VertexCount);
        Assert.Equal(mesh.X, reread.X);
        Assert.Equal(mesh.Faces, reread.Faces);
    }

    [Fact]
    public void BuildScanRequest_ParsesFormat()
    {
        var options = new OI3DOptions();
        Assert.Equal(OI3DOutputFormat.Stl, OI3DEndpoints.BuildScanRequest(null, null, options).Format);
        Assert.Equal(OI3DOutputFormat.Ply, OI3DEndpoints.BuildScanRequest(null, null, options, "ply").Format);
        Assert.Throws<ArgumentException>(() => OI3DEndpoints.BuildScanRequest(null, null, options, "obj"));
        Assert.Equal("application/ply", OI3DOutputFormat.Ply.ContentType());
        Assert.Equal("model/stl", OI3DOutputFormat.Stl.ContentType());
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulatedScan_WritesMetadataIntoPlyAndStlHeaders()
    {
        var (scanner, _) = SimulatedScanner();
        var request = new OI3DScanRequest { ScanType = OI3DScanType.Mod, Frame = OI3DFrame.Lower, Format = OI3DOutputFormat.Ply };
        request.Metadata.Add(new KeyValuePair<string, string>("scanner_serial", "SN42"));

        OI3DScanResult r = await scanner.ScanAsync(request);

        Assert.True(r.Success, r.Error);
        Assert.Same(r.Ply, r.Model);
        string plyHeader = Encoding.ASCII.GetString(r.Ply!).Split("end_header")[0];
        Assert.Contains("comment scan_type: mod", plyHeader);
        Assert.Contains("comment frame: lower", plyHeader);
        Assert.Contains("comment units: mm", plyHeader);
        Assert.Contains("comment scanner_serial: SN42", plyHeader);
        Assert.Contains("comment simulated: true", plyHeader);

        string stlHeader = Encoding.ASCII.GetString(r.Stl!, 0, 80).TrimEnd('\0');
        Assert.StartsWith("BFD9010 OI3D mod lower ", stlHeader);
        Assert.EndsWith("SN SN42", stlHeader);
        Assert.Equal(File.ReadAllBytes(r.PlyPath!), r.Ply);
    }

    // ---------------------------------------------------------------- FHIR async pattern (service + completion bundle)

    private OI3DScannerService SimulatedService()
    {
        var options = new OI3DOptions
        {
            OutputPath = Path.Combine(_dir, "svc"),
            SimulationPlyPath = WriteTetrahedron(),
            ScanTimeout = TimeSpan.FromMinutes(2),
        };
        return new OI3DScannerService(NullLogger<OI3DScannerService>.Instance, options);
    }

    [Fact]
    public async System.Threading.Tasks.Task AsyncJob_CompletesWithBatchResponseBundle()
    {
        OI3DScannerService service = SimulatedService();
        OI3DScanJob? job = service.StartJob(new OI3DScanRequest { Format = OI3DOutputFormat.Ply });
        Assert.NotNull(job);
        Assert.Null(service.StartJob(new OI3DScanRequest()));          // one scan at a time
        Assert.Same(job, service.GetJob(job!.Id));

        OI3DScanResult result = await job.Task!;
        Assert.True(result.Success, result.Error);
        Assert.True(job.IsCompleted);

        Bundle completion = OI3DEndpoints.BuildAsyncCompletion(job);
        Assert.Equal(Bundle.BundleType.BatchResponse, completion.Type);
        Assert.Equal("200 OK", completion.Entry[0].Response.Status);
        var inner = Assert.IsType<Bundle>(completion.Entry[0].Resource);
        var binary = Assert.IsType<Binary>(inner.Entry[0].Resource);
        Assert.Equal("application/ply", binary.ContentType);
        Assert.Equal(result.Ply, binary.Data);
        var info = Assert.IsType<OperationOutcome>(inner.Entry[1].Resource);
        Assert.Contains(info.Issue, i => i.Details.Text == "scanner_serial: SIMULATED");

        OI3DScanJob? next = service.StartJob(new OI3DScanRequest());     // lock released after the job
        Assert.NotNull(next);
        Assert.True((await next!.Task!).Success);
    }

    [Fact]
    public async System.Threading.Tasks.Task AsyncJob_DeleteCancelsRunningScan()
    {
        OI3DScannerService service = SimulatedService();
        OI3DScanJob job = service.StartJob(new OI3DScanRequest())!;
        for (int i = 0; i < 100 && service.LastStatusText == null; i++) await System.Threading.Tasks.Task.Delay(100);
        Assert.True(service.IsScanning);

        Assert.True(service.DeleteJob(job.Id));
        Assert.Null(service.GetJob(job.Id));                           // later polls get 404
        Assert.False(service.DeleteJob(job.Id));

        OI3DScanResult result = await job.Task!;
        Assert.True(result.Cancelled);
        Bundle completion = OI3DEndpoints.BuildAsyncCompletion(job);
        Assert.Equal("409 Conflict", completion.Entry[0].Response.Status);
        Assert.IsType<OperationOutcome>(completion.Entry[0].Response.Outcome);
        Assert.Null(completion.Entry[0].Resource);
    }
}
