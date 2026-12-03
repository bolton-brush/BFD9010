using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;

namespace BFD9010.Scanner.OI3D;

/// <summary>
/// Hardware-free stand-in for the vendor scan script. It speaks the same pipe protocol (it plays both the
/// FastModelScan script and the vendor PipeBuffer), replays the message sequence recorded from a real "mod" scan,
/// and delivers a PLY file given in the options as the scan result. Used by the unit tests and by the
/// "OI3DSimulationPly" setting so the whole FHIR path can be exercised without moving the scanner.
/// </summary>
public sealed class SimulatedScriptLauncher : IOI3DScriptLauncher
{
    private readonly string _resultPly;
    private readonly TimeSpan _stepDelay;

    /// <summary>Optional failure code to report instead of a successful scan (0 = success).</summary>
    public int FailureCode { get; set; }

    /// <summary>When true, the simulated script exits without ever sending Terminate (tests the host's recovery).</summary>
    public bool ExitWithoutTerminate { get; set; }

    public SimulatedScriptLauncher(string resultPly, TimeSpan? stepDelay = null)
    {
        _resultPly = resultPly;
        _stepDelay = stepDelay ?? TimeSpan.FromMilliseconds(300);
    }

    public IOI3DScriptProcess Start(string guiPipeName, IReadOnlyList<string> scriptArguments, string workingDirectory)
        => new SimulatedScript(this, guiPipeName, scriptArguments);

    private sealed class SimulatedScript : IOI3DScriptProcess
    {
        private readonly CancellationTokenSource _kill = new();
        private readonly Task _task;
        private int? _exitCode;

        public SimulatedScript(SimulatedScriptLauncher owner, string guiPipe, IReadOnlyList<string> args)
        {
            _task = Task.Run(() => RunAsync(owner, guiPipe, args, _kill.Token));
        }

        public bool HasExited => _task.IsCompleted;
        public int? ExitCode => _task.IsCompleted ? (_exitCode ?? -1) : null;
        public async Task WaitForExitAsync(CancellationToken cancellationToken) => await _task.WaitAsync(cancellationToken);
        public void KillTree() => _kill.Cancel();
        public void Dispose() => _kill.Dispose();

        private async Task RunAsync(SimulatedScriptLauncher owner, string guiPipe, IReadOnlyList<string> args, CancellationToken kill)
        {
            using var buffers = CancellationTokenSource.CreateLinkedTokenSource(kill);   // stops the pipe servers when the script ends
            try
            {
                string inbound = Guid.NewGuid().ToString(), cancel = Guid.NewGuid().ToString();
                var inboundQueue = new ConcurrentQueue<string>();
                var cancelQueue = new ConcurrentQueue<string>();
                _ = ServeLines(inbound, inboundQueue, buffers.Token);
                _ = ServeLines(cancel, cancelQueue, buffers.Token);

                async Task Send(string line)
                {
                    await Task.Delay(owner._stepDelay, kill);
                    using var client = new NamedPipeClientStream(".", guiPipe, PipeDirection.Out);
                    await client.ConnectAsync(kill);          // like PipeIO -Write: no timeout
                    byte[] b = Encoding.ASCII.GetBytes(line + "\n");
                    await client.WriteAsync(b, kill);
                }
                bool Cancelled() => cancelQueue.TryPeek(out string? c) && c == "Cancel";

                await Send("InboundPipeSetup " + inbound);
                await Send("CancelPipeSetup " + cancel);
                await Send("LogFile SIMULATED");
                string[] scanSteps =
                {
                    "Status Preparing to scan...", "Status Turning on motors...", "Status Scanning...",
                    "CameraUtilization 1", "CameraUtilization 1", "CameraUtilization 1", "CameraUtilization 1",
                    "CameraUtilization 1", "CameraUtilization 1", "CameraUtilization 1", "CameraUtilization 1",
                    "Status Shutting down...", "ScanningPortionComplete", "Status Previewing point cloud...",
                };
                foreach (string s in scanSteps)
                {
                    if (Cancelled()) { await Send("Terminate"); _exitCode = 0; return; }
                    await Send(s);
                }
                if (owner.FailureCode != 0)
                {
                    await Send("FailureCode " + owner.FailureCode);
                    await Send("Terminate"); _exitCode = 0; return;
                }
                await Send("PreviewCloud 1 SIMULATED");
                DateTime until = DateTime.Now.AddSeconds(60);
                while (!(inboundQueue.TryDequeue(out string? reply) && reply == "Continue"))
                {
                    if (Cancelled()) { await Send("Terminate"); _exitCode = 0; return; }
                    if (DateTime.Now > until) { _exitCode = 1; return; }      // a real script would wait forever
                    await Task.Delay(50, kill);
                }
                foreach (string s in new[] { "Status Building mesh...", "Status Cleaning mesh...", "Status Decimating mesh...",
                                             "Status Coloring the mesh...", "Status Preparing output point cloud...",
                                             "Status Copying files to final destination..." })
                {
                    if (Cancelled()) { await Send("Terminate"); _exitCode = 0; return; }
                    await Send(s);
                }
                // vendor argument layout: -scan port stype lampexp laserexp quality destmesh destxyz desttag
                if (args.Count >= 9)
                {
                    File.Copy(owner._resultPly, args[6], overwrite: false);
                    await File.WriteAllTextAsync(args[8], "[TagGeneral]\r\nVersion=1\r\nScannerSerial=SIMULATED\r\n", kill);
                }
                await Send("Status The scan has completed.");
                await Send("FailureCode 0");
                if (owner.ExitWithoutTerminate) { _exitCode = 0; return; }
                await Send("Terminate");
                _exitCode = 0;
            }
            catch (OperationCanceledException)
            {
                _exitCode = -1;
            }
            finally
            {
                buffers.Cancel();
            }
        }

        // Equivalent of the vendor PipeBuffer input side: accept connections forever, queue every line.
        private static Task ServeLines(string name, ConcurrentQueue<string> queue, CancellationToken kill) => Task.Run(async () =>
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                while (!kill.IsCancellationRequested)
                {
                    await server.WaitForConnectionAsync(kill);
                    using (var reader = new StreamReader(server, Encoding.ASCII, false, 1024, leaveOpen: true))
                    {
                        string? line;
                        while ((line = await reader.ReadLineAsync(kill)) != null)
                        {
                            line = line.Trim();
                            if (line.Length > 0) queue.Enqueue(line);
                        }
                    }
                    try { server.Disconnect(); } catch (InvalidOperationException) { }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        });
    }
}
