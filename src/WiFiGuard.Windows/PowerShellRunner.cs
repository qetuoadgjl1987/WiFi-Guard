using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed record ProcessResult(int ExitCode, string Output, bool TimedOut);
public sealed class PowerShellRunner
{
    public async Task<ProcessResult> RunAsync(string fixedScript, object input, int timeoutSeconds, CancellationToken cancellationToken)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","WindowsPowerShell","v1.0","powershell.exe");
        var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(
            "[Console]::InputEncoding=[Text.UTF8Encoding]::new($false);[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);$ErrorActionPreference='Stop';" + fixedScript)));
        using var process = new Process { StartInfo = info };
        process.Start();
        // Drain both pipes concurrently. Never print script output/errors containing local identifiers.
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input));
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree:true); } catch (InvalidOperationException) { }
            // Killing the client does not establish cancellation of a device operation.
            try { await Task.WhenAll(output,errors).WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException) { }
            return new(-1,"",true);
        }
        await errors;
        return new(process.ExitCode,await output,false);
    }
}
