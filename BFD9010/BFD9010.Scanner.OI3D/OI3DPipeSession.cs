using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Logging;

namespace BFD9010.Scanner.OI3D;

/// <summary>A running vendor scan script (or a simulation of it).</summary>
public interface IOI3DScriptProcess : IDisposable
{
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    /// <summary>Kills the process and all of its descendants.</summary>
    void KillTree();
}

/// <summary>Starts the vendor scan script with the given GUI pipe name and script arguments.</summary>
public interface IOI3DScriptLauncher
{
    IOI3DScriptProcess Start(string guiPipeName, IReadOnlyList<string> scriptArguments, string workingDirectory);
}

/// <summary>Result of one vendor script session.</summary>
public sealed class OI3DSessionResult
{
    /// <summary>completed | cancelled | timeout | exited-without-terminate</summary>
    public string Outcome { get; set; } = "unknown";
    public int? FailureCode { get; set; }
    public bool Terminated { get; set; }
    public bool CancelSent { get; set; }
    public bool Killed { get; set; }
    public int? ExitCode { get; set; }
    public List<string> Messages { get; } = new();
}

/// <summary>
/// Plays the role of the OI3D GUI in the vendor pipe protocol (reverse engineered from PipeIO.exe / PipeBuffer.exe and the
/// ScanOperationMain / FastModelScan scripts, and verified on hardware):
///  * The GUI owns an inbound named pipe; the script sends every message with "echo line | PipeIO -Write pipe":
///    one client connection per message, raw ASCII, LF-terminated.
///  * Replies go to the pipe announced by "InboundPipeSetup name" (a PipeBuffer server), one line per connection;
///    "Cancel" goes to the pipe announced by "CancelPipeSetup name".
///  * Messages that need an answer: PreviewCloud (Continue), DoorOpenPrompt (Continue), PreviewMeshCloud (Continue/Finish),
///    PreviewFrames (camera preview protocol, avoided by passing lamp exposure 0). Anything not supported is cancelled.
///  * PipeIO -Write has no connect timeout: if the GUI side disappears the script blocks forever, so this class always ends
///    the session by itself (Terminate, child exit, timeout -> Cancel -> kill tree).
/// </summary>
public sealed class OI3DPipeSession
{
    private readonly IOI3DScriptLauncher _launcher;
    private readonly ILogger? _logger;

    public OI3DPipeSession(IOI3DScriptLauncher launcher, ILogger? logger = null)
    {
        _launcher = launcher;
        _logger = logger;
    }

    /// <summary>Raised for every line received from the script (status text, prompts, failure codes).</summary>
    public event Action<string>? MessageReceived;

    /// <summary>Process names swept after the session if they are still running (vendor tools only).</summary>
    public string? ProcessSweepDirectory { get; set; }

    public async Task<OI3DSessionResult> RunAsync(IReadOnlyList<string> scriptArguments, string workingDirectory,
        TimeSpan timeout, CancellationToken cancelRequest)
    {
        var result = new OI3DSessionResult();
        DateTime started = DateTime.Now;
        DateTime deadline = started + timeout;
        string guiPipe = Guid.NewGuid().ToString().ToUpperInvariant();
        string? inboundPipe = null, cancelPipe = null;

        using var server = new NamedPipeServerStream(guiPipe, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using IOI3DScriptProcess script = _launcher.Start(guiPipe, scriptArguments, workingDirectory);
        _logger?.LogInformation("OI3D script started, GUI pipe {Pipe}", guiPipe);

        void SendCancel(string reason)
        {
            if (result.CancelSent || cancelPipe == null) return;
            try
            {
                SendLine(cancelPipe, "Cancel");
                result.CancelSent = true;
                _logger?.LogWarning("Cancel sent to scan script ({Reason})", reason);
            }
            catch (Exception ex) { _logger?.LogError(ex, "Could not send Cancel"); }
        }

        bool timedOut = false;
        try
        {
            while (true)
            {
                // Checked before every message as well, so a script that sends messages back-to-back
                // (CameraUtilization during capture) cannot starve a cancel or timeout request.
                if (cancelRequest.IsCancellationRequested) SendCancel("cancel requested");
                if (DateTime.Now > deadline && !result.CancelSent) { timedOut = true; SendCancel("timeout"); }

                using var waitCts = new CancellationTokenSource();
                Task connect = server.WaitForConnectionAsync(waitCts.Token);
                bool connected = false;
                while (true)
                {
                    Task done = await Task.WhenAny(connect, Task.Delay(250));
                    if (done == connect) { await connect; connected = true; break; }
                    if (cancelRequest.IsCancellationRequested) SendCancel("cancel requested");
                    if (script.HasExited)
                    {
                        result.Outcome = result.Terminated ? "completed" : (result.CancelSent ? "cancelled" : "exited-without-terminate");
                        break;
                    }
                    if (DateTime.Now > deadline)
                    {
                        result.Outcome = "timeout";
                        break;
                    }
                }
                if (!connected)
                {
                    waitCts.Cancel();
                    try { await connect; } catch (OperationCanceledException) { } catch (IOException) { }
                    break;
                }

                string text;
                using (var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var buffer = new MemoryStream())
                {
                    try { await server.CopyToAsync(buffer, readCts.Token); }
                    catch (OperationCanceledException) { _logger?.LogWarning("Timed out reading a pipe message"); }
                    text = Encoding.ASCII.GetString(buffer.ToArray());
                }
                try { server.Disconnect(); } catch (InvalidOperationException) { }

                foreach (string raw in text.Split('\n'))
                {
                    string line = raw.TrimEnd('\r');
                    if (line.Length == 0) continue;
                    result.Messages.Add(line);
                    _logger?.LogInformation("OI3D script: {Line}", line);
                    MessageReceived?.Invoke(line);

                    if (line.StartsWith("InboundPipeSetup ", StringComparison.Ordinal)) inboundPipe = line.Substring(17).Trim();
                    else if (line.StartsWith("CancelPipeSetup ", StringComparison.Ordinal)) cancelPipe = line.Substring(16).Trim();
                    else if (line.StartsWith("FailureCode ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(12), out int code)) result.FailureCode = code;
                    else if (line == "Terminate") result.Terminated = true;
                    else if (line.StartsWith("PreviewCloud ", StringComparison.Ordinal))
                    {
                        if (inboundPipe != null) SendLine(inboundPipe, "Continue");
                    }
                    else if (line.StartsWith("DoorOpenPrompt", StringComparison.Ordinal) ||
                             line.StartsWith("PreviewFrames", StringComparison.Ordinal) ||
                             line.StartsWith("PreviewMeshCloud", StringComparison.Ordinal))
                    {
                        _logger?.LogWarning("Unsupported interactive step '{Line}': cancelling scan", line);
                        SendCancel("unsupported interactive step " + line);
                    }
                }

                if (result.Terminated)
                {
                    using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    try
                    {
                        await script.WaitForExitAsync(exitCts.Token);
                        result.Outcome = result.CancelSent ? "cancelled" : "completed";
                    }
                    catch (OperationCanceledException) { result.Outcome = "terminate-but-still-running"; }
                    break;
                }
            }
            if (timedOut && result.Outcome == "cancelled") result.Outcome = "timeout";

            if (result.Outcome == "timeout")
            {
                SendCancel("timeout");
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await script.WaitForExitAsync(exitCts.Token); } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            if (!script.HasExited)
            {
                result.Killed = true;
                try { script.KillTree(); } catch (Exception ex) { _logger?.LogError(ex, "Could not kill scan script"); }
            }
            SweepLeftovers(started);
            result.ExitCode = script.ExitCode;
        }
        return result;
    }

    /// <summary>Writes one line to a pipe served by the vendor PipeBuffer (one connection per line, as PipeIO does).</summary>
    public static void SendLine(string pipeName, string line, int timeoutMs = 5000)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
        client.Connect(timeoutMs);
        byte[] bytes = Encoding.ASCII.GetBytes(line + "\n");
        client.Write(bytes, 0, bytes.Length);
        client.Flush();
    }

    private void SweepLeftovers(DateTime since)
    {
        if (string.IsNullOrEmpty(ProcessSweepDirectory)) return;
        foreach (Process p in ProcessRunner.ProcessesUnder(ProcessSweepDirectory, since))
        {
            using (p)
            {
                _logger?.LogWarning("Stopping leftover vendor process {Name} ({Pid})", p.ProcessName, p.Id);
                try { p.Kill(entireProcessTree: true); } catch { }
            }
        }
    }
}

/// <summary>Starts the vendor script exactly like OI3D does: Cygwin bash --login -i /approot/OI3DScanner/ScanOperation.sh pipe args.</summary>
public sealed class CygwinScriptLauncher : IOI3DScriptLauncher
{
    private readonly OI3DOptions _options;

    public CygwinScriptLauncher(OI3DOptions options) => _options = options;

    public IOI3DScriptProcess Start(string guiPipeName, IReadOnlyList<string> scriptArguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo(_options.BashPath)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--login");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(OI3DOptions.VendorScriptPath);
        psi.ArgumentList.Add(guiPipeName);
        foreach (string a in scriptArguments) psi.ArgumentList.Add(a);

        Process process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Cygwin bash");
        process.StandardInput.Close();
        string logPath = Path.Combine(workingDirectory, "script_console.log");
        var log = new StreamWriter(logPath, append: true) { AutoFlush = true };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine("ERR: " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new ProcessScriptProcess(process, log);
    }

    private sealed class ProcessScriptProcess : IOI3DScriptProcess
    {
        private readonly Process _process;
        private readonly StreamWriter _log;

        public ProcessScriptProcess(Process process, StreamWriter log) { _process = process; _log = log; }

        public bool HasExited => _process.HasExited;
        public int? ExitCode => _process.HasExited ? _process.ExitCode : null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);
        public void KillTree() => _process.Kill(entireProcessTree: true);
        public void Dispose()
        {
            _process.Dispose();
            lock (_log) _log.Dispose();
        }
    }
}
