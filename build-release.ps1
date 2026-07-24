param(
    [switch]$SkipInstall
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Release = Join-Path $Root 'release'
$script:DotNetExe = $null

function Resolve-DotNet {
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    $common = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $common) {
        return $common
    }

    return $null
}

function Get-DotNetMajor {
    $script:DotNetExe = Resolve-DotNet
    if (-not $script:DotNetExe) {
        return 0
    }

    try {
        $version = & $script:DotNetExe --version 2>$null
        if ($LASTEXITCODE -ne 0) {
            return 0
        }

        return [int]($version.Split('.')[0])
    }
    catch {
        return 0
    }
}

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true)]
        [string]$FailureMessage
    )

    if (-not $script:DotNetExe) {
        $script:DotNetExe = Resolve-DotNet
    }

    if (-not $script:DotNetExe) {
        throw '.NET SDK executable could not be located.'
    }

    & $script:DotNetExe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FailureMessage (dotnet exit code $LASTEXITCODE)."
    }
}

if ((Get-DotNetMajor) -lt 10) {
    if ($SkipInstall) {
        throw '.NET 10 SDK is required. Install it and run this script again.'
    }

    Write-Host '.NET 10 SDK was not found. Attempting installation with winget...' -ForegroundColor Yellow
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw 'winget is unavailable. Install the .NET 10 SDK manually, then rerun build-release.ps1.'
    }

    & winget install `
        --id Microsoft.DotNet.SDK.10 `
        --exact `
        --accept-package-agreements `
        --accept-source-agreements

    if ($LASTEXITCODE -ne 0) {
        throw "winget could not install the .NET 10 SDK (exit code $LASTEXITCODE)."
    }

    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machinePath;$userPath"
    $script:DotNetExe = Resolve-DotNet

    if ((Get-DotNetMajor) -lt 10) {
        throw 'The .NET 10 SDK installation completed, but dotnet could not be resolved. Close PowerShell, reopen it, and run the v0.7.0 updater again.'
    }
}

if (Test-Path -LiteralPath $Release) {
    Remove-Item -LiteralPath $Release -Recurse -Force
}
New-Item -ItemType Directory -Path $Release | Out-Null

Write-Host 'Restoring solution...' -ForegroundColor Cyan
Invoke-DotNet `
    -Arguments @(
        'restore',
        (Join-Path $Root 'ForrestTF2Manager.sln')
    ) `
    -FailureMessage 'Solution restore failed'

Write-Host 'Publishing service...' -ForegroundColor Cyan
Invoke-DotNet `
    -Arguments @(
        'publish',
        (Join-Path $Root 'src\ForrestTF2Manager.Service\ForrestTF2Manager.Service.csproj'),
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-o', (Join-Path $Release 'Service')
    ) `
    -FailureMessage 'Service publish failed'

$serviceExe = Join-Path $Release 'Service\ForrestTF2Manager.Service.exe'
if (-not (Test-Path -LiteralPath $serviceExe)) {
    throw "Service publish reported success, but the executable is missing: $serviceExe"
}

Write-Host 'Publishing desktop application...' -ForegroundColor Cyan
Invoke-DotNet `
    -Arguments @(
        'publish',
        (Join-Path $Root 'src\ForrestTF2Manager.Desktop\ForrestTF2Manager.Desktop.csproj'),
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-o', (Join-Path $Release 'Desktop')
    ) `
    -FailureMessage 'Desktop application publish failed'

$desktopExe = Join-Path $Release 'Desktop\Forrest TF2 Manager.exe'
if (-not (Test-Path -LiteralPath $desktopExe)) {
    throw "Desktop publish reported success, but the executable is missing: $desktopExe"
}

foreach ($file in @(
    'install-service.ps1',
    'uninstall-service.ps1',
    '2-INSTALL-FORREST-TF2-MANAGER.bat',
    'UNINSTALL-FORREST-TF2-MANAGER.bat',
    'README.md',
    'ROADMAP.md',
    'VERSION.txt',
    'Forrest-Server-Manager.ico',
    'PACKAGE-INSTALLER-v0.7.0.md',
    'forrest-package.example.json'
)) {
    $source = Join-Path $Root $file
    if (-not (Test-Path -LiteralPath $source)) {
        throw "Required release file is missing: $source"
    }

    Copy-Item -LiteralPath $source -Destination $Release -Force
}

Write-Host ''
Write-Host 'Build complete.' -ForegroundColor Green
Write-Host "Service executable: $serviceExe"
Write-Host "Desktop executable: $desktopExe"
Write-Host "Release folder: $Release"
Write-Host 'Next: run 2-INSTALL-FORREST-TF2-MANAGER.bat from the release folder.'
