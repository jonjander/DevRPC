<#
.SYNOPSIS
    Deploys the DevRpc CC server to Azure App Service.

.DESCRIPTION
    First run: creates the resource group, App Service plan (Linux, B1) and web app, generates the keys
    (unless given), publishes the server and waits until /health answers. Prints the URL and the keys.

    Later runs: -SkipInfrastructure only publishes new server code (keys and settings stay as they are).

    Requires: Azure CLI (az login done), .NET 10 SDK.

.EXAMPLE
    ./deploy/azure/deploy.ps1 -Name my-devrpc
.EXAMPLE
    ./deploy/azure/deploy.ps1 -Name my-devrpc -SkipInfrastructure
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Name,
    [string] $ResourceGroup = "rg-$Name",
    [string] $Location = 'swedencentral',
    [ValidateSet('B1', 'B2', 'B3', 'S1', 'P0v3', 'P1v3')] [string] $Sku = 'B1',
    [string] $ApiKey,
    [string] $TargetKey,
    [switch] $SkipInfrastructure
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')

function New-Key {
    $bytes = [byte[]]::new(48)
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    return [Convert]::ToBase64String($bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')
}

function Invoke-Az {
    $output = & az @args
    if ($LASTEXITCODE -ne 0) { throw "az $($args -join ' ') failed" }
    return $output
}

Write-Host "Checking Azure CLI login..." -ForegroundColor Cyan
$account = Invoke-Az account show --output json | ConvertFrom-Json
Write-Host "  subscription: $($account.name) ($($account.id))"

$generated = $false
if (-not $SkipInfrastructure) {
    $exists = (& az webapp show --name $Name --resource-group $ResourceGroup --query name --output tsv 2>$null)
    if ($exists -and -not $ApiKey) {
        throw "Web app '$Name' already exists. Pass -ApiKey (and -TargetKey) to redeploy the infrastructure, or use -SkipInfrastructure to update only the code."
    }
    if (-not $ApiKey) { $ApiKey = New-Key; $generated = $true }
    if (-not $TargetKey) { $TargetKey = New-Key; $generated = $true }
    if ($ApiKey.Length -lt 32 -or $TargetKey.Length -lt 32) { throw 'Keys must be at least 32 characters.' }

    Write-Host "Creating resource group $ResourceGroup in $Location..." -ForegroundColor Cyan
    Invoke-Az group create --name $ResourceGroup --location $Location --output none

    Write-Host "Deploying App Service ($Sku)..." -ForegroundColor Cyan
    $parameters = @{
        '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = @{
            name      = @{ value = $Name }
            location  = @{ value = $Location }
            sku       = @{ value = $Sku }
            apiKey    = @{ value = $ApiKey }
            targetKey = @{ value = $TargetKey }
        }
    }
    # Parameters via a temporary file so the keys never appear on a command line.
    $paramFile = Join-Path ([IO.Path]::GetTempPath()) ("devrpc-params-" + [guid]::NewGuid() + ".json")
    try {
        $parameters | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $paramFile -Encoding utf8
        Invoke-Az deployment group create --resource-group $ResourceGroup --name "devrpc-$(Get-Date -Format yyyyMMddHHmmss)" `
            --template-file (Join-Path $PSScriptRoot 'main.bicep') --parameters "@$paramFile" --output none
    }
    finally {
        Remove-Item -LiteralPath $paramFile -Force -ErrorAction SilentlyContinue
    }
}

# Code deployment via the Kudu API with your Entra ID token (works with basic publishing credentials disabled).
$subscriptionId = (Invoke-Az account show --query id -o tsv)
& (Join-Path $PSScriptRoot 'publish.ps1') -Name $Name -ResourceGroup $ResourceGroup -Subscription $subscriptionId
$url = "https://" + (Invoke-Az webapp show --name $Name --resource-group $ResourceGroup --query defaultHostName --output tsv)

Write-Host ""
Write-Host "DevRpc CC server is running: $url" -ForegroundColor Green
if ($generated) {
    Write-Host ""
    Write-Host "Keys (shown once; store them in your password manager):" -ForegroundColor Yellow
    Write-Host "  Agent key  (devrpc / MCP):         $ApiKey"
    Write-Host "  Target key (apps, devrpc-host):    $TargetKey"
}
Write-Host ""
Write-Host "Next:" -ForegroundColor Cyan
Write-Host "  devrpc login --url $url --key <agent key>"
Write-Host "  claude mcp add devrpc -- devrpc mcp"
Write-Host "  On the target: DEVRPC_URL=$url DEVRPC_KEY=<target key>  (or devrpc-host --url $url --key <target key> -- ...)"
Write-Host "  Less trusted machine: give it a key bound to its name instead: devrpc target-key <name>"
