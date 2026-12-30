<#
.SYNOPSIS
    Builds the DevRpc CC server and deploys it to an existing Azure web app.

.DESCRIPTION
    Uses the Kudu deployment API with your Entra ID token (az login), so it works when basic publishing
    credentials are disabled on the app (the secure default, where 'az webapp deploy' can fail with 403).
    Settings and keys are not touched. Waits until /health answers.

.EXAMPLE
    ./deploy/azure/publish.ps1 -Name my-devrpc -ResourceGroup my-rg -Subscription <subscription-id>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Name,
    [Parameter(Mandatory)] [string] $ResourceGroup,
    [Parameter(Mandatory)] [string] $Subscription,
    [switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$publishDir = Join-Path $root 'artifacts/server'
$zip = Join-Path $root 'artifacts/devrpc-server.zip'

function Invoke-Az {
    $output = & az @args
    if ($LASTEXITCODE -ne 0) { throw "az $($args[0..2] -join ' ') ... failed (if it mentions MFA/claims: run the az login command it prints)" }
    return $output
}

if (-not $SkipBuild) {
    Write-Host "Publishing the server (Release)..." -ForegroundColor Cyan
    if (Test-Path $publishDir) { Get-ChildItem $publishDir -Recurse -File | ForEach-Object { $_.Delete() } }
    & dotnet publish (Join-Path $root 'src/DevRpc.Server/DevRpc.Server.csproj') -c Release -o $publishDir --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    if (Test-Path $zip) { [System.IO.File]::Delete($zip) }
    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zip
}
if (-not (Test-Path $zip)) { throw "$zip not found (run without -SkipBuild)" }

$site = Invoke-Az webapp show --subscription $Subscription -g $ResourceGroup -n $Name -o json | ConvertFrom-Json
$scm = ($site.hostNameSslStates | Where-Object { $_.hostType -eq 'Repository' } | Select-Object -First 1).name
$url = 'https://' + $site.defaultHostName
$token = Invoke-Az account get-access-token --subscription $Subscription --query accessToken -o tsv
$headers = @{ Authorization = "Bearer $token" }

Write-Host "Deploying to $Name ($scm)..." -ForegroundColor Cyan
Invoke-RestMethod -Method Post -Uri "https://$scm/api/publish?type=zip&restart=true&clean=true" -Headers $headers `
    -ContentType 'application/zip' -InFile $zip -TimeoutSec 600 | Out-Null

$deadline = (Get-Date).AddMinutes(5)
do {
    Start-Sleep -Seconds 3
    $d = Invoke-RestMethod -Uri "https://$scm/api/deployments/latest" -Headers $headers -TimeoutSec 30
} until ($d.complete -or (Get-Date) -gt $deadline)
if ($d.status -ne 4) { throw "Deployment did not succeed (status $($d.status)): https://$scm/api/deployments/latest" }

# App Service starts the new instance before it stops the old one: wait until /health reports the deployed version.
$expected = $null
try { $expected = ((Get-Item (Join-Path $publishDir 'DevRpc.Server.dll')).VersionInfo.ProductVersion -split '\+')[0] } catch { }
Write-Host "Waiting for $url/health to report version $expected ..." -ForegroundColor Cyan
$deadline = (Get-Date).AddMinutes(6)
while ((Get-Date) -lt $deadline) {
    try {
        $health = Invoke-RestMethod "$url/health" -TimeoutSec 10 -Headers @{ 'Cache-Control' = 'no-cache' }
        if ($health.status -eq 'ok' -and (-not $expected -or $health.version -eq $expected)) {
            Write-Host "DevRpc CC server $($health.version) is running: $url" -ForegroundColor Green
            Write-Host "Connected targets reconnect by themselves within about 30 s."
            return
        }
    }
    catch { }
    Start-Sleep -Seconds 5
}
throw "The server did not become healthy. Logs: az webapp log tail --subscription $Subscription -g $ResourceGroup -n $Name"
