using BFD9010.FhirApi.Services;
using BFD9010.Scanner.OI3D;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

// FHIR endpoints for the Ortho Insight 3D desktop 3D scanner (same routes as the Vidar endpoints).
namespace BFD9010.FhirApi;

/// <summary>
/// FHIR API for the Ortho Insight 3D scanner. Same routes as the Vidar scanner so BFD9000 can use either device:
///   GET  /Device/{id}             Device resource (serial, firmware, calibration state)
///   POST /Device/{id}/$scan       optional Parameters: scanType (code: mod | articulated | modbaseless),
///                                 frame (code: scanner | upper | lower | co), format (code: stl | ply).
///                                 Returns Bundle[Binary model/stl or application/ply, OperationOutcome].
///                                 With "Prefer: respond-async" (FHIR async request pattern, recommended):
///                                 202 + Content-Location of a status URL; GET it until 200 (Bundle batch-response);
///                                 DELETE it to cancel.
///   GET/DELETE /async/{jobId}     status / cancel of an async scan
///   GET  /Device/{id}/$status     Parameters: state, scanType, elapsedSeconds, lastStatus
///   POST /Device/{id}/$cancel     cancel the running scan
///   POST /Device/{id}/$calibrate, $eject  -> 501 not-supported (calibration must be done in OI3D; it writes the scanner NVRAM)
/// </summary>
public static class OI3DEndpoints
{
    private static readonly FhirJsonSerializer Serializer = new(new SerializerSettings { Pretty = true });
    private const string FhirJson = "application/fhir+json";

    public static void Map(WebApplication app)
    {
        app.MapGet("/Device/{id}", (string id, [FromServices] OI3DScannerService scanner) =>
        {
            OI3DDeviceInfo? info = scanner.DeviceInfo;
            if (info == null)
            {
                return Fhir(Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.Transient,
                    "Ortho Insight 3D scanner information not available (scanner off or in use, or OI3D running)"), 503);
            }
            return Fhir(BuildDevice(id, info), 200);
        })
        .WithName("GetOI3DDevice")
        .WithOpenApi();

        app.MapPost("/Device/{id}/$scan", async (string id, HttpRequest request, [FromServices] OI3DScannerService scanner) =>
        {
            app.Logger.LogInformation("Device/{Id}/$scan (OI3D) called", id);
            OI3DScanRequest scanRequest;
            try
            {
                scanRequest = await ParseScanRequestAsync(request, scanner.Options);
            }
            catch (Exception ex)
            {
                return Fhir(ErrorBundle(OperationOutcome.IssueType.Invalid, ex.Message), 400);
            }

            if (WantsAsync(request))
            {
                OI3DScanJob? job = scanner.StartJob(scanRequest);
                if (job == null)
                    return Fhir(Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.Conflict, "A scan is already running"), 409);
                app.Logger.LogInformation("OI3D async scan {Job} started", job.Id);
                request.HttpContext.Response.Headers["Content-Location"] = $"{request.Scheme}://{request.Host}{request.PathBase}/async/{job.Id}";
                return Fhir(Outcome(OperationOutcome.IssueSeverity.Information, OperationOutcome.IssueType.Informational,
                    $"Scan started ({scanRequest.ScanType.ToScriptName()}). Poll the Content-Location URL for the result."), 202);
            }

            OI3DScanResult? result = await scanner.ScanAsync(scanRequest);
            if (result == null)
                return Fhir(ErrorBundle(OperationOutcome.IssueType.Conflict, "A scan is already running"), 409);
            (int status, Resource body) = BuildScanResponse(result);
            return Fhir(body is OperationOutcome oo ? WrapInBundle(oo) : body, status);
        })
        .WithName("ScanOI3D")
        .WithOpenApi();

        // FHIR asynchronous request pattern: status polling and cancellation of a scan started with Prefer: respond-async.
        app.MapGet("/async/{jobId}", (string jobId, HttpResponse response, [FromServices] OI3DScannerService scanner) =>
        {
            OI3DScanJob? job = scanner.GetJob(jobId);
            if (job == null)
                return Fhir(Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.NotFound, "Unknown or deleted scan job"), 404);

            if (!job.IsCompleted)
            {
                string progress = scanner.LastStatusText ?? "in progress";
                response.Headers["X-Progress"] = progress.Length > 99 ? progress.Substring(0, 99) : progress;
                response.Headers["Retry-After"] = "5";
                return Fhir(Outcome(OperationOutcome.IssueSeverity.Information, OperationOutcome.IssueType.Informational, progress), 202);
            }
            return Fhir(BuildAsyncCompletion(job), 200);
        })
        .WithName("OI3DAsyncStatus")
        .WithOpenApi();

        app.MapDelete("/async/{jobId}", (string jobId, [FromServices] OI3DScannerService scanner) =>
        {
            OI3DScanJob? job = scanner.GetJob(jobId);
            bool wasRunning = job != null && !job.IsCompleted;
            if (!scanner.DeleteJob(jobId))
                return Fhir(Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.NotFound, "Unknown or deleted scan job"), 404);
            return Fhir(Outcome(OperationOutcome.IssueSeverity.Information, OperationOutcome.IssueType.Informational,
                wasRunning
                    ? "Scan cancelled. The scanner stops motors and laser immediately; the turntable is not returned to its start angle."
                    : "Scan job deleted."), 202);
        })
        .WithName("OI3DAsyncDelete")
        .WithOpenApi();

        app.MapGet("/Device/{id}/$status", (string id, [FromServices] OI3DScannerService scanner) =>
        {
            var p = new Parameters();
            p.Add("state", new Code(scanner.IsScanning ? "scanning" : scanner.CurrentStatus.ToString().ToLowerInvariant()));
            if (scanner.IsScanning && scanner.ScanStartedAt is DateTime started)
            {
                p.Add("scanType", new Code(scanner.CurrentScanType?.ToScriptName() ?? string.Empty));
                p.Add("elapsedSeconds", new Integer((int)(DateTime.Now - started).TotalSeconds));
            }
            if (!string.IsNullOrEmpty(scanner.LastStatusText)) p.Add("lastStatus", new FhirString(scanner.LastStatusText));
            if (scanner.LastResult is OI3DScanResult last)
            {
                p.Add("lastResult", new FhirString(last.Success ? $"success: {last.Folder}" : $"failed: {last.Error}"));
            }
            return Fhir(p, 200);
        })
        .WithName("OI3DStatus")
        .WithOpenApi();

        app.MapPost("/Device/{id}/$cancel", (string id, [FromServices] OI3DScannerService scanner) =>
        {
            if (!scanner.RequestCancel())
                return Fhir(Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.Conflict, "No scan is running"), 409);
            return Fhir(Outcome(OperationOutcome.IssueSeverity.Information, OperationOutcome.IssueType.Informational,
                "Cancel requested. The scanner stops motors and laser immediately; the turntable is not returned to its start angle."), 202);
        })
        .WithName("CancelOI3D")
        .WithOpenApi();

        foreach (string op in new[] { "$calibrate", "$eject" })
        {
            app.MapPost("/Device/{id}/" + op, (string id) =>
                Fhir(Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.NotSupported,
                    op == "$calibrate"
                        ? "Calibration of the Ortho Insight 3D scanner must be done in the OI3D application."
                        : "The Ortho Insight 3D scanner has no eject function."), 501))
            .WithName("OI3D" + op.TrimStart('$'))
            .WithOpenApi();
        }
    }

    internal static bool WantsAsync(HttpRequest request) =>
        request.Headers["Prefer"].Any(v => v != null && v.Contains("respond-async", StringComparison.OrdinalIgnoreCase));

    /// <summary>Response of a finished scan: (200, Bundle[Binary, OperationOutcome]) or (409/500, OperationOutcome).</summary>
    internal static (int Status, Resource Body) BuildScanResponse(OI3DScanResult result)
    {
        if (!result.Success || result.Model == null)
        {
            int status = result.Cancelled ? 409 : 500;
            var type = result.Cancelled ? OperationOutcome.IssueType.Incomplete : OperationOutcome.IssueType.Exception;
            return (status, Outcome(OperationOutcome.IssueSeverity.Error, type, result.Error ?? "Scan failed"));
        }

        var bundle = new Bundle { Type = Bundle.BundleType.Collection };
        bundle.Entry.Add(new Bundle.EntryComponent
        {
            FullUrl = $"urn:uuid:{Guid.NewGuid()}",
            Resource = new Binary { ContentType = result.Format.ContentType(), Data = result.Model },
        });
        var info = Outcome(OperationOutcome.IssueSeverity.Information, OperationOutcome.IssueType.Informational,
            $"Scan completed ({result.ScanType.ToScriptName()}, frame {result.Frame.ToString().ToLowerInvariant()}): " +
            $"{result.Vertices} vertices, {result.Faces} faces, {result.Duration.TotalSeconds:0} s. Files: {result.Folder}");
        // The same metadata that is in the PLY header, one issue per entry, so STL clients get it too.
        foreach (KeyValuePair<string, string> kv in result.Metadata)
        {
            info.Issue.Add(new OperationOutcome.IssueComponent
            {
                Severity = OperationOutcome.IssueSeverity.Information,
                Code = OperationOutcome.IssueType.Informational,
                Details = new CodeableConcept { Text = $"{kv.Key}: {kv.Value}" },
            });
        }
        bundle.Entry.Add(new Bundle.EntryComponent { FullUrl = $"urn:uuid:{Guid.NewGuid()}", Resource = info });
        return (200, bundle);
    }

    /// <summary>Completion Bundle of the FHIR async pattern: batch-response whose first entry is the outcome of the kick-off request.</summary>
    internal static Bundle BuildAsyncCompletion(OI3DScanJob job)
    {
        int status;
        Resource body;
        if (job.Task is { IsCompletedSuccessfully: true } t)
        {
            (status, body) = BuildScanResponse(t.Result);
        }
        else
        {
            string error = job.Task?.Exception?.GetBaseException().Message ?? "Scan failed";
            (status, body) = (500, Outcome(OperationOutcome.IssueSeverity.Error, OperationOutcome.IssueType.Exception, error));
        }

        var entry = new Bundle.EntryComponent
        {
            Response = new Bundle.ResponseComponent { Status = $"{status} {ReasonPhrase(status)}" },
        };
        if (status == 200) entry.Resource = body;
        else entry.Response.Outcome = body;

        var completion = new Bundle { Type = Bundle.BundleType.BatchResponse };
        completion.Entry.Add(entry);
        return completion;
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        409 => "Conflict",
        _ => "Internal Server Error",
    };

    internal static async Task<OI3DScanRequest> ParseScanRequestAsync(HttpRequest request, OI3DOptions options)
    {
        string? scanType = request.Query["scanType"].FirstOrDefault();
        string? frame = request.Query["frame"].FirstOrDefault();
        string? format = request.Query["format"].FirstOrDefault();

        using var reader = new StreamReader(request.Body);
        string body = await reader.ReadToEndAsync();
        if (!string.IsNullOrWhiteSpace(body))
        {
            Parameters parameters = new FhirJsonParser().Parse<Parameters>(body);
            foreach (Parameters.ParameterComponent p in parameters.Parameter)
            {
                string? value = p.Value switch
                {
                    Code c => c.Value,
                    FhirString s => s.Value,
                    _ => p.Value?.ToString(),
                };
                if (p.Name == "scanType") scanType = value;
                if (p.Name == "frame") frame = value;
                if (p.Name == "format") format = value;
            }
        }
        return BuildScanRequest(scanType, frame, options, format);
    }

    internal static OI3DScanRequest BuildScanRequest(string? scanType, string? frame, OI3DOptions options, string? format = null)
    {
        var req = new OI3DScanRequest { ScanType = options.DefaultScanType };
        if (!string.IsNullOrWhiteSpace(scanType))
        {
            if (!OI3DScanTypeExtensions.TryParseScanType(scanType, out OI3DScanType t))
                throw new ArgumentException($"Unsupported scanType '{scanType}' (use mod, articulated or modbaseless)");
            req.ScanType = t;
        }
        if (!string.IsNullOrWhiteSpace(frame))
        {
            if (!OI3DScanTypeExtensions.TryParseFrame(frame, out OI3DFrame f))
                throw new ArgumentException($"Unsupported frame '{frame}' (use scanner, upper, lower or co)");
            req.Frame = f;
        }
        if (!string.IsNullOrWhiteSpace(format))
        {
            if (!OI3DScanTypeExtensions.TryParseFormat(format, out OI3DOutputFormat fmt))
                throw new ArgumentException($"Unsupported format '{format}' (use stl or ply)");
            req.Format = fmt;
        }
        return req;
    }

    internal static Device BuildDevice(string id, OI3DDeviceInfo info)
    {
        var device = new Device
        {
            Id = id,
            Manufacturer = "MotionView (Ortho Insight 3D)",
            ModelNumber = $"Ortho Insight 3D desktop scanner (mech ID {info.MechanicalId})",
            SerialNumber = info.SerialNumber,
            Text = new Narrative
            {
                Status = Narrative.NarrativeStatus.Generated,
                Div = "<div xmlns=\"http://www.w3.org/1999/xhtml\"><p><b>Ortho Insight 3D scanner</b></p>" +
                      $"<p>Serial number: {System.Net.WebUtility.HtmlEncode(info.SerialNumber)}</p>" +
                      $"<p>Mainboard firmware: {System.Net.WebUtility.HtmlEncode(info.MainboardFirmware)}</p></div>",
            },
        };
        device.Version.Add(new Device.VersionComponent { Type = new CodeableConcept { Text = "Mainboard firmware" }, Value = info.MainboardFirmware });
        device.Property.Add(Prop("Modality", "M3D (optical surface scanner)"));
        device.Property.Add(Prop("Camera serial", info.CameraSerial));
        device.Property.Add(Prop("Manufacture date", info.ManufactureDate));
        device.Property.Add(Prop("Precise calibration",
            info.HasPreciseCalibration ? $"{info.PreciseCalibrationTimestamp} ({info.PreciseCalibrationTemperature} C)" : "missing"));
        device.Property.Add(Prop("Calibration verified", info.CalibrationVerified ? "yes" : "no"));
        device.Property.Add(Prop("Output format", "model/stl, application/ply"));
        if (info.Simulated) device.Property.Add(Prop("Mode", "SIMULATION (no hardware)"));
        return device;
    }

    private static Device.PropertyComponent Prop(string name, string value) => new()
    {
        Type = new CodeableConcept { Text = name },
        Value = new CodeableConcept { Text = value },
    };

    internal static OperationOutcome Outcome(OperationOutcome.IssueSeverity severity, OperationOutcome.IssueType type, string text) => new()
    {
        Issue = new List<OperationOutcome.IssueComponent>
        {
            new() { Severity = severity, Code = type, Details = new CodeableConcept { Text = text } },
        },
    };

    private static Bundle ErrorBundle(OperationOutcome.IssueType type, string text) =>
        WrapInBundle(Outcome(OperationOutcome.IssueSeverity.Error, type, text));

    // Synchronous $scan errors keep the Vidar response shape: a collection Bundle holding the OperationOutcome.
    private static Bundle WrapInBundle(OperationOutcome outcome)
    {
        var bundle = new Bundle { Type = Bundle.BundleType.Collection };
        bundle.Entry.Add(new Bundle.EntryComponent { FullUrl = $"urn:uuid:{Guid.NewGuid()}", Resource = outcome });
        return bundle;
    }

    private static IResult Fhir(Resource resource, int statusCode) =>
        Results.Content(Serializer.SerializeToString(resource), FhirJson, statusCode: statusCode);
}
