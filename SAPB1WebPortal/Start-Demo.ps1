# Starts the LOCAL SIMULATION of the notification engine: http://127.0.0.1:5099/demo
# No SAP connection, no real email, no database changes: only temporary tables in tempdb, removed when the program stops.
#
#   powershell -ExecutionPolicy Bypass -File .\Start-Demo.ps1             build and start
#   powershell -ExecutionPolicy Bypass -File .\Start-Demo.ps1 -NoBuild    start again without building
param([int]$Port = 5099, [switch]$NoBuild, [switch]$NoBrowser)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$frontend = Join-Path $root 'frontend\sap-b1-web'
$web = Join-Path $env:TEMP 'sapb1-demo-web'
$hostProject = Join-Path $root 'backend\SAPB1.DemoHost'
$exe = Join-Path $hostProject 'bin\Debug\net8.0\SAPB1.DemoHost.exe'

if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) {
    Write-Host "Something is already listening on port $Port. If it is the demo, open http://127.0.0.1:$Port/demo, or stop it with Ctrl+C first."
    return
}

if (-not $NoBuild) {
    Write-Host 'Building the web app from a temporary copy (the project folder is not changed)...'
    $copy = Join-Path $env:TEMP 'sapb1-demo-src'
    # The copy gets its OWN node_modules, never a link to the project's: Windows deletes temporary folders (for example at sign-out)
    # and that deletion can follow a link and empty the real folder.
    $link = Get-Item "$copy\node_modules" -Force -ErrorAction SilentlyContinue
    if ($link.LinkType) { cmd /c rmdir "$copy\node_modules" }   # a link left by an earlier version of this script: removes the link only
    # full paths, so that only the project's own folders are skipped and not every folder called 'dist' inside node_modules
    $skip = 'node_modules', 'dist', 'android', 'ios', '.vite' | ForEach-Object { "$frontend\$_"; "$copy\$_" }
    robocopy $frontend $copy /MIR /XD @skip /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Could not copy the web app.' }
    Write-Host 'Copying web dependencies (several minutes the first time)...'
    robocopy "$frontend\node_modules" "$copy\node_modules" /MIR /MT:16 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Could not copy the web dependencies.' }

    # an unfinished local edit of platform.ts that drops 'isNative' would stop the build: the copy then uses the committed file
    $platform = "$copy\src\native\platform.ts"
    if (-not (Select-String -Path $platform -Pattern '^\s*export const isNative' -Quiet)) {
        Write-Warning 'platform.ts in your working copy does not export isNative. The demo build uses the committed version; your file is untouched.'
        $committed = git -C $root show HEAD:SAPB1WebPortal/frontend/sap-b1-web/src/native/platform.ts
        [IO.File]::WriteAllText($platform, ($committed -join "`n") + "`n")
    }

    Push-Location $copy
    try {
        $env:VITE_API_BASE_URL = '/api'
        cmd /c "npx vite build --outDir `"$web`" --emptyOutDir > `"$env:TEMP\sapb1-demo-web.log`" 2>&1"
        if ($LASTEXITCODE -ne 0) { throw "The web build failed; see $env:TEMP\sapb1-demo-web.log" }
    } finally { $env:VITE_API_BASE_URL = $null; Pop-Location }

    Write-Host 'Building the demo server...'
    dotnet build $hostProject -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'The demo server did not build.' }
}

# a SQL Server to hold temporary tables. Give DEMO_SQL yourself, or the development server in user secrets is used (tempdb only)
if (-not $env:DEMO_SQL) {
    $line = dotnet user-secrets list --project (Join-Path $root 'backend\SAPB1.Api') | Where-Object { $_ -like 'PortalDb:ConnectionString = *' }
    if (-not $line) { throw 'Set DEMO_SQL to a SQL Server connection string.' }
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder (($line -split ' = ', 2)[1])
    $builder['Initial Catalog'] = 'tempdb'
    $env:DEMO_SQL = $builder.ConnectionString
}

if (-not $NoBrowser) { Start-Job { param($u) Start-Sleep 25; Start-Process $u } -ArgumentList "http://127.0.0.1:$Port/demo" | Out-Null }
try { & $exe $web $Port } finally { $env:DEMO_SQL = $null }
