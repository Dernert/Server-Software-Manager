using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>One line on the "Verlauf" page (M6-07, mockup M6-05 board 5).</summary>
public sealed class HistoryRow
{
    public required InstallRecord Record { get; init; }
    public required string RollbackText { get; init; }
    public bool CanRollback { get; init; }

    public string TimeText => Record.Time.ToString("dd.MM. HH:mm");
    public string Software => Record.Software ?? Record.AppId;
    public string ToText => Record.Action switch
    {
        "uninstall" => "Deinstallation",
        "rollback" => "↩ " + Record.ToVersion,
        _ => Record.ToVersion ?? "",
    };

    /// <summary>ok | warn | err for the result colour.</summary>
    public string State => !Record.Success ? "err" : Record.Verified == false || Record.RebootRequired ? "warn" : "ok";

    public string ResultText => !Record.Success ? "Fehler"
        : Record.Verified == true ? "bestätigt"
        : Record.RebootRequired ? "Neustart nötig"
        : Record.Verified == false ? "nicht bestätigt"
        : "ok";
}

public sealed partial class MainViewModel
{
    public ObservableCollection<HistoryRow> HistoryRows { get; } = new();
    public bool HistoryEmpty => HistoryRows.Count == 0;

    private HistoryRow? _selectedHistory;
    public HistoryRow? SelectedHistory { get => _selectedHistory; set => Set(ref _selectedHistory, value); }

    public bool IsHistoryPage { get => Page == "history"; set { if (value) { Page = "history"; LoadHistory(); } } }

    private RelayCommand? _rollbackCommand, _verifyAuditCommand, _cleanRepoCommand;
    public RelayCommand RollbackCommand => _rollbackCommand ??= new RelayCommand(RollbackAsync, () => !IsBusy && SelectedHistory?.CanRollback == true);
    public RelayCommand VerifyAuditCommand => _verifyAuditCommand ??= new RelayCommand(VerifyAuditAsync, () => !IsBusy);
    public RelayCommand CleanRepoCommand => _cleanRepoCommand ??= new RelayCommand(CleanRepoAsync, () => !IsBusy);

    /// <summary>Last 200 history records with the rollback state (old installer in the repo, or old package version).</summary>
    private void LoadHistory()
    {
        var records = IsDemo ? DemoData.History() : InstallHistory.LoadLast(200);
        HistoryRows.Clear();
        foreach (var r in records)
        {
            var (ok, text) = RepoRetention.RollbackState(r, OldInstallerAvailable);
            HistoryRows.Add(new HistoryRow { Record = r, RollbackText = text, CanRollback = ok });
        }
        OnPropertyChanged(nameof(HistoryEmpty));
    }

    /// <summary>null = rollback possible; otherwise the reason shown in the Rollback column.</summary>
    private string? OldInstallerAvailable(string appId, string version) =>
        IsDemo ? (DemoData.RepoHas(appId, version) ? null : "Installer fehlt") : RollbackSource(appId, version, out _);

    /// <summary>
    /// Where a rollback to <paramref name="version"/> would install from: the package version, or the one repo folder that
    /// belongs to the registry version. Also re-checks the current catalog: CheckOnly or no tool installs = no rollback
    /// (review M6-07). Returns the refusal reason or null.
    /// </summary>
    private string? RollbackSource(string appId, string version, out string? source)
    {
        source = null;
        var def = _catalog.ById(appId);
        if (def == null) return "keine Zuordnung mehr";
        if (def.CheckOnly) return "nur Versionsprüfung";
        if (def.SourceKind == "package")
        {
            if (def.Package == null || PackageStore.Find(def.Package, version) == null) return "Paketversion fehlt";
            source = version;
            return null;
        }
        if (!def.Download) return "Installation über das Tool aus";
        source = RepoRetention.FindFolder(RepoRetention.RepoVersions(_settings, appId), version, def.CompareParts);
        return source == null ? "Installer fehlt" : null;
    }

    /// <summary>"Zurück auf Version …": the normal install path with the old installer (M6-07).</summary>
    private Task RollbackAsync()
    {
        var row = SelectedHistory;
        if (row is not { CanRollback: true }) return Task.CompletedTask;
        var rec = row.Record;
        var nl = Environment.NewLine;
        void Info(string text) => Dialog.Info(text, "Zurück auf Version");

        var byName = Servers.Where(s => string.Equals(s.Name, rec.Server, StringComparison.OrdinalIgnoreCase)).ToList();
        // M19: same short name twice (e.g. server and client in two OUs): never guess the target (review M19-01)
        if (byName.Count > 1) { Info($"Kein Rollback: {rec.Server} steht {byName.Count}-mal in der Liste (gleicher Name, verschiedene Geräte)."); return Task.CompletedTask; }
        var server = byName.FirstOrDefault();
        if (server == null) { Info($"Server {rec.Server} ist nicht in der Liste. Erst \"AD laden\"."); return Task.CompletedTask; }
        if (server.LastScan == null && !IsDemo) { Info($"{server.Name} ist noch nicht gescannt. Erst \"Neu scannen\"."); return Task.CompletedTask; }

        // Current catalog decides, not the state when the history line was written (review M6-07)
        string? folder = rec.FromVersion;
        if (!IsDemo && RollbackSource(rec.AppId, rec.FromVersion!, out folder) is string why) { Info($"Kein Rollback: {why}."); return Task.CompletedTask; }

        // The installation it applies to: same app id, else the same display name (demo rows have no app id)
        var current = server.Software.Where(e => string.Equals(e.AppId, rec.AppId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (current.Count == 0)
            current = server.Software.Where(e => string.Equals(e.Name, rec.Software, StringComparison.OrdinalIgnoreCase)).ToList();
        if (current.Count > 1)
        {
            Info($"{rec.Software ?? rec.AppId} ist auf {server.Name} mehrfach installiert ({string.Join(", ", current.Select(c => c.InstalledVersion))}).{nl}" +
                 "Erst eine Installation entfernen (Rechtsklick → „Deinstallieren …“).");
            return Task.CompletedTask;
        }
        // No installation left (e.g. removed after a refused downgrade): installs the old version new, same checks (review M6-07)
        var cur = current.FirstOrDefault();
        if (cur != null)
        {
            var dir = VersionUtil.Compare(cur.InstalledVersion, rec.FromVersion);
            if (dir == 0) { Info($"{server.Name} hat bereits {rec.FromVersion}."); return Task.CompletedTask; }
            // Never an upgrade from this command: the confirmation talks about an older version (review M6-07)
            if (dir < 0) { Info($"{server.Name} hat {cur.InstalledVersion}, also älter als {rec.FromVersion}. Für neuere Versionen \"Auswahl installieren …\" verwenden."); return Task.CompletedTask; }
        }

        var def = _catalog.ById(rec.AppId);
        var isPkg = def?.SourceKind == "package";
        // F-08/F-09: the repo folder for this installation's architecture ("8.0.11@x86"), or an old folder without one.
        // Always by architecture when known: winget fallback folders exist for apps without {arch} too.
        if (!IsDemo && def != null && !isPkg && !string.IsNullOrEmpty(cur?.Architecture))
        {
            folder = RepoRetention.FindFolder(RepoRetention.RepoVersions(_settings, rec.AppId), rec.FromVersion!, def.CompareParts, cur.Architecture);
            if (folder == null) { Info($"Kein Rollback: Installer {rec.FromVersion} für {cur.Architecture} fehlt im Repo."); return Task.CompletedTask; }
        }
        var entry = new SoftwareEntry
        {
            Name = cur?.Name ?? rec.Software ?? rec.AppId, Publisher = cur?.Publisher, InstalledVersion = cur?.InstalledVersion,
            Architecture = cur?.Architecture, RegistryKey = cur?.RegistryKey, AppId = rec.AppId, CompareParts = cur?.CompareParts ?? def?.CompareParts,
            Category = SoftwareCategory.Checked, Downloadable = !isPkg, IsPackage = isPkg,
            // Repo folder (source version) to install from; the registry version it must end up at
            LatestVersion = folder ?? rec.FromVersion,
            RollbackTarget = rec.FromVersion,
            // winget EXE switches from the manifest (same app, same installer family)
            LatestSilent = cur?.LatestSilent,
            LatestUri = isPkg ? $"{PackageStore.UriPrefix}{def!.Package}/{folder}" : "repo:" + rec.AppId,
        };
        if (!IsDemo && !isPkg && (RepoRetention.UsesArch(def) || RepoRetention.SplitKey(entry.LatestVersion ?? "").Arch != null) && string.IsNullOrEmpty(entry.Architecture))
        {
            Info($"Architektur von {entry.Name} auf {server.Name} unbekannt – der Installer im Repo hängt von der Architektur ab. Erst neu scannen.");
            return Task.CompletedTask;
        }
        return RunRollbackAsync(server, entry);
    }

    private async Task RunRollbackAsync(ServerInfo server, SoftwareEntry entry)
    {
        await InstallAsync(new List<(ServerInfo, List<SoftwareEntry>)> { (server, new List<SoftwareEntry> { entry }) }, null, rollback: true);
        LoadHistory();
    }

    private Task VerifyAuditAsync()
    {
        var r = AuditLog.Default.Verify();
        Dialog.Show(new DialogContent
        {
            Title = r.Ok ? "Audit-Log in Ordnung" : "Audit-Log beschädigt",
            Tone = r.Ok ? DialogTone.Ok : DialogTone.Error,
            Text = r.Ok ? $"{r.Lines} Einträge, Kette und Anker passen." : r.Message,
        });
        AuditLog.Write("audit-verify", null, null, r.Ok ? "ok" : "beschädigt", r.Message);
        return Task.CompletedTask;
    }

    /// <summary>Upper limit per cleanup, so every folder that gets deleted is listed in the confirmation.</summary>
    private const int MaxCleanupPerRun = 30;

    /// <summary>"Repo aufräumen …": lists what the retention rule would delete; deletes only after Yes (default No).</summary>
    private async Task CleanRepoAsync()
    {
        var nl = Environment.NewLine;
        // A history that cannot be read completely would drop the 90-day protection: no cleanup then (review M6-07)
        var history = new List<InstallRecord>();
        if (!IsDemo && !InstallHistory.TryLoadAll(out history, out var histError))
        {
            Dialog.Warn($"Repo wird nicht aufgeräumt: {histError}.", "Repo aufräumen");
            return;
        }
        IsBusy = true;
        List<RepoCandidate> all;
        try
        {
            var servers = Servers.ToList();
            all = IsDemo ? DemoData.RepoCandidates()
                : await Task.Run(() => RepoRetention.Candidates(_settings, servers, history, DateTime.Now, id => _catalog.ById(id)?.CompareParts));
        }
        finally { IsBusy = false; }

        if (all.Count == 0)
        {
            Dialog.Info($"Nichts aufzuräumen. Behalten werden pro App die neuesten {Math.Max(1, _settings.RepoKeepVersions)} Versionen, " +
                            "jede noch installierte und jede, auf die ein Rollback der letzten 90 Tage zurückgeht.",
                "Repo aufräumen");
            return;
        }
        // Whole versions only: x64 and x86 folders of one version go together (review F-08)
        var batch = new List<RepoCandidate>();
        foreach (var g in all.GroupBy(c => (c.AppId, RepoRetention.SplitKey(c.Version).Version)))
        {
            var items = g.ToList();
            if (batch.Count > 0 && batch.Count + items.Count > MaxCleanupPerRun) break;
            batch.AddRange(items);
        }
        static string Size(long b) => b >= 1 << 20 ? $"{b / 1048576.0:0.#} MB" : $"{Math.Max(1, b / 1024)} KB";
        var text = $"Diese {batch.Count} Repo-Ordner löschen ({Size(batch.Sum(c => c.Bytes))})?{nl}{nl}" +
                   string.Join(nl, batch.Select(c => $"  {c.AppId} {c.Version}  ({Size(c.Bytes)})")) +
                   (all.Count > batch.Count ? $"{nl}{nl}Weitere {all.Count - batch.Count} beim nächsten Aufräumen." : "") +
                   $"{nl}{nl}Danach ist für diese Versionen kein Rollback mehr möglich. Eigene Pakete werden hier nie gelöscht.";
        if (!Dialog.Ask(text, "Repo aufräumen", "Löschen", tone: DialogTone.Warn))
        {
            StatusText = "Repo aufräumen abgebrochen.";
            return;
        }
        if (IsDemo)
        {
            StatusText = $"Demo: {batch.Count} Ordner würden gelöscht (nichts gelöscht).";
            return;
        }

        var root = Path.GetFullPath(DownloadService.RepoRoot(_settings)).TrimEnd('\\') + "\\";
        int ok = 0, failed = 0;
        foreach (var c in batch)
        {
            var full = Path.GetFullPath(c.Folder);
            // Only real download folders two levels below the repo root (<Repo>\<AppId>\<Version>), checked again right
            // before the delete: no junction on the way, download.json present (review M6-07)
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full[root.Length..].Split('\\').Length != 2
                || new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint)
                || !RepoRetention.IsDownloadFolder(Path.GetDirectoryName(full)!, full)) { failed++; continue; }
            try
            {
                Directory.Delete(full, recursive: true);
                ok++;
                AuditLog.Write("repo-cleanup", null, $"{c.AppId} {c.Version}", "gelöscht", Size(c.Bytes));
            }
            catch (Exception ex)
            {
                failed++;
                Log.Error($"Repo-Ordner nicht gelöscht: {full}", ex);
                AuditLog.Write("repo-cleanup", null, $"{c.AppId} {c.Version}", "fehlgeschlagen", ex.Message);
            }
        }
        StatusText = $"Repo aufgeräumt: {ok} gelöscht" + (failed > 0 ? $", {failed} nicht gelöscht (Log)" : "");
        LoadHistory();
    }
}
