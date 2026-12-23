# Local use only. Start a new, temporary demo on a dedicated port. No messages are sent on startup.
param([string]$WebRoot, [int]$Port=51852)
$ErrorActionPreference='Stop'
if (!$WebRoot) { $WebRoot=Join-Path $PSScriptRoot 'frontend\sap-b1-web\dist' }
if (!(Test-Path -LiteralPath (Join-Path $WebRoot 'index.html'))) {
    throw 'Supply -WebRoot pointing to the local frontend build with VITE_API_BASE_URL=/api.'
}
$exe=Join-Path $PSScriptRoot 'backend\SAPB1.PpcDemoHost\bin\FieldDemo\SAPB1.PpcDemoHost.exe'
if (!(Test-Path -LiteralPath $exe)) { throw 'Build SAPB1.PpcDemoHost into bin\FieldDemo first.' }
$settings=@{
    Enabled='true'
    SandboxEnabled='true'
    AccountSid=(Read-Host 'Twilio Account SID')
    WhatsAppFrom=(Read-Host 'Twilio sandbox phone including + and country code')
    TestNumber=(Read-Host 'Your joined test phone including + and country code')
    OtpSid=(Read-Host 'Twilio verification template Content SID')
}
if ($settings.AccountSid -notmatch '^AC[0-9a-f]{32}$' -or $settings.OtpSid -notmatch '^HX[0-9a-f]{32}$') {throw 'Invalid SID format.'}
foreach ($number in @($settings.TestNumber,$settings.WhatsAppFrom)) {
    if ($number -notmatch '^\+[1-9][0-9]{7,14}$') {throw 'Use an international number, including the + prefix.'}
}
$token=Read-Host 'Twilio Auth Token' -AsSecureString
if (!$token.Length) {throw 'An auth token is required.'}
$info=New-Object System.Diagnostics.ProcessStartInfo
$info.FileName=$exe
$info.UseShellExecute=$false
$info.Arguments='"'+(Resolve-Path -LiteralPath $WebRoot).Path+'" '+$Port+' demo'
$info.EnvironmentVariables['DEMO_SQL']='Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true'
$info.EnvironmentVariables.Remove('SAP_SQL')
foreach ($key in $settings.Keys) { $info.EnvironmentVariables["ServiceMessages__$key"]=$settings[$key] }
try {
    $info.EnvironmentVariables['ServiceMessages__AuthToken']=[System.Net.NetworkCredential]::new('',$token).Password
    Write-Host 'Only customer OTP requests for the joined test number will send real WhatsApp messages. Charges may apply.'
    $proc=[System.Diagnostics.Process]::Start($info)
} finally {
    $info.EnvironmentVariables.Remove('ServiceMessages__AuthToken')
    $token.Dispose()
}
try { $proc.WaitForExit() } finally { if(!$proc.HasExited){ $proc.Kill() } }
