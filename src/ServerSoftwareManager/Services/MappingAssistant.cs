using System.IO;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Eine Auswahl im Zuordnungs-Assistenten.</summary>
public sealed class MappingOption
{
    /// <summary>none | winget | component | managed | eol</summary>
    public required string Kind { get; init; }
    public required string Label { get; init; }
    public WingetMatch? Match { get; init; }
    public override string ToString() => Label;
}

/// <summary>Nicht zugeordnete Software (gruppiert nach erzeugtem Match-Muster) mit Vorschlägen.</summary>
public sealed class MappingRow : ObservableObject
{
    public required string Name { get; init; }
    public string? Publisher { get; init; }
    public required string Pattern { get; init; }
    public required SoftwareEntry Sample { get; init; }
    public string Versions { get; init; } = "";
    public int ServerCount { get; init; }
    public List<MappingOption> Options { get; init; } = new();

    private MappingOption? _selected;
    public MappingOption? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Resolved = null;
            Detail = value?.Kind switch
            {
                "winget" => $"{value.Match!.Reason} ({value.Match.Score} %) · Version wird ermittelt …",
                "none" or null => "",
                _ => "wird nur angezeigt, keine Versionsprüfung",
            };
            ResolveRequested?.Invoke(this);
        }
    }

    private string _detail = "";
    public string Detail { get => _detail; set => Set(ref _detail, value); }

    /// <summary>Ergebnis der winget-Abfrage für die gewählte Option.</summary>
    public LatestInfo? Resolved { get; set; }

    public event Action<MappingRow>? ResolveRequested;
}

public static class MappingAssistant
{
    /// <summary>Vorauswahl nur bei ProductCode oder Name + Hersteller + Hauptversion.</summary>
    public const int AutoSelectScore = 95;

    /// <summary>Alle nicht zugeordneten Einträge, gruppiert; Vorschläge aus dem winget-Index (falls geladen).</summary>
    public static List<MappingRow> BuildRows(IEnumerable<ServerInfo> servers, WingetService? winget)
    {
        var items = servers.SelectMany(s => s.Software.Select(sw => (Server: s, Sw: sw)))
            .Where(x => x.Sw.Category == SoftwareCategory.Unmapped)
            .GroupBy(x => BuildMatch(x.Sw.Name), StringComparer.OrdinalIgnoreCase);

        var rows = new List<MappingRow>();
        foreach (var g in items)
        {
            var sample = g.First().Sw;
            var options = new List<MappingOption> { new() { Kind = "none", Label = "— offen lassen —" } };
            if (winget?.IsLoaded == true)
            {
                foreach (var m in winget.Find(sample).Take(4))
                    options.Add(new MappingOption
                    {
                        Kind = "winget",
                        Label = $"winget: {m.Package.Id} ({m.Package.ArpMax ?? m.Package.LatestVersion})",
                        Match = m,
                    });
            }
            options.Add(new MappingOption { Kind = "component", Label = "Komponente (mit Anwendung)" });
            options.Add(new MappingOption { Kind = "managed", Label = "extern verwaltet" });
            options.Add(new MappingOption { Kind = "eol", Label = "ohne Support" });

            rows.Add(new MappingRow
            {
                Name = sample.Name,
                Publisher = sample.Publisher,
                Pattern = g.Key,
                Sample = sample,
                Versions = string.Join(", ", g.Select(x => x.Sw.InstalledVersion).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(4)),
                ServerCount = g.Select(x => x.Server.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                Options = options,
            });
        }
        return rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Wählt sichere Vorschläge vor (ProductCode oder Name + Hersteller).</summary>
    public static void Preselect(IEnumerable<MappingRow> rows)
    {
        foreach (var r in rows)
            r.Selected = r.Options.FirstOrDefault(o => o.Kind == "winget" && o.Match!.Score >= AutoSelectScore) ?? r.Options[0];
    }

    /// <summary>Regex für den Anzeigenamen: Versionsnummern werden zu Platzhaltern, Rest exakt.</summary>
    public static string BuildMatch(string name)
    {
        const string Marker = "\u0001";
        var s = Regex.Replace(name.Trim(), @"v?\d+(\.\d+)+", Marker);
        var escaped = Regex.Escape(s).Replace(Marker, @"v?\d+(\.\d+)*");
        return "^" + escaped + "$";
    }

    public static (List<AppDefinition> Apps, List<CategoryRule> Rules) ToConfig(IEnumerable<MappingRow> rows)
    {
        var apps = new List<AppDefinition>();
        var rules = new List<CategoryRule>();
        var stamp = DateTime.Now.ToString("dd.MM.yyyy");
        foreach (var r in rows)
        {
            switch (r.Selected?.Kind)
            {
                case "winget":
                {
                    var m = r.Selected.Match!;
                    var info = r.Resolved;
                    apps.Add(new AppDefinition
                    {
                        Id = "wg-" + m.Package.Id.ToLowerInvariant(),
                        Match = r.Pattern,
                        Source = "winget",
                        WingetId = m.Package.Id,
                        // Installation nur, wenn Installer-Typ und Silent-Parameter bekannt sind
                        CheckOnly = !Installable(info),
                        Note = $"Assistent {stamp}: {m.Reason}" + (Installable(info) ? "" : " · Installation manuell (kein Silent-Parameter bekannt)"),
                    });
                    break;
                }
                case "component" or "managed" or "eol":
                    rules.Add(new CategoryRule { Category = r.Selected.Kind, Match = r.Pattern, Note = $"Assistent {stamp}" });
                    break;
            }
        }
        return (apps, rules);
    }

    /// <summary>Über das Tool installierbar: MSI, oder EXE-Installer mit bekanntem Silent-Parameter, maschinenweit.</summary>
    public static bool Installable(LatestInfo? info)
    {
        if (info?.Uri == null || info.Error != null) return false;
        return info.InstallerType switch
        {
            "msi" or "wix" => true,
            "inno" or "nullsoft" or "burn" or "exe" => !string.IsNullOrWhiteSpace(info.Silent),
            null => Uri.TryCreate(info.Uri, UriKind.Absolute, out var u) && u.AbsolutePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase),
            _ => false,   // zip, portable, msix, user:… (nur für den Benutzer)
        };
    }
}
