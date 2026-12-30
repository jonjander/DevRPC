<#
.SYNOPSIS
    Builds, tests and packages everything into ./artifacts.

.DESCRIPTION
    artifacts/packages/DevRpc.<v>.nupkg         NuGet package for your apps (runtime + weaver)
    artifacts/packages/DevRpc.Cli.<v>.nupkg     dotnet tool "devrpc" (MCP server + CLI)
    artifacts/devrpc-host-<rid>.zip             sidecar, self-contained single file (nothing to install on the target)
    artifacts/devrpc-server.zip                 CC server (zip deploy to App Service, or run with dotnet)

.EXAMPLE
    ./build.ps1
.EXAMPLE
    ./build.ps1 -SkipTests -HostRuntimes win-x64
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [switch] $SkipTests,
    [string[]] $HostRuntimes = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'

function Step([string] $text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Run {
    & $args[0] $args[1..($args.Length - 1)]
    if ($LASTEXITCODE -ne 0) { throw "Failed: $($args -join ' ')" }
}

if (Test-Path $artifacts) { Remove-Item -Recurse -Force $artifacts }
New-Item -ItemType Directory -Force (Join-Path $artifacts 'packages') | Out-Null

Step "Build ($Configuration)"
Run dotnet build (Join-Path $root 'DevRpc.sln') -c $Configuration --nologo

if (-not $SkipTests) {
    Step 'Test (unit + end-to-end)'
    Run dotnet test (Join-Path $root 'DevRpc.sln') -c $Configuration --no-build --nologo
}

Step 'Pack NuGet packages'
Run dotnet pack (Join-Path $root 'src/DevRpc/DevRpc.csproj') -c $Configuration -o (Join-Path $artifacts 'packages') --nologo
Run dotnet pack (Join-Path $root 'src/DevRpc.Cli/DevRpc.Cli.csproj') -c $Configuration -o (Join-Path $artifacts 'packages') --nologo

foreach ($rid in $HostRuntimes) {
    Step "Publish devrpc-host ($rid, self-contained single file)"
    $out = Join-Path $artifacts "host/$rid"
    Run dotnet publish (Join-Path $root 'src/DevRpc.Host/DevRpc.Host.csproj') -c $Configuration -r $rid -o $out --nologo
    Get-ChildItem $out -Filter '*.pdb' | Remove-Item -Force
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath (Join-Path $artifacts "devrpc-host-$rid.zip")
}

Step 'Publish devrpc CLI/MCP as a folder (for machines that block tool shims: dotnet artifacts/cli/devrpc.dll mcp)'
Run dotnet publish (Join-Path $root 'src/DevRpc.Cli/DevRpc.Cli.csproj') -c $Configuration -o (Join-Path $artifacts 'cli') --nologo

Step 'Publish CC server'
$serverOut = Join-Path $artifacts 'server'
Run dotnet publish (Join-Path $root 'src/DevRpc.Server/DevRpc.Server.csproj') -c $Configuration -o $serverOut --nologo
Compress-Archive -Path (Join-Path $serverOut '*') -DestinationPath (Join-Path $artifacts 'devrpc-server.zip')

Step 'Done'
Get-ChildItem $artifacts -File -Recurse -Include *.nupkg, *.zip | ForEach-Object {
    '{0,10:N0} KB  {1}' -f ($_.Length / 1KB), $_.FullName.Substring($root.Length + 1)
}
