using System.Runtime.Loader;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Spectre.Console;
using nb.Utilities;

namespace nb.Providers;

public class ProviderManager
{
    private readonly List<IChatClientProvider> _providers = new();
    private readonly string _providersDirectory;

    /// <summary>
    /// Time this run spent blocked on a provider. A ProviderManager is built once per
    /// run, so every client it hands out — including mid-program swaps — accumulates into one total without threading a parameter through the
    /// evaluator.
    /// </summary>
    public ProviderTime ProviderTime { get; } = new();

    // A library host's AppContext.BaseDirectory is its own output dir, which has no
    // providers/ — so the directory is injectable (from NbOptions/config) and only
    // defaults to the executable-relative path for the CLI. See
    // plans/composable-cli-reorientation.md (Phase 6b).
    private readonly IAnsiConsole _console;

    public ProviderManager(string? providersDirectory = null, IAnsiConsole? console = null)
    {
        _console = console ?? Chrome.For(null);
        _providersDirectory = providersDirectory ?? Path.Combine(AppContext.BaseDirectory, "providers");
        LoadExternalProviders();
    }

    private void LoadExternalProviders()
    {
        if (!Directory.Exists(_providersDirectory))
            return;

        var providerDirs = Directory.GetDirectories(_providersDirectory);

        foreach (var providerDir in providerDirs)
        {
            var dirName = Path.GetFileName(providerDir);
            var dllFiles = Directory.GetFiles(providerDir, "*.dll")
                .Where(f => !f.EndsWith("nb.Providers.Abstractions.dll", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            foreach (var dllFile in dllFiles)
            {
                try
                {
                    // Create isolated AssemblyLoadContext for this provider
                    var loadContext = new AssemblyLoadContext($"Provider_{dirName}_{Path.GetFileNameWithoutExtension(dllFile)}", isCollectible: false);

                    // Handle assembly resolution for dependencies in the provider directory
                    loadContext.Resolving += (context, assemblyName) =>
                    {
                        var assemblyPath = Path.GetFullPath(Path.Combine(providerDir, assemblyName.Name + ".dll"));
                        if (File.Exists(assemblyPath))
                        {
                            return context.LoadFromAssemblyPath(assemblyPath);
                        }
                        return null;
                    };

                    var assembly = loadContext.LoadFromAssemblyPath(Path.GetFullPath(dllFile));
                    var providerTypes = assembly.GetTypes()
                        .Where(t => t.IsClass && !t.IsAbstract && typeof(IChatClientProvider).IsAssignableFrom(t));

                    foreach (var providerType in providerTypes)
                    {
                        var provider = (IChatClientProvider)Activator.CreateInstance(providerType)!;
                        _providers.Add(provider);
                    }
                }
                catch (Exception ex)
                {
                    // Surface the failure (to the facade's redirected sink) so a host can
                    // see why a provider it expected isn't available — was silent before.
                    _console.MarkupLine($"[{UIColors.SpectreMuted}]provider load skipped: {Markup.Escape(Path.GetFileName(dllFile))} — {Markup.Escape(ex.Message)}[/]");
                }
            }
        }
    }

    public IChatClient? TryCreateChatClient(IConfiguration config, string? specificProviderName = null)
    {
        var activeProviderName = specificProviderName ?? config["ActiveProvider"];
        var entries = ProviderEntries.ReadAll(config);

        if (string.IsNullOrEmpty(activeProviderName))
        {
            _console.MarkupLine($"[{UIColors.SpectreError}]No active provider specified in configuration (ActiveProvider)[/]");
            _console.MarkupLine($"[{UIColors.SpectreMuted}]Configured entries: {FormatList(entries.Select(e => e.Label))}[/]");
            return null;
        }

        WarnOnDuplicateLabels(entries);

        // The config entry is what the user selects, so resolve it first -- the
        // implementation behind it is an implementation detail of the entry.
        var entry = ProviderEntries.Find(entries, activeProviderName);

        if (entry == null)
        {
            _console.MarkupLine($"[{UIColors.SpectreError}]No configuration found for provider '{activeProviderName}' in ChatProviders array[/]");
            _console.MarkupLine($"[{UIColors.SpectreMuted}]Configured entries: {FormatList(entries.Select(e => e.Label))}[/]");
            return null;
        }

        var providerConfig = entry.Config;
        var provider = _providers.FirstOrDefault(p =>
            string.Equals(p.Name, entry.Implementation, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
        {
            // Name the field that actually failed. Reporting only the entry name reads as
            // "the DLL didn't load" and sends you inspecting providers/ for a while.
            if (entry.IsAliased)
            {
                _console.MarkupLine($"[{UIColors.SpectreError}]Entry '{entry.Label}' names provider implementation '{entry.Implementation}' (via \"{ProviderEntries.ImplementationKey}\"), which is not loaded[/]");
            }
            else
            {
                _console.MarkupLine($"[{UIColors.SpectreError}]Entry '{entry.Label}' names no known provider implementation[/]");
                _console.MarkupLine($"[{UIColors.SpectreMuted}]Add a \"{ProviderEntries.ImplementationKey}\" field naming one, or rename the entry to match.[/]");
            }

            _console.MarkupLine($"[{UIColors.SpectreMuted}]Loaded implementations: {FormatList(_providers.Select(p => p.Name))}[/]");
            return null;
        }

        if (!provider.CanCreate(providerConfig))
        {
            var missingKeys = provider.RequiredConfigKeys
                .Where(key => string.IsNullOrEmpty(providerConfig[key]))
                .ToArray();

            _console.MarkupLine($"[{UIColors.SpectreError}]Entry '{entry.Label}' is missing configuration required by '{provider.Name}':[/]");
            foreach (var key in missingKeys)
            {
                _console.MarkupLine($"[{UIColors.SpectreMuted}]  - {key}[/]");
            }
            return null;
        }

        try
        {
            // Every caller reaches a client through here (facade, CLI, mid-run
            // provider swaps), so this is the one place retry has to be applied.
            return RetryingChatClient.Wrap(provider.CreateClient(providerConfig), config, providerConfig, ProviderTime, _console);
        }
        catch (Exception ex)
        {
            _console.MarkupLine($"[{UIColors.SpectreError}]Failed to create client for '{entry.Label}': {Markup.Escape(ex.Message)}[/]");
            return null;
        }
    }

    public IEnumerable<string> GetAvailableProviders() => _providers.Select(p => p.Name);

    /// <summary>
    /// Entry labels that are actually selectable — those whose implementation is loaded.
    /// </summary>
    public IEnumerable<string> GetConfiguredProviders(IConfiguration config) =>
        ProviderEntries.ReadAll(config)
            .Where(e => FindImplementation(e) != null)
            .Select(e => e.Label);

    private IChatClientProvider? FindImplementation(ProviderEntry entry) =>
        _providers.FirstOrDefault(p =>
            string.Equals(p.Name, entry.Implementation, StringComparison.OrdinalIgnoreCase));

    private void WarnOnDuplicateLabels(List<ProviderEntry> entries)
    {
        foreach (var label in ProviderEntries.DuplicateLabels(entries))
        {
            _console.MarkupLine($"[{UIColors.SpectreWarning}]Warning: more than one ChatProviders entry is named '{label}'; only the first is used[/]");
        }
    }

    private static string FormatList(IEnumerable<string> names)
    {
        var sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        return sorted.Count > 0 ? string.Join(", ", sorted) : "(none)";
    }
}