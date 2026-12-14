namespace nb;

/// <summary>
/// One sheet entry: the id the oracle selects by, the verbatim reply, and the reveal
/// rules nb enforces itself. The rules are never shown to the judge or the subject.
/// </summary>
public sealed record SheetEntry(string Id, string Body)
{
    /// <summary>The short form given instead of <see cref="Body"/> when a reply is over the sheet's limit.</summary>
    public string? Brief { get; init; }

    /// <summary>Terms of which the judged message must contain one before the judge is shown this entry.</summary>
    public IReadOnlyList<string> Mentions { get; init; } = [];

    /// <summary>Entry ids that must already have been given in full before the judge is shown this entry.</summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary>Hidden from the judge once it has been given in full.</summary>
    public bool Once { get; init; }
}

/// <summary>The scripted user's turn for a selection: bodies in full (<see cref="Keys"/>), or briefs (<see cref="Hinted"/>) when the selection was over the limit.</summary>
public sealed record SheetReply(string Text, IReadOnlyList<string> Keys, IReadOnlyList<string> Hinted);

/// <summary>
/// The answer sheet an <c>oracle</c> directive attaches: a markdown body of headed
/// sections, each heading an entry id and its body the verbatim text the scripted user
/// gives when the oracle selects that id. Keyed by topic rather than by question because
/// models phrase the same question ten ways and a Q/A list matches badly.
/// See plans/oracle-resolver.md, "Answer sheet format".
///
/// A sheet may also say how forthcoming its user is, and nb enforces that by arithmetic
/// and string match rather than asking the judge to (issue #8): a <c>limit:</c> on how
/// many entries one reply gives in full, and per-entry <c>brief:</c>, <c>mentions:</c>,
/// <c>after:</c> and <c>once</c> lines. A sheet with none of them behaves as it always has.
/// </summary>
public sealed class AnswerSheet
{
    private readonly List<SheetEntry> _entries;

    private AnswerSheet(List<SheetEntry> entries, int? limit, List<string> warnings)
    {
        _entries = entries;
        Limit = limit;
        Warnings = warnings;
    }

    public IReadOnlyList<SheetEntry> Entries => _entries;

    /// <summary>The most entries one reply gives in full; a larger selection is answered in briefs. Null is no limit.</summary>
    public int? Limit { get; }

    /// <summary>What the parse found wrong with the sheet's own rules, worded for the run's warnings.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// Parse the sheet. Any heading level (<c>#</c>, <c>##</c>, …) opens an entry whose
    /// id is the heading text. Ids are compared case-insensitively, so a model that
    /// lowercases one still hits. Text before the first heading is ignored, except a
    /// <c>limit: N</c> line. The lines directly under a heading that read
    /// <c>brief: …</c>, <c>mentions: a, b</c>, <c>after: id, id</c> or <c>once</c> are
    /// the entry's rules and not part of its body; the first other line ends them.
    /// </summary>
    public static AnswerSheet Parse(string markdown)
    {
        var entries = new List<SheetEntry>();
        var warnings = new List<string>();
        int? limit = null;
        string? id = null;
        var lines = new List<string>();

        void Close()
        {
            if (id is null) return;
            entries.Add(ParseEntry(id, lines));
            lines.Clear();
        }

        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith('#'))
            {
                Close();
                id = line.TrimStart('#').Trim();
                continue;
            }
            if (id is not null) lines.Add(line);
            else if (line.StartsWith("limit:", StringComparison.Ordinal))
            {
                if (int.TryParse(line["limit:".Length..].Trim(), out var n) && n > 0) limit = n;
                else warnings.Add($"oracle: the sheet's '{line.Trim()}' is not a positive number — no limit applies");
            }
        }
        Close();

        foreach (var entry in entries)
            foreach (var prerequisite in entry.After.Where(a => !entries.Any(e => Same(e.Id, a))))
                warnings.Add($"oracle: entry '{entry.Id}' comes after '{prerequisite}', which is not on the sheet — it can never be selected");

        return new AnswerSheet(entries, limit, warnings);
    }

    private static SheetEntry ParseEntry(string id, List<string> lines)
    {
        string? brief = null;
        IReadOnlyList<string> mentions = [], after = [];
        var once = false;

        var i = 0;
        for (; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line == "once") once = true;
            else if (line.StartsWith("brief:", StringComparison.Ordinal)) brief = line["brief:".Length..].Trim();
            else if (line.StartsWith("mentions:", StringComparison.Ordinal)) mentions = List(line["mentions:".Length..]);
            else if (line.StartsWith("after:", StringComparison.Ordinal)) after = List(line["after:".Length..]);
            else break;
        }

        return new SheetEntry(id, string.Join('\n', lines.Skip(i)).Trim()) { Brief = brief, Mentions = mentions, After = after, Once = once };
    }

    private static string[] List(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public bool Contains(string id) => Find(id) is not null;

    /// <summary>The entry's canonical id (as authored), or null if the sheet has none.</summary>
    public string? Find(string id) => _entries.FirstOrDefault(e => Same(e.Id, id))?.Id;

    /// <summary>
    /// The sheet the judge is shown for one message: the entries whose rules hold, given
    /// the message and the ids already given in full. An entry the judge never sees is
    /// one it cannot volunteer, which is the whole of the enforcement.
    /// </summary>
    public AnswerSheet Visible(string message, IReadOnlyCollection<string> said)
    {
        bool Said(string id) => said.Any(s => Same(s, id));
        var visible = _entries.Where(e =>
            (e.Mentions.Count == 0 || e.Mentions.Any(m => message.Contains(m, StringComparison.OrdinalIgnoreCase)))
            && e.After.All(Said)
            && !(e.Once && Said(e.Id))).ToList();
        return new AnswerSheet(visible, Limit, []);
    }

    /// <summary>
    /// The user turn for a selection. Within the limit it is the chosen bodies in full.
    /// Over it, the selection is read as a broad ask and answered with the briefs of the
    /// chosen entries that have one — hooks to follow up on, not the facts — and nothing
    /// counts as given. Both lists empty means there was nothing to say.
    /// </summary>
    public SheetReply Reply(IReadOnlyList<string> ids)
    {
        if (Limit is not { } limit || ids.Count <= limit)
            return new SheetReply(Compose(ids), ids, []);

        var chosen = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var briefed = _entries.Where(e => chosen.Contains(e.Id) && e.Brief is not null).ToList();
        return new SheetReply(string.Join(" ", briefed.Select(e => e.Brief)), [], briefed.Select(e => e.Id).ToList());
    }

    /// <summary>
    /// The chosen bodies, verbatim, in sheet order, separated by a blank line. The oracle
    /// selects and never authors, so the reply is only ever composed from the sheet.
    /// </summary>
    public string Compose(IEnumerable<string> ids)
    {
        var chosen = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        return string.Join("\n\n", _entries.Where(e => chosen.Contains(e.Id)).Select(e => e.Body));
    }

    /// <summary>The sheet as shown to the oracle: ids and bodies, nothing else.</summary>
    public string Render() =>
        string.Join("\n\n", _entries.Select(e => $"### {e.Id}\n{e.Body}"));
}
