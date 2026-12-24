# Apex Claims
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://youtu.be/v14AGGMQdQw)

Claims processing with fraud scoring, geocoding, and weather lookup.

## Plugins (C# .NET Framework 4.8)

| Plugin | Trigger | Filtering columns on Update | Columns of the pre-image on Update |
|--------|---------|-----------------------------|------------------------------------|
| ClaimGeocoder | Create/Update on Claim | `new_incidentlocation` | `new_incidentlocation`, `new_incidentlatitude`, `new_incidentlongitude` |
| ClaimWeather | Create/Update on Claim | `new_incidentlatitude`, `new_incidentlongitude`, `new_incidentdate` | `new_incidentlatitude`, `new_incidentlongitude`, `new_incidentdate`, `new_weatherconditions` |
| ClaimPortalRules | Create/Update on Claim, Update on Claim Document | `new_digitalsignature` on Claim, `new_file` on Claim Document | none |

.NET Framework 4.8 plugins need Dataverse build 9.2.26092 or later (Message Center post MC1515315).

### Geocoder and weather

Async to avoid ~1-2s API latency blocking saves.

**Registration:** `new_claim`, Post-Operation, Asynchronous. Each Update step needs a pre-image with the name and entity alias `PreImage`.

**What a lookup changes:** A result fills empty coordinates or weather and replaces old ones, which the claim already had before the save. When a location or date is emptied, or is replaced and nothing is found for the new one or its lookup fails, the old values are cleared, because they belong to the old location or date. New values, which came with the save or later, are kept, also when Dataverse runs the job again after a failure. A value that is the same as before the save counts as old. If only one of the two coordinates is new, a result replaces both, and without one both stay. Coordinates are not cleared on a claim that had no location before the save, and weather is not cleared on one that had no coordinates or no incident date.

The pre-image shows which values are old, so it needs all the columns in the table. If a column is missing from it, old values can stay on the claim. On an Update step without a pre-image, a result replaces any value, and nothing is cleared unless the location is emptied.

**Saves during a job:** A plugin writes only if nobody has saved the claim since it was read. Otherwise it reads the claim again and decides anew, so it never overwrites a save it has not seen. A result is written only while the claim still has the location, or the coordinates and the day, that it was looked up for. If these were emptied by then, the old values are cleared. If they were replaced, the old values stay, because the job of that save looks the new ones up. If the claim had none when the job started and has them now, the job runs again before it clears anything, because only a lookup shows whether the old values still apply. Writing this way needs optimistic concurrency on `new_claim`, which Dataverse switches on for custom tables by default.

**Failures:** A temporary failure (no answer within 15 seconds, HTTP 408, 429 or 5xx) asks Dataverse to run the job again. So does a claim that is saved each time the plugin tries to write, five times in a row. Any other failure ends the system job as failed. The message names the URL or key when the URL does not start with `https://` or the function refuses the call. For anything else, such as a wrong URL that answers with a sign-in page, the plugin trace has the detail.

**Known limits:**
- Dataverse gives plugins the incident date and time in UTC, and the weather is looked up for that UTC day. For incidents early in the morning east of Greenwich, or late in the evening west of it, this is not the local day. Changing the behavior of `new_incidentdate` to Time Zone Independent solves it for dates entered afterwards, except that a claim entered before its day has begun in UTC gets no weather, because the plugin takes that date for a future one. Dataverse allows that change only once per column, and does not convert the dates already stored.
- Weather entered before the geocoder has written or cleared the coordinates counts as old, also when it came with a new claim or a new location. It is replaced when weather is found. When none is, it is cleared, unless the claim had no coordinates until then.
- When a location or date is changed and then changed back, coordinates or weather typed for it can be lost if its lookup finds nothing or fails.
- A value that is the same as before the save also counts as old when an import sends it with the new location or date, when somebody enters it again, or when a newer job has found it. A job can clear it when its lookup finds nothing or fails, even one that was still waiting or that Dataverse runs again after a failure.
- An update that sends the location, coordinates or date again, even unchanged, starts a new lookup, and its result replaces values that were corrected by hand.

### Portal rules

ClaimPortalRules checks calls from the claims portal before they are saved. Saves by staff, flows and imports always pass.

- A new claim can only have the status Submitted (100000003). Without a status it becomes a Draft.
- A stored signature or document file cannot be replaced or removed once its claim or document is 30 minutes old. Until then it can be sent again, for example when the first upload got no clear answer. After that, the New Claim page keeps what is stored, sends the rest and tells the customer. A first upload is accepted at any time.

**Registration:** three synchronous steps without a pre-image. The Update steps have to run in Pre-Operation, because a plugin in Pre-Validation does not see the upload call that an update belongs to.

| Message | Table | Stage | Filtering columns |
|---------|-------|-------|-------------------|
| Create | `new_claim` | Pre-Validation | |
| Update | `new_claim` | Pre-Operation | `new_digitalsignature` |
| Update | `new_claimdocument` | Pre-Operation | `new_file` |

If the Plug-in Registration Tool does not offer these filtering columns, leave the filter empty. The plugin checks the column itself.

## Azure Functions (Node.js)

| Function | Endpoint |
|----------|----------|
| FraudDetection | POST /api/fraud/detect |
| GeocodeLocation | POST /api/geocodelocation |
| WeatherLookup | POST /api/weatherlookup |

Fraud score computed from claim type, amount, day of the week, reporting delay, location, and description.

**Known limit:** FraudDetection reads the incident time as UTC. The claims portal saves the local time instead, and so does the claim form once `new_incidentdate` is Time Zone Independent. East of Greenwich, an incident then seems to lie in the future for some hours, 10 or 11 in Sydney. A claim that is filed in that time gets no points for "Rapid claim submission".

GeocodeLocation and WeatherLookup answer with `success: false` and HTTP 200 when there is no result, and with an HTTP error when they fail. The plugins rely on this difference, so publish the functions before the plugins.

## PCF Control (TypeScript/React)

**FraudRiskBar** - Color-coded risk bar (0-100).

| Property | Type |
|----------|------|
| riskScore | Whole Number |
| showLabel | Boolean |
| showTicks | Boolean |
| showHeader | Boolean |
| enableAnimation | Boolean |
| enablePulse | Boolean |
| barHeight | Whole Number |

## Web Resources

| File | Name in Dataverse | Type |
|------|-------------------|------|
| new_ClaimFormScripts.js | new_ClaimFormScripts | JavaScript |
| new_ClaimLocationMap.html | new_new_ClaimLocationMap | HTML (Azure Maps) |
| scripts/new_policy_form.js | new_polic_form | JavaScript |

Setup, upload script and tests: [Code/WebResources](./Code/WebResources/README.md)

## Configuration

Environment Variables in Dataverse:

| Variable | Purpose |
|----------|---------|
| `new_geocodeapiurl` | Geocoding function URL |
| `new_geocodeapikey` | Geocoding function key |
| `new_weatherapiurl` | Weather function URL |
| `new_weatherapikey` | Weather function key |
| `new_FraudDetectionApiUrl` | Fraud detection function URL (intake flow) |
| `new_frauddetectionapikey` | Fraud detection function key (intake flow) |
| `new_azuremapskey` | Azure Maps key for the map on the claim form |

The claims solution (the zip file in the folder `Solutions`) contains these variables without values, so its import in Power Apps asks for them. Enter the URLs and keys of your own functions and your own Azure Maps key, and do it before you register the plugins. A function URL must start with `https://` and include the endpoint, for example `https://<name>.azurewebsites.net/api/fraud/detect`.

After the import, check that the flow Claim Intake Orchestrator is on. It can only be turned on when its two variables have a value. If you change one of them later, turn the flow off and on again, because it uses the old value until then.

Plugins and scripts use the current value, or the default value when there is no current one. When a URL or key is missing, a lookup that is due is skipped and the claim keeps its values.

The flow Claim Photo Processor sends damage photos to Azure Vision. It has the key in its step **Analyze Image** and not in a variable, so enter yours there after the import: turn the flow off, replace `YOUR-AZURE-VISION-KEY`, save the flow, and turn it on again. The step calls the endpoint for Australia East. When your resource is in another region, change the address too.

GeocodeLocation reads its own Azure Maps key from the application setting `AZURE_MAPS_KEY` of the function app. Publishing does not upload it from `local.settings.json`.

## Deployment

Run these in this folder:

```bash
# Functions
(cd Code/AzureFunctions && npm install --omit=dev && func azure functionapp publish <name> --javascript)

# Plugins: build, then register or update the assemblies with the Plug-in Registration Tool
(cd Code/Plugins && dotnet build ClaimGeocoder -c Release && dotnet build ClaimWeather -c Release &&
  dotnet build ClaimPortalRules -c Release)

# PCF: build the control, copy it into its solution, and pack that
(cd Code/PCF/FraudRiskBar && npm install && dotnet build FraudRiskBar.pcfproj -c Release &&
  cp out/controls/FraudRiskBar/* Solutions/src/Controls/ApexInsurance.FraudRiskBar/ &&
  dotnet build Solutions -c Release)

# Portal, see the steps below. 2 is the enhanced data model, a site with the standard one needs 1
pac pages upload --path Portal --modelVersion 2
```

Import the packed control (`Code/PCF/FraudRiskBar/Solutions/bin/Release/Solutions.zip`) before the claims solution, which depends on it. A Release build packs a managed solution, a Debug build an unmanaged one. The claims solution contains no plugins, so register them as described above. Its web resources are older than the code in this folder, so update them after importing it. The import asks for the values under [Configuration](#configuration), where you also find how to set the key of the photo flow.

**Portal:** follow these steps in this order:
1. Set the behavior of `new_incidentdate` to Time Zone Independent, because the pages save and show the incident time as it was entered. For claims that were entered in the model-driven app before that change, they show the time in UTC. The solution file here is a managed one, and Dataverse can refuse to change a managed column. In that case, change the column where the solution is developed and import a new version of it.
2. Upload the folder with the command above. `pac pages list -v` shows which data model a site has.
3. Compare the table permissions of the site with the folder, including their access types and web roles. Remove those that are not in the folder, because an upload can leave them in place.
4. Check the two column permission profiles. Both belong to the web role Policyholder: `Claim - Customer Columns` with three columns, and `Claim Document - Customer Columns` with one. If one is missing, repeat the upload with `--forceUploadAll`. Column permissions do not work on a site with the enhanced authorization model.
5. In a new environment, reactivate the site, which is listed under **Inactive sites** on the Power Pages home page. Do this only now, because the solution file contains older settings and permissions of the site.
6. Give the contacts of customers the web role Policyholder. Without it, the site refuses a new claim at the last step. Each customer also needs a policy that names their contact as the customer, because the site only finds a customer's own policies.
7. As a test customer, file a claim with a signature, a photo and a document, and open it from the dashboard. The page has to show the signature, and the photo and the document have to be stored on the claim.
8. Test ClaimPortalRules half an hour later. A call of the site's Web API that sends another file for the same document has to fail, and so does one that removes the file. Staff can still replace it in the model-driven app. A first file for a document that has none has to be accepted at any time. The site answers a refused call with a general error. It only passes the plugin's reason on when the site setting `Webapi/error/innererror` is on.

The tests of the pages and settings are in [Code/PortalTests](./Code/PortalTests/README.md).

## Documentation

- [Video](https://youtu.be/v14AGGMQdQw)
- [Architecture](./Documentation/Apex%20Claims%20Solution%20Architecture.png)
- [FDD](./Documentation/DEMO_Apex_Claims_FDD_v1.0.pdf)
