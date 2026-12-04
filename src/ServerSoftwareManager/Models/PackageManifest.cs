using System.Collections.Generic;

namespace ServerSoftwareManager.Models;

/// <summary>How the tool recognises an installed package in the uninstall keys (ADR 0005).</summary>
public sealed class PackageDetect
{
    /// <summary>Regex on DisplayName, like apps.json "Match". Required.</summary>
    public string? Match { get; set; }

    /// <summary>MSI ProductCode {GUID}; optional, used for uninstall and as a stronger match later.</summary>
    public string? ProductCode { get; set; }
}

/// <summary>Who approved an unsigned installer, and when (ADR 0005 §5).</summary>
public sealed class PackageApproval
{
    public string User { get; set; } = "";
    public DateTime Time { get; set; }

    /// <summary>SHA256 of the installer the approval was given for; other bytes are not covered (review M9-04, round 2).</summary>
    public string? InstallerSha256 { get; set; }
}

/// <summary>Packages\&lt;Id&gt;\&lt;Version&gt;\package.json (ADR 0005).</summary>
public sealed class PackageManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Publisher { get; set; }

    /// <summary>Installer file, relative to the version folder.</summary>
    public string Installer { get; set; } = "";

    /// <summary>msi, msp or exe; must match the installer's extension.</summary>
    public string Kind { get; set; } = "";

    public string? Silent { get; set; }

    /// <summary>MST files, relative to the version folder (MSI only).</summary>
    public List<string> Transforms { get; set; } = new();

    public PackageDetect Detect { get; set; } = new();

    /// <summary>Exit codes that count as success in addition to 0, 3010 and 1641.</summary>
    public List<int> SuccessCodes { get; set; } = new();

    public string? UninstallSilent { get; set; }

    /// <summary>Every file of the package: relative path → SHA256 (hex), pinned when the package is built.</summary>
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set when the owner approved an unsigned installer for this package.</summary>
    public PackageApproval? UnsignedApproved { get; set; }

    public DateTime Created { get; set; }
    public string? Note { get; set; }
}
