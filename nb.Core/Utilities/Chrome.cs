using Spectre.Console;

namespace nb.Utilities;

/// <summary>
/// The console a session's status lines go to. Each session has its own, so concurrent
/// sessions never write to each other's sink; nothing in nb.Core writes to the
/// process-global <see cref="AnsiConsole"/>.
/// </summary>
public static class Chrome
{
    /// <summary>A console over <paramref name="sink"/>; null discards everything.</summary>
    public static IAnsiConsole For(TextWriter? sink)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(sink ?? TextWriter.Null) });

        // Spectre does not read NO_COLOR (https://no-color.org) itself.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
            console.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        return console;
    }
}
