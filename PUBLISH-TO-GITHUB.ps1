#requires -Version 5.1

[CmdletBinding()]
param(
    [string]$RepositoryName = 'forrest-tf2-manager',

    [ValidateSet('public', 'private')]
    [string]$Visibility = 'public',

    [string]$Description = 'Windows desktop manager for Team Fortress 2 dedicated servers with SteamCMD, RCON, maps, SourceMod content, configuration, scheduling, logs, FastDL, and an intelligent package installer.',

    [string]$ReleaseTag = 'v0.7.0'
)

$ErrorActionPreference = 'Stop'
$RepositoryRoot = $PSScriptRoot
$ReleaseArchive = Join-Path $RepositoryRoot 'release\Forrest-TF2-Manager-v0.7.0-Intelligent-Package-Installer.zip'
$ReleaseChecksum = Join-Path $RepositoryRoot 'release\Forrest-TF2-Manager-v0.7.0-Intelligent-Package-Installer.sha256.txt'
$ReleaseNotes = Join-Path $RepositoryRoot 'RELEASE_NOTES_v0.7.0.md'
$ReleaseTitle = 'Forrest TF2 Manager v0.7.0 - Intelligent Package Installer'

function Invoke-ExternalCommand {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FilePath failed with exit code $LASTEXITCODE."
    }
}

function Test-ExternalCommandSuccess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & $FilePath @Arguments *> $null
        return ($LASTEXITCODE -eq 0)
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

if (-not (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    throw 'Git for Windows is required before publishing.'
}

if (-not (Get-Command gh.exe -ErrorAction SilentlyContinue)) {
    Write-Host 'GitHub CLI is missing. Installing it with winget...' -ForegroundColor Yellow
    if (-not (Get-Command winget.exe -ErrorAction SilentlyContinue)) {
        throw 'GitHub CLI is missing and winget is unavailable. Install GitHub CLI and rerun this publisher.'
    }

    Invoke-ExternalCommand -FilePath 'winget.exe' -Arguments @(
        'install', '--id', 'GitHub.cli', '--exact', '--source', 'winget',
        '--accept-package-agreements', '--accept-source-agreements'
    )

    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
    if (-not (Get-Command gh.exe -ErrorAction SilentlyContinue)) {
        throw 'GitHub CLI installed but is not visible in this PowerShell session. Reopen PowerShell and rerun the publisher.'
    }
}

if (-not (Test-ExternalCommandSuccess -FilePath 'gh.exe' -Arguments @('auth', 'status'))) {
    Write-Host 'Opening GitHub browser authentication...' -ForegroundColor Cyan
    Invoke-ExternalCommand -FilePath 'gh.exe' -Arguments @('auth', 'login', '--hostname', 'github.com', '--web', '--git-protocol', 'https')
}

Set-Location -LiteralPath $RepositoryRoot

if (-not (Test-Path -LiteralPath '.git' -PathType Container)) {
    Invoke-ExternalCommand -FilePath 'git.exe' -Arguments @('init', '-b', 'main')
}

if ([string]::IsNullOrWhiteSpace((& git.exe config --get user.name 2>$null))) {
    Invoke-ExternalCommand -FilePath 'git.exe' -Arguments @('config', 'user.name', 'Wired West Computers')
}
if ([string]::IsNullOrWhiteSpace((& git.exe config --get user.email 2>$null))) {
    Invoke-ExternalCommand -FilePath 'git.exe' -Arguments @('config', 'user.email', 'tim@wwadair.com')
}

Invoke-ExternalCommand -FilePath 'git.exe' -Arguments @('add', '--all')
if (-not (Test-ExternalCommandSuccess -FilePath 'git.exe' -Arguments @('diff', '--cached', '--quiet'))) {
    Invoke-ExternalCommand -FilePath 'git.exe' -Arguments @('commit', '-m', 'Release Forrest TF2 Manager v0.7.0 intelligent package installer')
}

$remoteExists = Test-ExternalCommandSuccess -FilePath 'git.exe' -Arguments @('remote', 'get-url', 'origin')
if (-not $remoteExists) {
    Write-Host "Creating public GitHub repository $RepositoryName..." -ForegroundColor Cyan
    Invoke-ExternalCommand -FilePath 'gh.exe' -Arguments @(
        'repo', 'create', $RepositoryName, "--$Visibility", '--description', $Description,
        '--source', '.', '--remote', 'origin', '--push'
    )
}
else {
    Write-Host 'Pushing main to the existing origin...' -ForegroundColor Cyan
    Invoke-ExternalCommand -FilePath 'git.exe' -Arguments @('push', '-u', 'origin', 'main')
}

$topics = @(
    'team-fortress-2', 'tf2', 'srcds', 'steamcmd', 'sourcemod', 'sourcepawn',
    'windows', 'wpf', 'dotnet', 'server-management', 'game-server', 'rcon',
    'fastdl', 'tf2-server'
)
$topicArgs = @('repo', 'edit', '--description', $Description, '--visibility', $Visibility, '--accept-visibility-change-consequences')
foreach ($topic in $topics) {
    $topicArgs += '--add-topic'
    $topicArgs += $topic
}
Invoke-ExternalCommand -FilePath 'gh.exe' -Arguments $topicArgs

if (-not (Test-ExternalCommandSuccess -FilePath 'gh.exe' -Arguments @('release', 'view', $ReleaseTag))) {
    Invoke-ExternalCommand -FilePath 'gh.exe' -Arguments @(
        'release', 'create', $ReleaseTag, $ReleaseArchive, $ReleaseChecksum,
        '--title', $ReleaseTitle, '--notes-file', $ReleaseNotes, '--target', 'main'
    )
}
else {
    Write-Host "Release $ReleaseTag already exists; repository source was still pushed." -ForegroundColor Yellow
}

Write-Host ''
Write-Host 'Forrest TF2 Manager GitHub publishing completed.' -ForegroundColor Green
Invoke-ExternalCommand -FilePath 'gh.exe' -Arguments @('repo', 'view', '--web')
