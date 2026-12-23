# Read the vendors through the API
#
# Usage:
#   ./test-api.ps1 -BaseUrl https://<function-app-name>.azurewebsites.net
param(
    [Parameter(Mandatory = $true)]
    [string]$BaseUrl
)

try {
    $response = Invoke-WebRequest -Uri "$($BaseUrl.TrimEnd('/'))/api/odata/VendorMaster" -UseBasicParsing
    Write-Host "Status: $($response.StatusCode)"
    Write-Host $response.Content

    # A sign-in page also comes with status 200
    if ($null -eq ($response.Content | ConvertFrom-Json).value) {
        throw "The answer is not a list of vendors"
    }
} catch {
    Write-Host "Error: $($_.Exception.Message)"
    $response = $_.Exception.Response
    if ($response) {
        $body = $_.ErrorDetails.Message
        if (-not $body -and $response -is [System.Net.HttpWebResponse]) {
            # Windows PowerShell does not read an answer that comes without its length
            $body = (New-Object System.IO.StreamReader($response.GetResponseStream())).ReadToEnd()
        }
        Write-Host "Response Body:"
        Write-Host $body
    }
    exit 1
}
