using System.Diagnostics;

namespace CaptureIt.Cross;

internal static class NativeTool
{
    public static bool Exists(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(p => !string.IsNullOrWhiteSpace(p) && File.Exists(Path.Combine(p, exe)));

    // Pass filenames and region strings as individual arguments, including spaces and quotes.
    public static async Task<int> RunAsync(string exe, string[] args, int timeoutMs = 120_000,
        string? inputFile = null)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = inputFile != null
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var input = inputFile == null ? null : File.OpenRead(inputFile);
        using var process = Process.Start(info);
        if (process == null) return -1;
        using var timeout = new CancellationTokenSource(timeoutMs);
        try
        {
            if (input != null)
            {
                await input.CopyToAsync(process.StandardInput.BaseStream, timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}
