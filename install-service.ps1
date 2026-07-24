param(
    [string]$InstallFolder = "$env:ProgramFiles\Forrest TF2 Manager"
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'ForrestTF2Manager'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$SourceService = Join-Path $Root 'Service'
$SourceDesktop = Join-Path $Root 'Desktop'
$SourceIcon = Join-Path $Root 'Forrest-Server-Manager.ico'
$ProgramDataRoot = Join-Path $env:ProgramData 'Forrest TF2 Manager'
$InstallerLogFolder = Join-Path $ProgramDataRoot 'InstallerLogs'
$InstallId = Get-Date -Format 'yyyyMMdd-HHmmss'
$InstallerLog = Join-Path $InstallerLogFolder "install-$InstallId.log"
$BackupFolder = "$InstallFolder.previous-$InstallId"
$PreviousInstallBackedUp = $false
$NewServiceCreated = $false

function Write-InstallLog {
    param(
        [Parameter(Mandatory = $true)][string]$Message,
        [ValidateSet('INFO','SUCCESS','WARNING','ERROR')][string]$Level = 'INFO'
    )

    $line = "{0} [{1}] {2}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'), $Level, $Message
    Add-Content -LiteralPath $InstallerLog -Value $line -Encoding UTF8
    $color = switch ($Level) {
        'SUCCESS' { 'Green' }
        'WARNING' { 'Yellow' }
        'ERROR' { 'Red' }
        default { 'Cyan' }
    }
    Write-Host $line -ForegroundColor $color
}

function Remove-ManagerService {
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $service) { return }

    Write-InstallLog "Stopping existing Windows service '$ServiceName'."
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }

    Write-InstallLog "Removing existing Windows service registration '$ServiceName'."
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Windows could not remove the existing service registration (sc.exe exit code $LASTEXITCODE)."
    }
    Start-Sleep -Seconds 2
}

function New-ManagerService {
    param([Parameter(Mandatory = $true)][string]$ServiceExe)

    if (-not (Test-Path -LiteralPath $ServiceExe)) {
        throw "The service executable is missing after deployment: $ServiceExe"
    }

    Write-InstallLog "Registering Windows service with executable: $ServiceExe"
    New-Service -Name $ServiceName `
        -BinaryPathName ('"' + $ServiceExe + '"') `
        -DisplayName 'Forrest TF2 Manager Service' `
        -Description 'Controls the local Team Fortress 2 dedicated server, content installation, SteamCMD updates, restarts, maps, plugins, and live logs.' `
        -StartupType Automatic | Out-Null
    $script:NewServiceCreated = $true

    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not configure service recovery actions (sc.exe exit code $LASTEXITCODE)." }
    & sc.exe failureflag $ServiceName 1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not enable service failure actions (sc.exe exit code $LASTEXITCODE)." }

    Write-InstallLog "Starting Windows service '$ServiceName'."
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
}

function New-ManagerShortcut {
    param(
        [Parameter(Mandatory = $true)][string]$ShortcutPath,
        [Parameter(Mandatory = $true)][string]$DesktopExe,
        [Parameter(Mandatory = $true)][string]$IconPath
    )

    $parent = Split-Path -Parent $ShortcutPath
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($ShortcutPath)
    $shortcut.TargetPath = $DesktopExe
    $shortcut.WorkingDirectory = Split-Path -Parent $DesktopExe
    $shortcut.Description = 'Forrest TF2 Manager'
    $shortcut.IconLocation = "$IconPath,0"
    $shortcut.Save()
    Write-InstallLog "Created shortcut: $ShortcutPath"
}

function Restore-PreviousInstall {
    Write-InstallLog 'Beginning automatic rollback because installation did not complete.' 'WARNING'
    try {
        $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($service) {
            if ($service.Status -ne 'Stopped') { Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue }
            & sc.exe delete $ServiceName | Out-Null
            Start-Sleep -Seconds 2
        }

        if (Test-Path -LiteralPath $InstallFolder) {
            Remove-Item -LiteralPath $InstallFolder -Recurse -Force
        }

        if ($PreviousInstallBackedUp -and (Test-Path -LiteralPath $BackupFolder)) {
            Move-Item -LiteralPath $BackupFolder -Destination $InstallFolder
            $restoredServiceExe = Join-Path $InstallFolder 'Service\ForrestTF2Manager.Service.exe'
            if (Test-Path -LiteralPath $restoredServiceExe) {
                New-ManagerService -ServiceExe $restoredServiceExe
            }
            Write-InstallLog "Previous installation restored from $BackupFolder." 'SUCCESS'
        }
        else {
            Write-InstallLog 'No previous installation was available to restore.' 'WARNING'
        }
    }
    catch {
        Write-InstallLog "Rollback encountered an additional problem: $($_.Exception.Message)" 'ERROR'
    }
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this installer as Administrator. The Windows service and Program Files installation cannot be created without elevation.'
}

New-Item -ItemType Directory -Path $InstallerLogFolder -Force | Out-Null
Set-Content -LiteralPath $InstallerLog -Value "Forrest TF2 Manager installation $InstallId" -Encoding UTF8
Write-InstallLog "Installer source folder: $Root"
Write-InstallLog "Destination folder: $InstallFolder"
Write-InstallLog "Full installer log: $InstallerLog"

try {
    $publishedServiceExe = Join-Path $SourceService 'ForrestTF2Manager.Service.exe'
    $publishedDesktopExe = Join-Path $SourceDesktop 'Forrest TF2 Manager.exe'

    Write-InstallLog 'Validating the published package before changing the current installation.'
    foreach ($required in @($publishedServiceExe, $publishedDesktopExe, $SourceIcon)) {
        if (-not (Test-Path -LiteralPath $required)) {
            throw "Required package file is missing: $required. Run build-release.ps1 and confirm that publishing completes successfully."
        }
    }

    Remove-ManagerService

    if (Test-Path -LiteralPath $InstallFolder) {
        Write-InstallLog "Preserving the current installation as: $BackupFolder"
        Move-Item -LiteralPath $InstallFolder -Destination $BackupFolder
        $PreviousInstallBackedUp = $true
    }

    Write-InstallLog 'Creating the new application directory.'
    New-Item -ItemType Directory -Path $InstallFolder -Force | Out-Null

    Write-InstallLog 'Copying the server management service.'
    Copy-Item -LiteralPath $SourceService -Destination (Join-Path $InstallFolder 'Service') -Recurse -Force
    Write-InstallLog 'Copying the Windows desktop application.'
    Copy-Item -LiteralPath $SourceDesktop -Destination (Join-Path $InstallFolder 'Desktop') -Recurse -Force
    Write-InstallLog 'Copying uninstall tools and the application icon.'
    Copy-Item -LiteralPath $SourceIcon -Destination (Join-Path $InstallFolder 'Forrest-Server-Manager.ico') -Force
    Copy-Item -LiteralPath (Join-Path $Root 'uninstall-service.ps1') -Destination $InstallFolder -Force
    if (Test-Path -LiteralPath (Join-Path $Root 'UNINSTALL-FORREST-TF2-MANAGER.bat')) {
        Copy-Item -LiteralPath (Join-Path $Root 'UNINSTALL-FORREST-TF2-MANAGER.bat') -Destination $InstallFolder -Force
    }

    $serviceExe = Join-Path $InstallFolder 'Service\ForrestTF2Manager.Service.exe'
    $desktopExe = Join-Path $InstallFolder 'Desktop\Forrest TF2 Manager.exe'
    $installedIcon = Join-Path $InstallFolder 'Forrest-Server-Manager.ico'
    New-ManagerService -ServiceExe $serviceExe

    $desktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Forrest TF2 Manager.lnk'
    $startMenuShortcut = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'Forrest TF2 Manager\Forrest TF2 Manager.lnk'
    New-ManagerShortcut -ShortcutPath $desktopShortcut -DesktopExe $desktopExe -IconPath $installedIcon
    New-ManagerShortcut -ShortcutPath $startMenuShortcut -DesktopExe $desktopExe -IconPath $installedIcon

    Write-InstallLog 'Confirming that the installed desktop executable and Windows service are available.'
    if (-not (Test-Path -LiteralPath $desktopExe)) { throw "Installed desktop executable is missing: $desktopExe" }
    if ((Get-Service -Name $ServiceName).Status -ne 'Running') { throw "The service was installed but did not remain running." }

    if ($PreviousInstallBackedUp -and (Test-Path -LiteralPath $BackupFolder)) {
        Write-InstallLog 'The new installation is healthy; removing the temporary previous-version backup.'
        Remove-Item -LiteralPath $BackupFolder -Recurse -Force
    }

    Write-InstallLog 'Forrest TF2 Manager installation completed successfully.' 'SUCCESS'
    Write-Host ''
    Write-Host 'Forrest TF2 Manager v0.7.0 installed successfully.' -ForegroundColor Green
    Write-Host "Service: $ServiceName (Running)"
    Write-Host "Program: $desktopExe"
    Write-Host "Desktop shortcut: $desktopShortcut"
    Write-Host "Start Menu shortcut: $startMenuShortcut"
    Write-Host "Installer log: $InstallerLog"
    Write-Host ''
    Write-Host 'Open Forrest TF2 Manager and verify the TF2 server path and launch settings before pressing Start Server.' -ForegroundColor Yellow
}
catch {
    $failure = $_.Exception.Message
    Write-InstallLog "Installation failed: $failure" 'ERROR'
    Restore-PreviousInstall
    Write-Host ''
    Write-Host 'Forrest TF2 Manager was not installed successfully.' -ForegroundColor Red
    Write-Host "Reason: $failure" -ForegroundColor Red
    Write-Host "Detailed installer log: $InstallerLog" -ForegroundColor Yellow
    throw
}
