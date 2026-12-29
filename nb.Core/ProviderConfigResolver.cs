using Microsoft.Extensions.Configuration;

namespace nb;

/// <summary>
/// Pure config resolution for the active provider's engine knobs — shared by the
/// facade's <see cref="NbRuntime"/> and the CLI's inline wiring. Lives in nb.Core so
/// there's no engine→CLI dependency (these were on <c>Program</c> before the split).
/// </summary>
internal static class ProviderConfigResolver
{
    public static EntrySettings ResolveSettings(IConfiguration config, string providerName) => new(
        ResolveProviderInt(config, providerName, "MaxContextTokens", 128000),
        ResolveProviderInt(config, providerName, "MaxOutputTokens", DefaultMaxOutputTokens),
        ResolveProviderFloat(config, providerName, "Temperature"),
        ResolveProviderFloat(config, providerName, "PresencePenalty"),
        // GPT-family models do better with apply_patch than with edit_file, and confuse
        // the two when both are offered, so an entry can pick one. Deprecated 2026-08-15
        // in favour of the codex costume; un-deprecated when it retired
        // (plans/agent-neutral-runs.md item 5).
        string.Equals(FindEntry(config, providerName)?["EditToolStyle"], "ApplyPatch", StringComparison.OrdinalIgnoreCase));

    private static IConfigurationSection? FindEntry(IConfiguration config, string providerName) =>
        config.GetSection("ChatProviders").GetChildren()
            .FirstOrDefault(p => string.Equals(p["Name"], providerName, StringComparison.OrdinalIgnoreCase));

    private static float? ResolveProviderFloat(IConfiguration config, string providerName, string key)
    {
        var value = FindEntry(config, providerName)?[key];
        return float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    // A reply's output cap, thinking included. 10,000 is too small for a thinking model
    // asked for a whole program, and too large for some older models, which refuse the
    // request: so it is the entry's to raise, not a new default for every provider.
    public const int DefaultMaxOutputTokens = 10000;

    // The entry's value, else the top-level key, else the default.
    private static int ResolveProviderInt(IConfiguration config, string providerName, string key, int fallback)
    {
        if (int.TryParse(FindEntry(config, providerName)?[key], out var providerValue))
            return providerValue;
        return int.TryParse(config[key], out var value) ? value : fallback;
    }

    // Write both keys: most providers read "Model", but classic AzureOpenAI reads
    // "ChatDeploymentName". Setting both lets a program's `model` directive land
    // whichever field the provider reads, without knowing the provider kind.
    public static void OverrideProviderModel(IConfiguration config, string providerName, string model)
    {
        var children = config.GetSection("ChatProviders").GetChildren().ToList();
        for (int i = 0; i < children.Count; i++)
            if (string.Equals(children[i]["Name"], providerName, StringComparison.OrdinalIgnoreCase))
            {
                config[$"ChatProviders:{i}:Model"] = model;
                config[$"ChatProviders:{i}:ChatDeploymentName"] = model;
                return;
            }
    }
}
