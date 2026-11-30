<#
.SYNOPSIS
    Points an m4d-api environment's Search alias at a new song index, after an index version cutover.

.DESCRIPTION
    The partner API reads songs through an alias (songs-api-test or songs-api-prod), so it follows
    an index cutover without a redeploy. Its Search Index Data Reader role is on the index itself,
    not the alias, so the order matters:

      1. grant the function's identity the role on the new index
      2. wait for the role to propagate
      3. repoint the alias
      4. check /v1/health, which queries Search through the alias

    In the other order the API returns 503 until the role arrives. The role on the old index is
    left in place, so repointing back (rerun with the old index) works at once.

    See architecture/runbooks/search-index-breaking-migration.md for where this fits.

.PARAMETER Environment
    test or prod.

.PARAMETER Index
    The index to point the alias at, e.g. songs-prod-4.

.PARAMETER WaitMinutes
    How long to wait between granting the role and repointing the alias. Azure role assignments
    usually take effect within a few minutes. Use 0 when the role was granted earlier (for
    example, when repointing back).

.EXAMPLE
    ./m4d-api/infra/repoint-alias.ps1 -Environment prod -Index songs-prod-4
#>
param(
    [Parameter(Mandatory)]
    [ValidateSet('test', 'prod')]
    [string]$Environment,

    [Parameter(Mandatory)]
    [string]$Index,

    [int]$WaitMinutes = 5
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$name = if ($Environment -eq 'prod') { 'm4d-api' } else { 'm4d-api-test' }
$alias = "songs-api-$Environment"
$searchService = 'music4dance'
$searchResourceGroup = 'm4d-Web'
$apiVersion = '2026-04-01'
$searchUri = "https://$searchService.search.windows.net"

$adminKey = az search admin-key show --service-name $searchService --resource-group $searchResourceGroup `
    --query primaryKey --output tsv
$headers = @{ 'api-key' = $adminKey }

# Fails here, before anything changes, if the index doesn't exist
$null = Invoke-RestMethod -Headers $headers -Uri "$searchUri/indexes/$($Index)?api-version=$apiVersion"
$current = (Invoke-RestMethod -Headers $headers -Uri "$searchUri/aliases/$($alias)?api-version=$apiVersion").indexes[0]
if ($current -eq $Index) {
    Write-Host "$alias already points at $Index"
    return
}

Write-Host "Granting $name Search Index Data Reader on $Index"
$principalId = az functionapp identity show --resource-group $name --name $name --query principalId --output tsv
$searchId = az search service show --name $searchService --resource-group $searchResourceGroup `
    --query id --output tsv
az role assignment create --assignee-object-id $principalId --assignee-principal-type ServicePrincipal `
    --role 'Search Index Data Reader' --scope "$searchId/indexes/$Index" --output none

if ($WaitMinutes -gt 0) {
    Write-Host "Waiting $WaitMinutes minutes for the role to propagate"
    Start-Sleep -Seconds ($WaitMinutes * 60)
}

Write-Host "Repointing $alias from $current to $Index"
$body = @{ name = $alias; indexes = @($Index) } | ConvertTo-Json
$null = Invoke-RestMethod -Method Put -Headers $headers -ContentType 'application/json' -Body $body `
    -Uri "$searchUri/aliases/$($alias)?api-version=$apiVersion"

# Alias changes take about 10 seconds, and the health endpoint caches its Search check for 30
$hostName = az resource show --resource-group $name --name $name --resource-type Microsoft.Web/sites `
    --query properties.defaultHostName --output tsv
foreach ($attempt in 1..8) {
    Start-Sleep -Seconds 15
    $response = Invoke-WebRequest -Uri "https://$hostName/v1/health" -SkipHttpErrorCheck
    Write-Host "  $($response.StatusCode) $($response.Content)"
    if ($response.StatusCode -eq 200 -and $attempt -ge 3) {
        Write-Host "$alias -> $Index"
        return
    }
}

Write-Warning "Health is still failing. The role may not have propagated yet; to go back now, run:"
Write-Warning "  ./m4d-api/infra/repoint-alias.ps1 -Environment $Environment -Index $current -WaitMinutes 0"
exit 1
