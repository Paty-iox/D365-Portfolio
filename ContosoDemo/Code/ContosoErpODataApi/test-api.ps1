# Read the vendors through the API
#
# Usage:
#   ./test-api.ps1 -BaseUrl https://<function-app-name>.azurewebsites.net
#
# The script asks for the function key, so that the key does not stay in the command history
param(
    # Plain HTTP only for this computer, because the request contains the key
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^(https://|http://localhost[:/])')]
    [string]$BaseUrl,

    [Parameter(Mandatory = $true)]
    [securestring]$FunctionKey
)

try {
    # The header needs the key as plain text. A redirect would pass it on to another site
    $headers = @{ 'x-functions-key' = (New-Object System.Net.NetworkCredential('', $FunctionKey)).Password }
    $response = Invoke-WebRequest -Uri "$($BaseUrl.TrimEnd('/'))/api/odata/VendorMaster" -Headers $headers -MaximumRedirection 0 -UseBasicParsing
    Write-Host "Status: $($response.StatusCode)"
    Write-Host $response.Content

    # A page of another site can also come with status 200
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
