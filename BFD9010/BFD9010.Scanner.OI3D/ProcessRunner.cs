using System.Diagnostics;

namespace BFD9010.Scanner.OI3D;

internal static class ProcessRunner
{
    /// <summary>Runs a console program, optionally feeding binary stdin, and captures stdout as bytes.</summary>
    public static async Task<(int ExitCode, byte[] Stdout, string Stderr)> RunAsync(
        string fileName, IEnumerable<string> arguments, string workingDirectory, byte[]? stdin,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            CreateNoWindow = true,
        };
        foreach (string a in arguments) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {fileName}");
        using var stdout = new MemoryStream();
        Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(stdout, cancellationToken);
        Task<string> readErr = process.StandardError.ReadToEndAsync(cancellationToken);
        if (stdin != null)
        {
            await process.StandardInput.BaseStream.WriteAsync(stdin, cancellationToken);
            process.StandardInput.Close();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(fileName)} did not finish within {timeout.TotalSeconds:0} s");
        }
        await copyOut;
        string stderr = await readErr;
        return (process.ExitCode, stdout.ToArray(), stderr);
    }

    /// <summary>Lists running processes whose executable lives under <paramref name="directory"/>.</summary>
    public static List<Process> ProcessesUnder(string directory, DateTime startedAfter)
    {
        var result = new List<Process>();
        foreach (Process p in Process.GetProcesses())
        {
            try
            {
                string? path = p.MainModule?.FileName;
                if (path != null && path.StartsWith(directory, StringComparison.OrdinalIgnoreCase) && p.StartTime >= startedAfter)
                {
                    result.Add(p);
                    continue;
                }
            }
            catch
            {
                // Access denied or process exited: ignore.
            }
            p.Dispose();
        }
        return result;
    }
}
