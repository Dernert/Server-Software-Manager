# ServerSoftwareManager check: dotnet build (warnings are errors), then the offline --self-test.
# Exit codes: 0 = pass, 1 = failure, 2 = cannot run (dotnet SDK missing).
# Usage: powershell -ExecutionPolicy Bypass -File tools/check.ps1
# Builds into build\check\ and leaves publish\ and the normal bin\ output untouched.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$dotnet = $env:DOTNET_BIN
if (-not $dotnet) { $dotnet = [Environment]::GetEnvironmentVariable('DOTNET_BIN', 'User') }
if (-not $dotnet -and (Test-Path 'C:\Program Files\dotnet\dotnet.exe')) { $dotnet = 'C:\Program Files\dotnet\dotnet.exe' }
if (-not $dotnet) { $c = Get-Command dotnet -ErrorAction SilentlyContinue; if ($c) { $dotnet = $c.Source } }
if (-not $dotnet -or -not (Test-Path $dotnet)) { Write-Host 'CHECK: NOT RUN - dotnet SDK not found. Set DOTNET_BIN.'; exit 2 }

$proj = Join-Path $root 'src\ServerSoftwareManager\ServerSoftwareManager.csproj'
$out = Join-Path $root 'build\check'

# F-11: every message goes through the themed dialog (Views/MessageDialog); no plain MessageBox.
$mb = Get-ChildItem (Join-Path $root 'src') -Recurse -Filter *.cs | Select-String -Pattern 'MessageBox\.Show' -SimpleMatch:$false
if ($mb) { $mb | ForEach-Object { Write-Host "$($_.Path):$($_.LineNumber)" }; Write-Host 'CHECK: FAIL - MessageBox.Show found, use Views.Dialog (F-11)'; exit 1 }

# Native tools write progress to stderr; judge by exit code instead.
$ErrorActionPreference = 'Continue'

$log = & $dotnet build $proj -c Debug -o $out -warnaserror -nologo -v q 2>&1 | Out-String
if ($LASTEXITCODE -ne 0) { Write-Host $log; Write-Host 'CHECK: FAIL - build failed (warnings count as errors)'; exit 1 }
Write-Host 'build: ok'

$exe = Join-Path $out 'ServerSoftwareManager.exe'
$report = Join-Path $out 'data\self-test.txt'
if (Test-Path $report) { Remove-Item $report -Force }
$p = Start-Process $exe -ArgumentList '--self-test' -PassThru -WindowStyle Hidden
# A hidden GUI process can hang on a dialog; never wait forever.
if (-not $p.WaitForExit(120000)) {
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    Write-Host "CHECK: FAIL - build ok, self-test hung (killed after 120 s; see $out\logs)"
    exit 1
}
if (Test-Path $report) { Get-Content $report | Write-Host } else { Write-Host 'self-test: no report written' }

$summary = if (Test-Path $report) { (Get-Content $report | Select-Object -Last 1) } else { 'no report' }
if ($p.ExitCode -ne 0 -or -not (Test-Path $report)) { Write-Host "CHECK: FAIL - build ok, $summary (exit $($p.ExitCode))"; exit 1 }
Write-Host "CHECK: PASS - build ok, $summary"
exit 0
