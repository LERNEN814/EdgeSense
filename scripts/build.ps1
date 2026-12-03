param(
    [Parameter(Position = 0)]
    [ValidateSet('build', 'test', 'publish')]
    [string]$Action = 'test',

    [string]$Configuration = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$MarkerPath = Join-Path $RepoRoot 'edgesense.root'
if (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf)) {
    throw "Root marker file 'edgesense.root' not found at '$RepoRoot'. Refusing to build."
}

if ([string]::IsNullOrWhiteSpace($Configuration)) {
    if ($Action -eq 'publish') {
        $Configuration = 'Release'
    } else {
        $Configuration = 'Debug'
    }
}

$CachesRoot = Join-Path $RepoRoot '.caches'
$NugetPackages = Join-Path $CachesRoot 'nuget-packages'
$NugetHttp = Join-Path $CachesRoot 'nuget-http'
$NugetPlugins = Join-Path $CachesRoot 'nuget-plugins'
$DotnetCliHome = Join-Path $CachesRoot 'dotnet-cli'
$BuildTemp = Join-Path $CachesRoot 'build-temp'

foreach ($dir in @($CachesRoot, $NugetPackages, $NugetHttp, $NugetPlugins, $DotnetCliHome, $BuildTemp)) {
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
}

$env:NUGET_PACKAGES = $NugetPackages
$env:NUGET_HTTP_CACHE_PATH = $NugetHttp
$env:NUGET_PLUGINS_CACHE_PATH = $NugetPlugins
$env:DOTNET_CLI_HOME = $DotnetCliHome
$env:TEMP = $BuildTemp
$env:TMP = $BuildTemp
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$SolutionPath = Join-Path $RepoRoot 'EdgeSense.sln'

Push-Location $RepoRoot
try {
    switch ($Action) {
        'build' {
            & dotnet build $SolutionPath -c $Configuration
        }
        'test' {
            & dotnet test $SolutionPath -c $Configuration
        }
        'publish' {
            $AppDir = Join-Path $RepoRoot 'app'
            if (Test-Path -LiteralPath $AppDir) {
                Get-ChildItem -LiteralPath $AppDir -Force | Remove-Item -Recurse -Force
            } else {
                New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
            }

            $ShellProject = Join-Path $RepoRoot 'src\EdgeSense.Shell\EdgeSense.Shell.csproj'
            if (-not (Test-Path -LiteralPath $ShellProject -PathType Leaf)) {
                throw "Shell project not found at '$ShellProject'."
            }

            $WorkerProject = Join-Path $RepoRoot 'src\EdgeSense.AiWorker\EdgeSense.AiWorker.csproj'
            if (-not (Test-Path -LiteralPath $WorkerProject -PathType Leaf)) {
                throw "AiWorker project not found at '$WorkerProject'."
            }

            & dotnet publish $ShellProject -c $Configuration -o $AppDir
            if ($LASTEXITCODE -ne 0) {
                exit $LASTEXITCODE
            }

            & dotnet publish $WorkerProject -c $Configuration -o $AppDir
            if ($LASTEXITCODE -ne 0) {
                exit $LASTEXITCODE
            }

            $PublishedExe = Join-Path $AppDir 'EdgeSense.Shell.exe'
            if (-not (Test-Path -LiteralPath $PublishedExe -PathType Leaf)) {
                throw "Published executable not found at '$PublishedExe'."
            }
            $PublishedWorkerExe = Join-Path $AppDir 'EdgeSense.AiWorker.exe'
            if (-not (Test-Path -LiteralPath $PublishedWorkerExe -PathType Leaf)) {
                throw "Published AI worker executable not found at '$PublishedWorkerExe'."
            }
            if (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf)) {
                throw "Root marker file 'edgesense.root' missing at '$RepoRoot'."
            }
        }
    }

    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}
finally {
    Pop-Location
}
