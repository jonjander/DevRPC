// DevRpc CC server on Azure App Service (Linux, .NET 10).
// Single instance on purpose: targets, logs and patches live in memory.

@description('Web app name; becomes https://<name>.azurewebsites.net (globally unique).')
@minLength(2)
@maxLength(60)
param name string

param location string = resourceGroup().location

@description('App Service plan SKU. B1 is the smallest tier with Always On (required to keep WebSocket connections up).')
@allowed([ 'B1', 'B2', 'B3', 'S1', 'P0v3', 'P1v3' ])
param sku string = 'B1'

@description('Agent key (MCP/CLI). Full control. At least 32 random characters.')
@secure()
@minLength(32)
param apiKey string

@description('Optional target key for apps and devrpc-host. Leave empty to use the agent key everywhere.')
@secure()
param targetKey string = ''

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${name}-plan'
  location: location
  kind: 'linux'
  sku: {
    name: sku
    capacity: 1
  }
  properties: {
    reserved: true
  }
}

resource site 'Microsoft.Web/sites@2024-04-01' = {
  name: name
  location: location
  kind: 'app,linux'
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    clientAffinityEnabled: false
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      webSocketsEnabled: true
      alwaysOn: true
      http20Enabled: true
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      healthCheckPath: '/health'
      numberOfWorkers: 1
      appSettings: [
        { name: 'DevRpc__ApiKey', value: apiKey }
        { name: 'DevRpc__TargetKey', value: targetKey }
        { name: 'DevRpc__TrustForwardedHeaders', value: 'true' }
      ]
    }
  }
}

resource ftpCredentials 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: site
  name: 'ftp'
  properties: {
    allow: false
  }
}

output url string = 'https://${site.properties.defaultHostName}'
output siteName string = site.name
