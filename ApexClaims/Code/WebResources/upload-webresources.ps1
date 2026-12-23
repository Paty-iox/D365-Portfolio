#Requires -Version 7.0
#Requires -Modules @{ ModuleName = "Az.Accounts"; ModuleVersion = "2.17.0" }

<#
.SYNOPSIS
    Creates or updates the Apex Claims web resources in a development environment, then publishes them.
.EXAMPLE
    Connect-AzAccount
    ./upload-webresources.ps1 -EnvironmentUrl https://yourorg.crm.dynamics.com
#>
param (
    [Parameter(Mandatory)]
    [string]$EnvironmentUrl
)

$ErrorActionPreference = "Stop"

# Name is the web resource name that the forms use. Type: 1 = HTML, 3 = JScript.
$webResources = @(
    @{ File = "new_ClaimLocationMap.html"; Name = "new_new_ClaimLocationMap"; DisplayName = "Claim Location Map"; Type = 1 }
    @{ File = "new_ClaimFormScripts.js"; Name = "new_ClaimFormScripts"; DisplayName = "Claim Form Scripts"; Type = 3 }
    @{ File = "scripts/new_policy_form.js"; Name = "new_polic_form"; DisplayName = "Policy Form Script"; Type = 3 }
)

$environment = $EnvironmentUrl.TrimEnd("/")
$api = "$environment/api/data/v9.2"

$secureToken = (Get-AzAccessToken -ResourceUrl $environment -AsSecureString).Token
$request = @{
    ContentType = "application/json"
    Headers = @{
        "Authorization" = "Bearer $(ConvertFrom-SecureString -SecureString $secureToken -AsPlainText)"
        "OData-MaxVersion" = "4.0"
        "OData-Version" = "4.0"
        "Prefer" = "return=representation"
    }
}

$ids = foreach ($webResource in $webResources) {
    $file = Join-Path $PSScriptRoot $webResource.File
    $body = @{ content = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($file)) }

    $existing = Invoke-RestMethod @request -Uri "$api/webresourceset?`$select=webresourceid&`$filter=name eq '$($webResource.Name)'"

    if ($existing.value.Count -gt 0) {
        $id = $existing.value[0].webresourceid
        Invoke-RestMethod @request -Method Patch -Uri "$api/webresourceset($id)" -Body ($body | ConvertTo-Json) | Out-Null
        Write-Host "Updated $($webResource.Name)"
    }
    else {
        $body.name = $webResource.Name
        $body.displayname = $webResource.DisplayName
        $body.webresourcetype = $webResource.Type
        $id = (Invoke-RestMethod @request -Method Post -Uri "$api/webresourceset" -Body ($body | ConvertTo-Json)).webresourceid
        Write-Host "Created $($webResource.Name)"
    }

    $id
}

$published = ($ids | ForEach-Object { "<webresource>{$_}</webresource>" }) -join ""
$parameterXml = "<importexportxml><webresources>$published</webresources></importexportxml>"
Invoke-RestMethod @request -Method Post -Uri "$api/PublishXml" -Body (@{ ParameterXml = $parameterXml } | ConvertTo-Json) | Out-Null

Write-Host "Published $($ids.Count) web resources to $environment"
