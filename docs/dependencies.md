# Approved dependencies

Every third-party dependency needs the owner's OK (project rule).
Add a row in the same commit that adds the dependency. Pin exact versions; a version
must be at least two weeks old when added.

Rows marked "retroactive" were in use before this ledger existed (M1–M18). The owner
approved bringing the project in line with the project rules on 2026-11-18; these rows record
that state. Review them when you touch the dependency.

## Toolchain (developer PC)

| Name | Version | Source | Approved | Purpose |
|---|---|---|---|---|
| .NET SDK | 8.0.428 | already installed, `C:\Program Files\dotnet` | retroactive 2026-11-18 | build, publish |

## NuGet packages (ship in the EXE)

| Package | Version | License | Approved | Purpose |
|---|---|---|---|---|
| System.DirectoryServices | 8.0.0 | MIT | retroactive 2026-11-18 | LDAP query of AD servers |
| System.ServiceProcess.ServiceController | 8.0.1 | MIT | retroactive 2026-11-18 | service status |
| YamlDotNet | 16.3.0 | MIT | retroactive 2026-11-18 | read winget manifests |

## Runtime tools on the admin PC (not shipped, installed by the admin)

| Tool | Version | License | Approved | Purpose |
|---|---|---|---|---|
| PowerShell module Evergreen | latest from PSGallery (`Install-Module Evergreen`, the tool can update it) | MIT | retroactive 2026-11-18 | latest version lookup |
| PsExec64.exe (Sysinternals) | admin's choice, optional | Sysinternals license (not redistributed) | retroactive 2026-11-18 | install fallback without WinRM |

## Online sources the tool reads at runtime (read-only, HTTPS)

| Source | Setting | Purpose |
|---|---|---|
| Evergreen app sources (vendor sites) | `EvergreenModulePath` | latest versions and download URLs |
| winget CDN `https://cdn.winget.microsoft.com/cache` (`source2.msix`, Microsoft-signed) | `WingetCdn`, `UseWinget` | catalog and manifests |
| GitHub REST API (releases) | `apps.json` `Source: github` | latest releases |
| Vendor download pages and fixed URLs | `apps.json` `Source: url / web` | latest versions |
| endoflife.date `https://endoflife.date/api/v1/products/{product}/` | `EolApiUrl` | support end |
| dbatools build reference `https://dataplat.github.io/assets/dbatools-buildref-index.json` | `SqlBuildRefUrl` | SQL Server build rating |

No inventory, server names or versions leave the network; requests only reveal which
products are checked (PLAN.md M12).
