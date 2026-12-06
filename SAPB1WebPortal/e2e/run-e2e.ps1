# Builds the web app and the demo host, starts the host (MADE-UP DATA, temporary tables, NO SAP CONNECTION), runs the browser tests, stops the host.
#
#   powershell -ExecutionPolicy Bypass -File .\run-e2e.ps1                run everything and stop
#   powershell -ExecutionPolicy Bypass -File .\run-e2e.ps1 -KeepRunning   leave the app running and print the URL to open
#   powershell -ExecutionPolicy Bypass -File .\run-e2e.ps1 -NoBuild       skip both builds
#
# -Sql is a SQL Server that holds the temporary tables (tempdb only). The default is the per-user LocalDB instance, which is separate from every real database.
param(
    [string]$Sql = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true',
    [int]$Port = 5098,
    [switch]$KeepRunning,
    [switch]$NoBuild,
    [string[]]$Spec = @()   # optional: only these spec files / filters, e.g. -Spec tests/batch-genealogy.spec.ts
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$frontend = Join-Path $root 'frontend\sap-b1-web'
$web = Join-Path $env:TEMP 'aquila-e2e-web'
$project = Join-Path $root 'backend\SAPB1.PpcDemoHost'
$exe = Join-Path $project 'bin\Debug\net8.0\SAPB1.PpcDemoHost.exe'
$log = Join-Path $env:TEMP 'aquila-e2e-host.log'

Get-Process -Name SAPB1.PpcDemoHost -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

if (-not $NoBuild) {
    Write-Host 'Building the web app into a temporary folder (the project folder is not changed)...'
    $env:VITE_API_BASE_URL = '/api'   # a relative address, so the app talks to the host it is served from
    Push-Location $frontend
    try { & npx vite build --outDir $web --emptyOutDir | Out-Null; if ($LASTEXITCODE -ne 0) { throw 'The web build failed.' } } finally { Pop-Location; $env:VITE_API_BASE_URL = $null }
    Write-Host 'Building the demo host...'
    dotnet build $project -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'The demo host did not build.' }
}

$env:DEMO_SQL = $Sql
Remove-Item $log -ErrorAction SilentlyContinue
$host_ = Start-Process -FilePath $exe -ArgumentList "`"$web`" $Port demo" -RedirectStandardOutput $log -PassThru -WindowStyle Hidden
$key = $null
for ($i = 0; $i -lt 90 -and -not $key; $i++) {
    Start-Sleep -Seconds 1
    if (Test-Path $log) { $line = Select-String -Path $log -Pattern '^Access key: (\w+)' | Select-Object -First 1; if ($line) { $key = $line.Matches[0].Groups[1].Value } }
    if ($host_.HasExited) { Get-Content $log; throw 'The demo host stopped while starting.' }
}
if (-not $key) { throw 'The demo host did not start in time.' }
$url = "http://127.0.0.1:$Port/preview?key=$key"
Write-Host "Demo host running (made-up data, no SAP). Open: $url"

$code = 0
$env:E2E_KEY = $key
$env:E2E_URL = "http://127.0.0.1:$Port"
Push-Location $PSScriptRoot
try { & npx playwright test @Spec; $code = $LASTEXITCODE } finally { Pop-Location }

if ($KeepRunning) { Write-Host "Left running. Open: $url   (stop it with: Get-Process SAPB1.PpcDemoHost | Stop-Process)" }
else { Stop-Process -Id $host_.Id -Force -ErrorAction SilentlyContinue }
exit $code
