# Server Software Manager

Agentless Windows desktop tool for admins: inventory the software on the Windows servers of an
Active Directory domain, compare it against the latest versions, download and verify installers,
and install, update or remove software remotely. It also documents servers (system, patches,
roles, services, SQL Server, event logs) and handles Windows Updates.

> The user interface is **German**. Status: beta (0.x). Use it on a test server first.

![Packages page (demo mode)](docs/screenshots/m9-04-pakete.png)

## Features
- **Servers from AD** via LDAP (no RSAT needed), optional clients (inventory only).
- **Reachability**: ping, WinRM (5985/5986), RPC/SMB.
- **Inventory** from the registry uninstall keys over WinRM or Remote Registry (never `Win32_Product`).
- **Latest versions** from [Evergreen](https://github.com/aaronparker/evergreen), winget, GitHub releases
  and vendor pages; support end from endoflife.date.
- **Downloads** into a local repository, checked by SHA256 (where available) and Authenticode.
- **Remote install / update / uninstall / rollback** over WinRM (optional PsExec fallback), with
  pre-checks (disk, pending reboot, running processes), pilot groups and an append-only audit log.
- **Own packages** from your own installers (MSI/EXE, transforms, extra files, checksums).
- **Windows Updates**: search, install (one-time SYSTEM scheduled task), reboot button,
  maintenance windows.
- **HTML report** per server and per app; command line for scheduled runs.
- **Demo mode** with sample data when the PC is not in a domain.

## Safety
- Read-only by default. Every change shows a summary with default button **No**.
- Never reboots on its own. The only exception: a maintenance window with "reboot afterwards"
  ticked per server and a reboot actually pending.
- A started installer is never cancelled or killed.
- Credentials stay in memory (`SecureString`) or in the Windows Credential Manager, never in files,
  logs or command lines.
- No telemetry. HTTPS only. Network access only to the sources in
  [docs/dependencies.md](docs/dependencies.md) and to your own servers.

## Requirements
- Admin PC or jump host in the domain, Windows 10/11 or Windows Server.
- Local admin rights on the target servers; WinRM enabled (or Remote Registry for inventory).
- PowerShell module `Evergreen` on the admin PC (the tool can install and update it).
- Optional: `PsExec64.exe` (Sysinternals) next to the EXE for servers without WinRM. Not included.

## Download
See [Releases](../../releases). Two builds:
- `ServerSoftwareManager.exe`: self-contained, about 65 MB, no prerequisites.
- `ServerSoftwareManager-small.zip`: about 2 MB, needs the .NET 8 Desktop Runtime.

Put `config\` next to the EXE. Settings: `config\settings.json`; app catalog: `config\apps.json`.

## Build
.NET 8 SDK on Windows.
```
powershell -ExecutionPolicy Bypass -File tools/check.ps1
dotnet publish src/ServerSoftwareManager -c Release -p:PublishProfile=SingleFile
```
`check.ps1` builds with warnings as errors and runs the offline self-test
(`ServerSoftwareManager.exe --self-test`).

## Design decisions
See [docs/decisions](docs/decisions).

## License
[MIT](LICENSE). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
