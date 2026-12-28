using System.Diagnostics;
using System.Runtime.InteropServices;

namespace nb.Shell;

public class ShellEnvironment
{
    // Where shell commands execute; starts as the directory nb was launched in
    public string ShellCwd { get; private set; }

    public string ShellPath { get; }
    public string ShellName { get; }

    private ShellEnvironment(string cwd, string shellPath, string shellName)
    {
        ShellCwd = cwd;
        ShellPath = shellPath;
        ShellName = shellName;
    }

    public static ShellEnvironment Detect()
    {
        var (shellPath, shellName) = DetectShell();
        return new ShellEnvironment(Directory.GetCurrentDirectory(), shellPath, shellName);
    }

    public void SetCwd(string path)
    {
        var resolved = Path.GetFullPath(path, ShellCwd);
        if (!Directory.Exists(resolved))
            throw new DirectoryNotFoundException($"Directory not found: {resolved}");
        ShellCwd = resolved;
    }

    private static (string path, string name) DetectShell()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // nb requires Git Bash on Windows. PowerShell is not supported because
            // models routinely mix bash and PowerShell idioms when the tool is named
            // "bash", producing broken commands.
            var gitBash = FindGitBash();
            if (gitBash == null)
            {
                throw new InvalidOperationException(
                    "nb requires Git Bash on Windows, but bash.exe was not found. " +
                    "Install Git for Windows from https://git-scm.com/download/win " +
                    "(bash.exe is typically at C:\\Program Files\\Git\\bin\\bash.exe).");
            }
            return (gitBash, "bash");
        }

        // Unix: use SHELL env var
        var shell = Environment.GetEnvironmentVariable("SHELL") ?? "/bin/sh";
        var shellName = Path.GetFileName(shell);
        return (shell, shellName);
    }

    private static string? FindGitBash()
    {
        var candidates = new[]
        {
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files (x86)\Git\bin\bash.exe",
        };
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        // Fall back to PATH lookup (e.g. chocolatey, scoop, custom install)
        var onPath = TryFindCommand("bash");
        if (onPath != null && onPath.EndsWith("bash.exe", StringComparison.OrdinalIgnoreCase))
            return onPath;
        return null;
    }

    private static string? TryFindCommand(string command)
    {
        var whichCmd = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "where" : "which";
        var result = TryRunCommand(whichCmd, command);
        return string.IsNullOrWhiteSpace(result) ? null : result.Split('\n')[0].Trim();
    }

    private static string? TryRunCommand(string command, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null) return null;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);

            return process.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }
}
