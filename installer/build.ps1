param(
    [Parameter(Mandatory=$true)][string]$InstallerCompiler,
    [string]$DotNet = "dotnet"
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$workspace = (Resolve-Path (Join-Path $projectDirectory '../..')).Path
$project = Join-Path $projectDirectory 'PCController.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version.' }

$payload = Join-Path $projectDirectory "obj/installer/$version/payload"
$output = Join-Path $workspace "dist/v$version/windows"
& $DotNet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true "-p:IncludeNativeLibrariesForSelfExtract=true" -p:DebugType=None -o $payload
if ($LASTEXITCODE) { exit $LASTEXITCODE }
New-Item -ItemType Directory -Force -Path $output | Out-Null
& $InstallerCompiler "/DAppVersion=$version" "/DPayloadDir=$payload" "/DInstallerOutput=$output" (Join-Path $PSScriptRoot 'PCController.iss')
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Get-Item -LiteralPath (Join-Path $output 'PCController-Setup.exe')
