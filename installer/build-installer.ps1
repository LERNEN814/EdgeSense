<#
.SYNOPSIS
    Builds the EdgeSense installer (stages files, then compiles installer\EdgeSense.iss).

.DESCRIPTION
    Staging keeps the Inno script free of wildcard exclusions and makes sure the packaged tree
    matches a running portable install: app\ (win-x64 only, no .pdb), edgesense.root, README.md,
    data\config.json and tools\fetch-assets.ps1.

.PARAMETER Version
    Installer version string (default 1.0.0).

.PARAMETER InnoSetupPath
    Path to ISCC.exe. Defaults to .caches\inno\app\ISCC.exe, then to a system-wide install.
#>
param(
    [string]$Version = '1.0.0',
    [string]$InnoSetupPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not (Test-Path -LiteralPath (Join-Path $RepoRoot 'edgesense.root'))) {
    throw "Root marker 'edgesense.root' not found in '$RepoRoot'. Refusing to build."
}

$PublishedApp = Join-Path $RepoRoot 'app'
if (-not (Test-Path -LiteralPath (Join-Path $PublishedApp 'EdgeSense.Shell.exe'))) {
    throw "Published shell not found in '$PublishedApp'. Run: powershell -ExecutionPolicy Bypass -File scripts\build.ps1 publish"
}
if (-not (Test-Path -LiteralPath (Join-Path $PublishedApp 'EdgeSense.AiWorker.exe'))) {
    throw "Published AI worker not found in '$PublishedApp'. Run: powershell -ExecutionPolicy Bypass -File scripts\build.ps1 publish"
}

if ([string]::IsNullOrWhiteSpace($InnoSetupPath)) {
    $candidates = @(
        (Join-Path $RepoRoot '.caches\inno\app\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
        'C:\Program Files\Inno Setup 7\ISCC.exe'
    )
    $InnoSetupPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($InnoSetupPath) -or -not (Test-Path -LiteralPath $InnoSetupPath)) {
    throw "ISCC.exe not found. Install Inno Setup 7, or pass -InnoSetupPath."
}

$Stage = Join-Path $RepoRoot '.caches\installer-stage'
if (Test-Path -LiteralPath $Stage) {
    Remove-Item -LiteralPath $Stage -Recurse -Force
}
New-Item -ItemType Directory -Force -Path (Join-Path $Stage 'app') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $Stage 'data') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $Stage 'tools') | Out-Null

# Only the win-x64 native set is usable; the other RID folders cost ~180 MB and never load.
$ridDirs = @(
    'browser-wasm', 'win-arm64', 'win-x86', 'osx-x64', 'osx-arm64',
    'maccatalyst-arm64', 'maccatalyst-x64', 'linux-arm', 'linux-arm64', 'linux-armel', 'linux-mips64',
    'linux-musl-arm', 'linux-musl-arm64', 'linux-musl-riscv64', 'linux-musl-s390x', 'linux-musl-x64',
    'linux-ppc64le', 'linux-riscv64', 'linux-s390x', 'linux-x64', 'linux-x86'
)

$robocopyArgs = @($PublishedApp, (Join-Path $Stage 'app'), '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/XF', '*.pdb')
foreach ($rid in $ridDirs) {
    $robocopyArgs += @('/XD', (Join-Path $PublishedApp "runtimes\$rid"))
}

& robocopy @robocopyArgs | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with exit code $LASTEXITCODE."
}

Copy-Item -LiteralPath (Join-Path $RepoRoot 'edgesense.root') -Destination $Stage
Copy-Item -LiteralPath (Join-Path $RepoRoot 'README.md') -Destination $Stage
Copy-Item -LiteralPath (Join-Path $RepoRoot 'data\config.json') -Destination (Join-Path $Stage 'data')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'payload\fetch-assets.ps1') -Destination (Join-Path $Stage 'tools')

$Iss = Join-Path $PSScriptRoot 'EdgeSense.iss'
& $InnoSetupPath "/DMyAppVersion=$Version" $Iss
if ($LASTEXITCODE -ne 0) {
    throw "ISCC failed with exit code $LASTEXITCODE."
}

$output = Join-Path $RepoRoot ".caches\dist\EdgeSense-Setup-$Version.exe"
if (-not (Test-Path -LiteralPath $output)) {
    throw "Expected installer not found at '$output'."
}

$sizeMb = [math]::Round((Get-Item -LiteralPath $output).Length / 1MB, 1)
Write-Host "Installer ready: $output ($sizeMb MB)"
