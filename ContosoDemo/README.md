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

**Failed validation:** In both APIs, a document with the validation result Failed never counts as current, whatever its expiry date. It fails the DocumentExpiry check, and raises the risk score as much as an expired document. Both kinds share the maximum deduction `ExpiredDocumentMax`. For an active record with any other result, or none, the expiry date decides. An inactive one counts as expired, unless its status reason is Superseded. A superseded record never counts, whatever its result, and neither does an insurance certificate that a newer check has replaced.

**Insurance certificates:** The document flow adds a compliance record each time it checks a file of a known vendor. In two cases, a newer check automatically takes the place of an older one:
- A new check of a SharePoint file replaces the earlier checks of that file for the same vendor.
- A failed certificate is also replaced by a check of a file that was uploaded later, when the first check of that file for this vendor came after the failure.

In both cases, the start dates of the policies decide when this happens. As long as the newer certificate has not replaced the older one, both count:
- When both start on the same day, the newer one replaces the older one at once.
- When the newer one starts later, it replaces the older one as soon as it has started (start date not later than the day after the `AssessmentDate`, in the bulk check not later than tomorrow in UTC). So an early renewal does not make up for a failed certificate of the policy that is still running.
- When the newer one starts earlier, it never replaces the older one. So the certificate of the running policy does not make up for a failed renewal, even when it is put into the same file.

With an `AssessmentDate` in the past, a failure that was only corrected later still counts. When a failed insurance certificate that is not superseded was checked by the end of that day (in UTC), the insurance certificates from files that were checked after that day are left out. Nothing is left out in two cases:
- That day was yesterday (in UTC), because it can still be today in the time zone of the caller.
- An insurance certificate that was checked by the end of that day, the failed one included, is inactive and was last changed after that day. It can have been deactivated since, and a later one can have taken its place.

The newer check counts with its own result and expiry date, so it can be a failure as well. Its certificate can come from another insurer, because each one has to show the whole minimum cover by itself. The replaced record stays as it is, so views and the agent's list of compliance records still show it. A new check of another file leaves the failure in place when that file was uploaded earlier, or had already been checked for this vendor before the failure, because it can hold an older certificate. A certificate that had passed is never replaced by another file, so its renewal in another file needs the step by hand below.

Both APIs go by the number of the file (`contoso_sharepointitemid`), the time of the check (`contoso_validateddate`, without it `createdon`) and the start of the policy (`contoso_issuedate`, without it the policy counts as one that starts earlier than any other). The document flow fills these columns. An import of older records has to bring them as well, with the status and status reason of each record. For files from another library, see the known limits.

These records are never replaced automatically:
- records without the number of a file, or without the validation result Passed or Failed (they replace nothing either)
- certificates that had passed and were deactivated by hand as Expired or Revoked

**Replacing records by hand:** When a record still counts although it should not, deactivate it and choose the status reason Superseded. With the default one, Expired, it still counts as expired. If it is already inactive, activate it first. This concerns, for example, the records in the list above, all other document types, a certificate that had passed and was renewed in another file, a failed one that was corrected in an older file or with an earlier start date, and records that were stored by mistake or for the wrong vendor. When you do this, also set to Superseded every other record of the vendor that should no longer count, even if a newer check has already replaced it: a superseded record replaces nothing, so the ones that it had replaced can count again.

When a new document takes the place of an old one, first make sure that the new one has a record of its own. As long as the new one has not started, do not deactivate the record of an old one that starts earlier. The recommendation for failed documents always waits until the new one is in force.

**Checking a certificate:** The document flow (ProcessVendorComplianceDocument) starts when a file is uploaded to the SharePoint folder `Vendor Documents/Insurance Certificates` or changed there. The desktop flow then reads the file of the same name in `C:\PADDemo\Insurance` on its own machine, so a corrected version has to be there before it is uploaded. Any change to a file, even if only to its properties, has it checked again. An old certificate counts again then, even if another file had replaced it or its record is superseded, because every check adds a record.

**Stored score:** The flow then calculates the risk score and stores it. A change by hand in Dataverse, a document that expires or a renewal that starts does not change the stored score until the flow runs again for a file of the vendor. To start it, change a property of one of these files, but not its name. First look at all records of the file, also the inactive ones (`contoso_sharepointitemid` is the number of the file): the last one has to be an active insurance certificate with the validation result Passed that expires later than tomorrow. If there is no such file, wait for the next certificate, because a new check of any other file can change the result. Calling the API directly stores nothing.

**Two records for one vendor:** A vendor counts as debarred in both APIs when any of its records in the compliance registry says so. Everything else, such as the SAM status or the ERP status, comes from one of its records.

**Settings:** Missing settings use the built-in defaults. Two active API Config records of one type, or a record with settings that cannot be read or used, stop the call with a message that names the problem.

**Failed lookups:** When a virtual table cannot be read, both APIs stop with a message that asks to try again, because a plugin must not carry on after a failed Dataverse call. The FDD (BCC-FD07) describes failed checks per vendor instead. The risk score answers with HTTP 503, so a cloud flow with the default retry policy repeats the call by itself. The bulk check does not, because its Copilot flow has to answer the agent within 100 seconds.

**Outputs:** The code also sets `ConfigSource` and `ConfigWarning` (both APIs) and `RequestedCount`, `ProcessedCount`, `FailFastTriggered` and `SkippedVendorIds` (bulk check). Solution 1.0.0.4 has no response properties for these, so callers do not receive them yet.

**Known limits:**
- Expiry dates are stored in UTC. For users east of Greenwich the stored day is the day before, so a document can count as expired, or as expiring soon, up to a day early. Changing the behavior of `contoso_expirationdate` to Date Only solves it for dates entered afterwards. Dataverse allows that change only once per column, and the dates already stored have to be converted separately. A renewal counts as started from the day before its start date, and up to two days before it when that date was entered east of Greenwich. A start date that was entered there also counts as one day earlier than the same date from the document flow, so such a certificate does not replace a failed one of the same policy from the flow. Then the step by hand is needed.
- Which check of an insurance certificate is the newer one depends on the time at which it ends. When two versions of a file are checked at the same time, the check that ends last is the newer one, even if it is the one of the older version. So wait until the check of one certificate has ended before you upload the next one.
- The files, the times of their checks and the start dates decide whether one certificate replaces another. So an older certificate for the same policy can replace a failed one when it is put into the same file or uploaded again as a new file, or when its first check for the vendor comes late, for example because an earlier run of the flow failed.
- When the record of the first check of a file is missing, the next check counts as its first one. A failure that has not been corrected can stop counting then. So do not delete the records of insurance certificates, not even superseded ones.
- Every SharePoint library numbers its files separately, and only the numbers are compared. Right before the document flow is connected to another library, set every record that a newer check has replaced to Superseded. Then empty `contoso_sharepointitemid` in all compliance records, also in the superseded ones. The form locks this column, so use a script for it. After an import, do both with the records of files from another library. From then on, these records only stop counting when they are set to Superseded by hand. Do not upload the old certificates to the new library, because they would count twice.
- The desktop flow already fails a certificate on the last day of its policy. Both APIs count one that has passed as current until the end of that day.
- `contoso_validateddate` only shows the date, in the time zone of the user, but also stores the time. Two checks on the same day need it for their order. So do not change the behavior of this column to Date Only, and import its values with the time.
- With an `AssessmentDate` in the past, the records that count have the values and the status of today, and only their dates are compared with that day. So documents from after that day count as well, except for the insurance certificates that are left out as described above. In the two cases named there, a failure that was only corrected later can still be missing. For an imported insurance certificate that is inactive, the second case applies to every day from its check until the day before the import, because the import is its last change.
- The manual flow API TEST FLOW calculates the current score of every vendor and stores its risk category. In an environment that was set up with an older copy of the solution file, it can still calculate for a fixed day, such as 9 January 2026. Then set its `AssessmentDate` to `utcNow()` before you start it.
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
