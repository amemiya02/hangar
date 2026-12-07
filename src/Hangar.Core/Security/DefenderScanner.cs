using System.Diagnostics;
using Hangar.Core.Domain;

namespace Hangar.Core.Security;

public sealed record DefenderScanResult(
    DefenderScanStatus Status,
    int? ExitCode,
    string Message);

/// <summary>
/// Optional on-demand Windows Defender scanner invoking MpCmdRun.exe -Scan -ScanType 3 -File &lt;path&gt;.
/// </summary>
public sealed class DefenderScanner(string? mpCmdRunOverride = null)
{
    public string? ResolveMpCmdRunPath()
    {
        if (!string.IsNullOrWhiteSpace(mpCmdRunOverride) && File.Exists(mpCmdRunOverride))
        {
            return mpCmdRunOverride;
        }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string currentPlatform = Path.Combine(programData, "Microsoft", "Windows Defender", "Platform", "CurrentVersion", "MpCmdRun.exe");
        if (File.Exists(currentPlatform))
        {
            return currentPlatform;
        }

        string platformRoot = Path.Combine(programData, "Microsoft", "Windows Defender", "Platform");
        if (Directory.Exists(platformRoot))
        {
            string? newest = Directory.EnumerateDirectories(platformRoot)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, "MpCmdRun.exe"))
                .FirstOrDefault(File.Exists);
            if (newest is not null)
            {
                return newest;
            }
        }

        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Windows Defender",
            "MpCmdRun.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    public async Task<DefenderScanResult> ScanFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return new DefenderScanResult(DefenderScanStatus.Unavailable, null, $"Target '{fullPath}' does not exist.");
        }

        string? mpCmdRun = ResolveMpCmdRunPath();
        if (mpCmdRun is null)
        {
            return new DefenderScanResult(DefenderScanStatus.Unavailable, null, "Windows Defender MpCmdRun.exe is not available on this host.");
        }

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = mpCmdRun,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.StartInfo.ArgumentList.Add("-Scan");
        proc.StartInfo.ArgumentList.Add("-ScanType");
        proc.StartInfo.ArgumentList.Add("3");
        proc.StartInfo.ArgumentList.Add("-File");
        proc.StartInfo.ArgumentList.Add(fullPath);
        proc.StartInfo.ArgumentList.Add("-DisableRemediation");

        proc.Start();
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

        await proc.WaitForExitAsync(cancellationToken);
        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        // MpCmdRun.exe exit codes: 0 = no threats found, 2 = threat detected.
        return proc.ExitCode switch
        {
            0 => new DefenderScanResult(DefenderScanStatus.Clean, 0, "Windows Defender scan passed (no threats detected)."),
            2 => new DefenderScanResult(DefenderScanStatus.ThreatDetected, 2, $"Windows Defender detected a threat! {stdout.Trim()} {stderr.Trim()}".Trim()),
            _ => new DefenderScanResult(DefenderScanStatus.Unavailable, proc.ExitCode, $"MpCmdRun exited with code {proc.ExitCode}: {stderr.Trim()}")
        };
    }
}
