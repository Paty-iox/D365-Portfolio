# Contoso Vendor Risk
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://www.youtube.com/watch?v=RmbmR1eiafc)

Vendor risk assessment and compliance management with multi-factor scoring, bulk validation, and ERP integration via virtual tables.

Risk scoring uses configurable weights/thresholds from contoso_apiconfig. Virtual tables connect via OData v4: the ERP vendors come from Azure SQL, the compliance registry is a fixed demo list in the OData API.

## Dataverse Plugins (C# .NET Framework 4.8)

| Plugin | Message |
|--------|---------|
| CalculateVendorRiskScorePlugin | contoso_CalculateVendorRiskScore |
| BulkComplianceCheckPlugin | contoso_BulkComplianceCheck |

.NET Framework 4.8 plugins need Dataverse build 9.2.26092 or later (Message Center post MC1515315).

**Privileges:** Both APIs only read data and run as the caller, so table permissions decide who gets a result, and `ExecutePrivilegeName` is left empty. Callers need read access to all vendors and risk assessments (organization level, because users own these records), and to compliance records, API Config and both virtual tables. With less access to vendors, the bulk check reports vendors of other people as not found, and the risk score stops for them with a general message. With less access to risk assessments, the risk score misses the earlier ones that other people own.

**Risk score:** 0 to 100, where a high score means a high risk: Low below 40, Medium from 40, High from 60, Critical from 80 (default thresholds). The FDD describes the scale the other way round, and its thresholds (Low 80, Medium 60, High 40) are refused. The previous score, its category and the change are only filled in when `IncludeHistoricalTrend` is true.

**Bulk check:** Up to 100 vendors per call. `CheckTypes` takes any of DocumentExpiry, SAMStatus, Debarment, OSHAViolations and ERPStatus, and runs every enabled check when it is left out. The SAM check goes by the status in the registry. It returns the SAM expiry date as well, but does not compare it with today.

**Failed validation:** In both APIs, a document with the validation result Failed never counts as current, whatever its expiry date. It fails the DocumentExpiry check, and raises the risk score as much as an expired document. Both kinds share the maximum deduction `ExpiredDocumentMax`. For an active record with any other result, or none, the expiry date decides. An inactive one counts as expired, unless its status is Superseded. A failed document counts until its record is set to Superseded, so do that once a corrected one has taken its place.

**Two records for one vendor:** A vendor counts as debarred in both APIs when any of its records in the compliance registry says so. Everything else, such as the SAM status or the ERP status, comes from one of its records.

**Settings:** Missing settings use the built-in defaults. Two active API Config records of one type, or a record with settings that cannot be read or used, stop the call with a message that names the problem.

**Failed lookups:** When a virtual table cannot be read, both APIs stop with a message that asks to try again, because a plugin must not carry on after a failed Dataverse call. The FDD (BCC-FD07) describes failed checks per vendor instead. The risk score answers with HTTP 503, so a cloud flow with the default retry policy repeats the call by itself. The bulk check does not, because its Copilot flow has to answer the agent within 100 seconds.

**Outputs:** The code also sets `ConfigSource` and `ConfigWarning` (both APIs) and `RequestedCount`, `ProcessedCount`, `FailFastTriggered` and `SkippedVendorIds` (bulk check). Solution 1.0.0.4 has no response properties for these, so callers do not receive them yet.

**Known limits:**
- Expiry dates are stored in UTC. For users east of Greenwich the stored day is the day before, so a document can count as expired, or as expiring soon, up to a day early. Changing the behavior of `contoso_expirationdate` to Date Only solves it for dates entered afterwards. Dataverse allows that change only once per column, and the dates already stored have to be converted separately.
- The demo ERP database pauses when it is idle. The first call after a pause can fail and ask to try again in a minute.
- The document flow (ProcessVendorComplianceDocument) has no failure branch. When the risk score still cannot be calculated after the repeats, the run stops before it creates the risk assessment, sets the vendor's risk category, completes the document record and sends the e-mail.
- The Copilot flow (Copilot-RunBulkComplianceCheck) has no failure branch either. When the bulk check stops, the agent gets no answer. The message is in the run history of the flow.
- The payment flow (Copilot-GetPaymentStatus) has no failure branch, and it stops for a vendor without a payment. The agent gets no answer then.
- The assembly uses Newtonsoft.Json 13 without including it, and relies on the copy that Dataverse loads. A plug-in package would include it, but needs a new registration.

## Azure Functions (.NET 10 Isolated)

| Function | Trigger |
|----------|---------|
| GetVendors | HTTP (OData) |
| GetVendorById | HTTP (OData) |
| GetComplianceRecords | HTTP (OData) |
| GetComplianceById | HTTP (OData) |
| GetMetadata | HTTP (OData $metadata) |

**Access:** Every request needs a function key in the header `x-functions-key` and is answered with 401 without one. For the two virtual tables, their data source in Dataverse adds it.

**Filters:** `$filter` works on every column of both tables, with `and`, `or`, `not`, brackets, `eq`, `ne`, `gt`, `ge`, `lt`, `le`, `in`, `contains`, `startswith` and `endswith`. Ids only work with `eq`, `ne` and `in`. As in Dataverse, capitals in the text make no difference. A filter that cannot be read, or that asks for more than this, is answered with 400 and the reason. An id in a form that this API never gives out finds no row.

**Number of rows:** 100 when the request has no `$top`, and never more than 1000. `$skip` and `$count` work as well, `$select` and `$orderby` are ignored.

## Dataverse Tables

| Table | Type |
|-------|------|
| contoso_vendor | Native |
| contoso_compliancerecord | Native |
| contoso_riskassessment | Native |
| contoso_apiconfig | Native |
| contoso_erpvendormaster | Virtual Table |
| contoso_complianceregistry | Virtual Table |

## Configuration

| Setting | Purpose |
|---------|---------|
| SqlConnectionString | Azure SQL connection for OData API |
| Data source `Contoso ERP OData` in Dataverse | Address and function key of the OData API, for both virtual tables |
| contoso_apiconfig (type=100000000) | Risk scoring weights/thresholds |
| contoso_apiconfig (type=100000001) | Bulk compliance settings |

## Deployment

Solution file: `Solutions/ContosoVendorDemo_1_0_0_4.zip`. It contains plugin version 1.0.0.0, so import it first, and update the assembly after every import. It also contains the data source, but no key, so check the address and the key after every import.

**Azure resources:** `Infrastructure/rg-contoso-vendor-demo-template.json` creates the function app with its storage account and Application Insights, the database server with the database `ContosoERP`, and the demo machine, all in Australia East. It is meant for a new resource group. Run these in this folder:

```bash
az group create --name <resource-group> --location australiaeast
az deployment group create --resource-group <resource-group> --template-file Infrastructure/rg-contoso-vendor-demo-template.json
```

The second command asks for the names of the resources, the Microsoft Entra administrator of the database server, the password of the demo machine, and the addresses that can reach the server and the machine. The names of the function app, the database server and the storage account must be unique in Azure. The database server accepts only Microsoft Entra accounts, no SQL logins. Then set up the database as its administrator, from the address in `sqlClientIpAddress`:
1. In the Azure portal, open the query editor of the database and run `Code/ContosoErpODataApi/create-vendor-table.sql`. The table is empty at first. It needs one row for each vendor, with the vendor number from Dataverse.
2. Run `Code/ContosoErpODataApi/setup-sql-access.ps1`. The function app signs in to the database with its own identity, and the script gives this identity read access. It looks the identity up in Microsoft Entra ID, which members of the tenant can do by default and guests cannot. Run it again if it could not connect because the database was paused, and whenever the function app was deleted and created again, because the app then has a new identity.
3. The payment flow (Copilot-GetPaymentStatus) reads invoices and payments straight from the database. Run `Code/ContosoErpODataApi/create-payment-tables.sql` in the query editor for it. Both tables are empty at first. An invoice counts as open while its status is `Open` or `Partial`.
4. Give an account of your tenant read access to these two tables. The SQL connection of the flow does not work with guest accounts.

   ```sql
   CREATE USER [<account>] FROM EXTERNAL PROVIDER;
   GRANT SELECT ON dbo.ERP_Invoices TO [<account>];
   GRANT SELECT ON dbo.ERP_Payments TO [<account>];
   ```

5. Connect the payment flow with this account and a sign-in with Microsoft Entra ID. Then replace `default` in both SQL actions with the server `<server-name>.database.windows.net` and the database `ContosoERP`, because `default` only works with an SQL login. Do this again after every import of the solution.

In an existing resource group, first run the second command with `what-if` instead of `create`. It shows what a deployment would change, without changing anything. Every resource in the template gets exactly the settings of the template, so what was changed by hand is usually lost. That includes security rules, peerings and unused subnets that were added to the demo network. An added subnet that is in use stops the deployment. Other resources that are not in the template stay, such as old firewall rules of the database server. Also note:
- Prepare an existing database server before the deployment. Whatever still signs in with an SQL login then loses its access. The server needs the administrator from the parameters, and SQL logins have to be off:

  ```bash
  az sql server ad-admin create --resource-group <resource-group> --server-name <server-name> --display-name <administrator-name> --object-id <administrator-object-id>
  az sql server ad-only-auth enable --resource-group <resource-group> --name <server-name>
  ```

- All settings of the function app are replaced, so publish the functions afterwards. A deployment that fails at another resource can already have replaced them, so publish in that case too. If the app already has an identity, run the access script before the deployment too, as the administrator of the database server and from an address that its firewall already allows.
- Application Insights writes to the workspace of the template from then on. Older data stays in the previous one.
- A demo machine of another size is resized and restarted. The deployment fails if that size has a temporary disk, as `Standard_D2s_v3` does, or if the machine has another image. Enter the password that the machine already has.

**Function key:** Enter it in Dataverse before you publish the functions, because both virtual tables stop answering without it:
1. In the function app, create a host key under App keys. It works for all five functions.
2. In Dataverse, open the data source `Contoso ERP OData` under Advanced settings > Administration > Virtual Entity Data Sources. The URL is `https://<function-app-name>.azurewebsites.net/api/odata/`.
3. Add a request parameter of the type Header, with the name `x-functions-key` and the key as its value.

Run these in this folder:

```bash
# Azure Functions: needs the .NET 10 SDK and Azure Functions Core Tools 4.1.2 or later, which also set the function app to .NET 10
(cd Code/ContosoErpODataApi && func azure functionapp publish <function-app-name> --dotnet-isolated)

# Dataverse Plugins: update the registered assembly (its id is shown in the Plug-in Registration Tool)
(cd Code/Contoso.VendorRisk.Plugins && dotnet build -c Release &&
  pac plugin push --pluginId <assembly-id> --pluginFile bin/Release/net48/Contoso.VendorRisk.Plugins.dll --type Assembly)
```

After an update, run `Code/ContosoErpODataApi/test-api.ps1`, which asks for the function key and reads the vendors. Then calculate one risk score and run one bulk check for two vendors, to see that both settings records are accepted and both virtual tables answer.

## Documentation

- [Video](https://www.youtube.com/watch?v=RmbmR1eiafc)
- [Architecture](./Documentation/Contoso%20Vendor%20Risk%20Solution%20Architecture.png)
- [FDD](./Documentation/DEMO_Contoso_Vendor_Risk_FDD_v1.1.pdf)
