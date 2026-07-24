param(
    [string]$InstallFolder = "$env:ProgramFiles\Forrest TF2 Manager"
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'ForrestTF2Manager'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from PowerShell as Administrator.'
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

$shortcuts = @(
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Forrest TF2 Manager.lnk'),
    (Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'Forrest TF2 Manager\Forrest TF2 Manager.lnk')
)
foreach ($shortcut in $shortcuts) {
    if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut -Force }
}
$startMenuFolder = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'Forrest TF2 Manager'
if (Test-Path -LiteralPath $startMenuFolder) { Remove-Item -LiteralPath $startMenuFolder -Recurse -Force }

if (Test-Path -LiteralPath $InstallFolder) {
    Remove-Item -LiteralPath $InstallFolder -Recurse -Force
}

Write-Host 'Forrest TF2 Manager application and Windows service were removed.' -ForegroundColor Green
Write-Host 'Server data, managed content records, backups, and logs under ProgramData were intentionally preserved.' -ForegroundColor Yellow
