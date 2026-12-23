# Setup SQL access for Function App managed identity
#
# Usage:
#   ./setup-sql-access.ps1 -SqlServerName <server-name> -FunctionAppName <function-app-name> [-DatabaseName ContosoERP]
param(
    # Azure SQL logical server name, without the .database.windows.net suffix
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-z0-9-]+$')]
    [string]$SqlServerName,

    [ValidatePattern('^[A-Za-z0-9_-]+$')]
    [string]$DatabaseName = "ContosoERP",

    # Function App whose managed identity is granted read access
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9-]+$')]
    [string]$FunctionAppName
)

$token = az account get-access-token --resource https://database.windows.net/ --query accessToken -o tsv
if ($LASTEXITCODE -ne 0 -or -not $token) {
    Write-Host "Error: No access token for the database. Sign in with 'az login' first."
    exit 1
}

$applicationId = az ad sp list --filter "displayName eq '$FunctionAppName' and servicePrincipalType eq 'ManagedIdentity'" --query "[].appId" -o tsv
if ($LASTEXITCODE -ne 0 -or $applicationId -isnot [string]) {
    Write-Host "Error: Could not find exactly one managed identity with the name $FunctionAppName in Microsoft Entra ID."
    exit 1
}

$connectionString = "Server=tcp:${SqlServerName}.database.windows.net,1433;Database=${DatabaseName};Encrypt=True;TrustServerCertificate=False;"

$connection = New-Object System.Data.SqlClient.SqlConnection
$connection.ConnectionString = $connectionString
$connection.AccessToken = $token

try {
    $connection.Open()
    Write-Host "Connected to SQL Database"

    $command = $connection.CreateCommand()

    # A function app that was created again has a new identity, so the user of the old one is removed
    $command.CommandText = @"
IF EXISTS (SELECT 1 FROM sys.database_principals
           WHERE name = '${FunctionAppName}' AND CAST(CAST(sid AS varbinary(16)) AS uniqueidentifier) <> @applicationId)
    DROP USER [${FunctionAppName}];
"@
    [void]$command.Parameters.AddWithValue("@applicationId", [guid]$applicationId)
    [void]$command.ExecuteNonQuery()
    $command.Parameters.Clear()

    # Create user for managed identity by its application id, because names in Microsoft Entra ID are not unique.
    # The user can exist without the role, so the role is granted every time
    $sid = "0x" + [System.BitConverter]::ToString(([guid]$applicationId).ToByteArray()).Replace("-", "")
    $command.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = '${FunctionAppName}')
    CREATE USER [${FunctionAppName}] WITH SID = ${sid}, TYPE = E;

ALTER ROLE db_datareader ADD MEMBER [${FunctionAppName}];
"@
    [void]$command.ExecuteNonQuery()

    Write-Host "Managed identity user setup complete!"
}
catch {
    Write-Host "Error: $($_.Exception.Message)"
    exit 1
}
finally {
    $connection.Close()
}
