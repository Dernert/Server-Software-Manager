using System.Linq;

namespace ServerSoftwareManager.Services;

/// <summary>Look of a dialog, a pill or a result group (F-11). Maps to the theme's Ok/Warn/Err/Accent brushes.</summary>
public enum DialogTone { Info, Ok, Warn, Error, Question, Neutral }

public sealed record DialogPill(string Text, DialogTone Tone);

/// <summary>One result row before grouping: the reason is the group key, the item is the row text.</summary>
public sealed record ResultLine(DialogTone Tone, string Reason, string Item);

public sealed record DialogGroup(DialogTone Tone, string Reason, IReadOnlyList<string> Items);

/// <summary>
/// Everything the themed dialog shows (F-11). Pure data: no UI types, so grouping and the plain-text copy
/// are testable in the self-test.
/// </summary>
public sealed class DialogContent
{
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public DialogTone Tone { get; init; } = DialogTone.Info;
    public string? Text { get; init; }
    /// <summary>Counts for the clipboard text only; the dialog no longer shows them (F-25).</summary>
    public IReadOnlyList<DialogPill> Pills { get; init; } = Array.Empty<DialogPill>();
    public IReadOnlyList<DialogGroup> Groups { get; init; } = Array.Empty<DialogGroup>();
    /// <summary>Lines under the groups (reboot, cancel); shown muted, warnings in the warn color.</summary>
    public IReadOnlyList<(string Text, DialogTone Tone)> Notes { get; init; } = Array.Empty<(string, DialogTone)>();
    public string? LogPath { get; init; }
    /// <summary>Null: one "OK" button. Set: a question; <see cref="No"/> is the default button (safety rule).</summary>
    public string? Yes { get; init; }
    public string No { get; init; } = "Cancel";
    /// <summary>Optional check box above the buttons (M15-03: "Trotz ausstehendem Neustart installieren"); off by default.</summary>
    public string? Option { get; init; }
    public bool OptionChecked { get; set; }

    /// <summary>Full text for the clipboard: every item, also the collapsed ones.</summary>
    public string PlainText()
    {
        var nl = Environment.NewLine;
        var parts = new List<string> { Title };
        if (!string.IsNullOrWhiteSpace(Subtitle)) parts.Add(Subtitle!);
        if (Pills.Count > 0) parts.Add(string.Join(" · ", Pills.Select(p => p.Text)));
        if (!string.IsNullOrWhiteSpace(Text)) parts.Add(Text!);
        foreach (var g in Groups)
            parts.Add($"{ResultGroups.ToneLabel(g.Tone)} ({g.Items.Count}): {g.Reason}{nl}" + string.Join(nl, g.Items.Select(i => "  " + i)));
        foreach (var n in Notes) parts.Add(n.Text);
        if (LogPath != null) parts.Add("Log: " + LogPath);
        return string.Join(nl + nl, parts);
    }
}

public static class ResultGroups
{
    /// <summary>Errors first, then open/warnings, skipped, confirmed.</summary>
    private static int Rank(DialogTone t) => t switch
    {
        DialogTone.Error => 0,
        DialogTone.Warn => 1,
        DialogTone.Neutral => 2,
        DialogTone.Info or DialogTone.Question => 3,
        _ => 4,
    };

    /// <summary>
    /// Rows with the same tone and reason form one group, so a reason that hits eleven packages is shown once
    /// (owner 2026-11-27). Groups: by tone rank, then larger first, then first appearance; items keep input order.
    /// </summary>
    public static List<DialogGroup> Group(IEnumerable<ResultLine> lines)
    {
        var list = lines.Select((l, i) => (Line: l, Index: i, Reason: Normalize(l.Reason))).ToList();
        return list.GroupBy(x => (x.Line.Tone, Key: x.Reason.ToUpperInvariant()))
            .Select(g => (Group: new DialogGroup(g.Key.Tone, g.First().Reason, g.Select(x => x.Line.Item).ToList()), First: g.Min(x => x.Index)))
            .OrderBy(x => Rank(x.Group.Tone)).ThenByDescending(x => x.Group.Items.Count).ThenBy(x => x.First)
            .Select(x => x.Group).ToList();
    }

    /// <summary>Whitespace collapsed, line breaks and trailing dot removed; empty becomes "no message".</summary>
    public static string Normalize(string? reason)
    {
        var s = string.Join(" ", (reason ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
        return s.Length == 0 ? "no message" : s;
    }

    public static string ToneLabel(DialogTone t) => t switch
    {
        DialogTone.Error => "Error",
        DialogTone.Warn => "Open",
        DialogTone.Neutral => "Skipped",
        DialogTone.Ok => "OK",
        _ => "Note",
    };

    /// <summary>"SVR-DC01 · 12 Pakete" or "3 Server · 12 Pakete".</summary>
    public static string Subtitle(IEnumerable<string> servers, int count, string one = "package", string many = "packages")
    {
        var s = servers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var who = s.Count == 1 ? s[0] : $"{s.Count} servers";
        return $"{who} · {count} {(count == 1 ? one : many)}";
    }

    /// <summary>Overall tone of a result: error if any failed, warn if any open, else ok.</summary>
    public static DialogTone Overall(int failed, int open) => failed > 0 ? DialogTone.Error : open > 0 ? DialogTone.Warn : DialogTone.Ok;
}
