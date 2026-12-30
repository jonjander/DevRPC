<#
.SYNOPSIS
    Prepares an existing Azure web app (Linux, .NET 10, Basic tier or higher) for the DevRpc CC server.

.DESCRIPTION
    - Generates an agent key and a target key (or reuses them from the keys file) and stores them in
      ~/.devrpc/devrpc-azure-keys.json, readable only by you. The keys are never put on a command line.
    - Sets the DevRpc app settings (other settings such as Application Insights are left alone).
    - Enables WebSockets and Always On, sets the health check path and the startup command.
    Then deploy the code with publish.ps1.

.EXAMPLE
    ./deploy/azure/configure-existing.ps1 -Name my-devrpc -ResourceGroup my-rg -Subscription <subscription-id>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Name,
    [Parameter(Mandatory)] [string] $ResourceGroup,
    [Parameter(Mandatory)] [string] $Subscription,
    [string] $KeysFile = (Join-Path $env:USERPROFILE '.devrpc/devrpc-azure-keys.json'),
    [int] $LogMaxMb = 128
)

$ErrorActionPreference = 'Stop'

function New-Key {
    $b = [byte[]]::new(48)
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($b)
    return [Convert]::ToBase64String($b).Replace('+', '-').Replace('/', '_').TrimEnd('=')
}

function Invoke-Az {
    $output = & az @args
    if ($LASTEXITCODE -ne 0) { throw "az $($args[0..2] -join ' ') ... failed (if it mentions MFA/claims: run the az login command it prints)" }
    return $output
}

$site = Invoke-Az webapp show --subscription $Subscription -g $ResourceGroup -n $Name -o json | ConvertFrom-Json
$url = 'https://' + $site.defaultHostName

if (Test-Path $KeysFile) {
    $keys = Get-Content $KeysFile -Raw | ConvertFrom-Json
    Write-Host "Using the existing keys in $KeysFile"
}
else {
    New-Item -ItemType Directory -Force (Split-Path $KeysFile) | Out-Null
    $keys = [pscustomobject]@{ url = $url; apiKey = New-Key; targetKey = New-Key; created = (Get-Date).ToString('o') }
    $keys | ConvertTo-Json | Set-Content -LiteralPath $KeysFile -Encoding utf8
    if ($IsWindows -or $env:OS -eq 'Windows_NT') { icacls $KeysFile /inheritance:r /grant:r "$($env:USERNAME):(R,W)" | Out-Null }
    else { chmod 600 $KeysFile }
    Write-Host "New keys written to $KeysFile"
}

$settingsFile = Join-Path ([IO.Path]::GetTempPath()) ("devrpc-settings-" + [guid]::NewGuid() + ".json")
@{
    'DevRpc__ApiKey'                = $keys.apiKey
    'DevRpc__TargetKey'             = $keys.targetKey
    'DevRpc__TrustForwardedHeaders' = 'true'
    'DevRpc__LogMaxMb'              = "$LogMaxMb"
} | ConvertTo-Json | Set-Content -LiteralPath $settingsFile -Encoding utf8
try {
    Invoke-Az webapp config appsettings set --subscription $Subscription -g $ResourceGroup -n $Name --settings "@$settingsFile" -o none
}
finally {
    [System.IO.File]::Delete($settingsFile)
}

Invoke-Az webapp config set --subscription $Subscription -g $ResourceGroup -n $Name --web-sockets-enabled true --always-on true `
    --startup-file 'dotnet DevRpc.Server.dll' --generic-configurations 'healthCheckPath=/health' -o none

Write-Host "Configured $Name ($url). Next: ./deploy/azure/publish.ps1 -Name $Name -ResourceGroup $ResourceGroup -Subscription $Subscription" -ForegroundColor Green
