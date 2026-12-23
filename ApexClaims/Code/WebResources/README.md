# Claim Location Map Web Resources

This folder contains web resources for displaying an Azure Maps view of the incident location on Claim records.

## Files

| File | Web resource name | Type | Description |
|------|-------------------|------|-------------|
| new_ClaimLocationMap.html | new_new_ClaimLocationMap | HTML | Azure Maps page showing incident location |
| new_ClaimFormScripts.js | new_ClaimFormScripts | JavaScript | Claim form event handlers for the map |
| scripts/new_policy_form.js | new_polic_form | JavaScript | Policy form event handlers for the policy name |

The forms in the solution refer to the web resource names above, so keep them when you upload a file. Upload the map page and the claim form script together: each needs the current version of the other.

## Deployment Steps

### Step 1: Upload Web Resources

`upload-webresources.ps1` creates or updates all three files in a development environment and publishes them. It needs PowerShell 7 and version 2.17.0 or later of the `Az.Accounts` module:

```powershell
Connect-AzAccount
./upload-webresources.ps1 -EnvironmentUrl https://yourorg.crm.dynamics.com
```

Files that the script creates are not part of DEMOSOLUTION yet. Add them there with **Add existing** → **More** → **Web resource**.

To do it by hand instead:

1. Go to [make.powerapps.com](https://make.powerapps.com)
2. Select your environment (DeveloperDEMO)
3. Navigate to **Solutions** → **DEMOSOLUTION**
4. When the web resource is already there, open it, choose the new file and click **Save**. Otherwise click **+ New** → **More** → **Web resource** and fill in the fields below. The portal puts the prefix `new_` in front of the name, so enter the name without it

If you imported the managed solution from this repository, DEMOSOLUTION cannot be edited. Use the script, or create your own unmanaged solution, add the three web resources to it with **Add existing** → **More** → **Web resource**, and update them there. The claim and policy forms in DEMOSOLUTION already have the map and the handlers, so steps 2 and 3 are only needed for another form. To change a form, add its table to your own solution too.

#### Upload HTML Web Resource
| Field | Value |
|-------|-------|
| Display name | Claim Location Map |
| Name | new_ClaimLocationMap (saved as new_new_ClaimLocationMap) |
| Type | Webpage (HTML) |
| Upload file | new_ClaimLocationMap.html |

Click **Save**.

#### Upload JavaScript Web Resources
| Field | Claim form | Policy form |
|-------|------------|-------------|
| Display name | Claim Form Scripts | Policy Form Script |
| Name | ClaimFormScripts (saved as new_ClaimFormScripts) | polic_form (saved as new_polic_form) |
| Type | JavaScript (JS) | JavaScript (JS) |
| Upload file | new_ClaimFormScripts.js | scripts/new_policy_form.js |

Click **Save** for each, then **Publish all customizations**.

### Step 2: Add Map to Claim Form

1. In DEMOSOLUTION, navigate to **Tables** → **Claim** → **Forms**
2. Open the **Main** form (Information form)
3. Click **+ Component** in the left panel

#### Add a New Section for the Map
1. Add a new **1-column section**
2. Label: "Location Map"
3. Position it where you want the map (e.g., below incident location fields)

#### Add the HTML Web Resource
1. With the section selected, click **+ Component**
2. Select **HTML web resource (iframe)** (under "More components" if not visible)
3. Select **new_new_ClaimLocationMap**
4. Configure:
   | Setting | Value |
   |---------|-------|
   | Name | WebResource_ClaimLocationMap |
   | Label | (uncheck "Show label") |
   | Row span | 10 |
   | Restrict cross-frame scripting | Unchecked |

5. Click **Done**

### Step 3: Configure Form Events

1. In the form designer, click **Form properties** (or Settings gear icon)
2. Go to the **Events** tab

#### Add Form Library
1. Under **Form libraries**, click **+ Add library**
2. Search for and select **new_ClaimFormScripts**

#### Add OnLoad Event
1. Under **Event Handlers**, select **On Load** event
2. Click **+ Event Handler**
3. Configure:
   | Field | Value |
   |-------|-------|
   | Library | new_ClaimFormScripts |
   | Function | ApexInsurance.ClaimForm.onLoad |
   | Pass execution context | Checked |

#### Add OnChange Events for Coordinates
1. Select the **new_incidentlatitude** field in the form
2. In the properties panel, go to **Events**
3. Add **On Change** event:
   | Field | Value |
   |-------|-------|
   | Library | new_ClaimFormScripts |
   | Function | ApexInsurance.ClaimForm.onCoordinatesChange |
   | Pass execution context | Checked |

4. Repeat for **new_incidentlongitude** field

#### Policy Form
On the **Main** form of the **Policy** table, add the library **new_polic_form** and an **On Load** handler:

| Field | Value |
|-------|-------|
| Library | new_polic_form |
| Function | InsureClaimPro.Policy.onLoad |
| Pass execution context | Checked |

The script registers its own On Change handlers.

### Step 4: Save and Publish

1. Click **Save**
2. Click **Publish**

## Testing

1. Open the Model-Driven App
2. Navigate to **Claims**
3. Open an existing claim that has coordinates
4. Verify the map displays with a red pin at the location
5. Create a new claim with an incident location
6. Save the record
7. Refresh the record after about a minute and verify that the plugin has filled in the coordinates and the map shows them

The scripts and the map page also have unit tests, which run against a fake form in Node:

```bash
npm install
npm run lint
npm run typecheck
npm test
```

## Configuration

### Azure Maps Key
The key is not stored in the HTML file. The map page reads it at runtime from the Dataverse environment variable `new_azuremapskey` as the signed-in user. It uses the current value, or the default value when no current value is set.

To set or change the key, update the environment variable value in the solution. See [config.example.md](./config.example.md).

### Web Resource Control Name
The JavaScript expects the web resource control to be named `WebResource_ClaimLocationMap`. If you use a different name:

1. Open `new_ClaimFormScripts.js`
2. Update the constant: `var WEB_RESOURCE_NAME = "YourControlName"`
3. Re-upload the web resource

## Troubleshooting

### The form says "The map could not be shown"
- The form script did not reach the map page. Refresh the page
- If it happens every time and the map stays on "Loading Map", uncheck "Restrict cross-frame scripting" on the web resource. With it, the form script cannot reach the page and the page's own script does not run

### Map stays on "Loading Map"
- Upload the map page and the claim form script again, together, and publish both
- Ensure web resource control name matches: `WebResource_ClaimLocationMap`
- Verify the OnLoad event is configured with "Pass execution context" checked
- Uncheck "Restrict cross-frame scripting" on the web resource

### Map shows "Not On The Map Yet"
- The claim has an address but no coordinates. The plugin adds them after the save, usually within a minute, so refresh the record
- If they stay empty, the address was not found, `new_geocodeapiurl` or `new_geocodeapikey` has no value, or the plugin failed: check the address, the two variables and the claim's system jobs. Afterwards, change the incident location and save, because correcting a variable or the function does not start the lookup again
- If the claim already has coordinates, check that the latitude and longitude columns are on the form

### Map shows "Map Not Set Up"
- Set a value for the environment variable `new_azuremapskey`
- Verify the user can read environment variable definitions and values

### Map shows "Map Not Available"
- Check browser console (F12) for errors
- Verify Azure Maps key is valid
- Verify the user can read environment variable definitions and values

### Map shows "No Location Set"
- The claim has neither an address nor coordinates. Enter the incident location, save, and refresh the record after about a minute
- If it has them, check that the columns for the incident location, latitude and longitude are on the form. Hidden columns work too
- If they are on the form, upload the map page and the claim form script again, together, and publish both

### The pin shows an old address, or a new address at the old position
- After a change of address, the old coordinates stay on the form until the plugin has replaced them and the record is refreshed. Until then, the pin keeps the old address
- A claim that is opened, or saved a second time, while the plugin is still working can show the new address at the old position
- Open the claim again after about a minute. A refresh is not enough when the new address has the same coordinates. If the pin is still wrong, check the claim's system jobs, the geocoding variables, and the pre-image of the geocoder's Update step

### Map not updating when coordinates change
- Verify OnChange events are configured for both lat and lon fields
- Ensure "Pass execution context" is checked
- Check browser console for JavaScript errors

### Cross-origin errors
- Ensure "Restrict cross-frame scripting" is unchecked on the web resource
- The HTML file is designed to work within Dynamics 365 forms

## Files Structure

```
Code/WebResources/
├── new_ClaimLocationMap.html    # Azure Maps page
├── new_ClaimFormScripts.js      # Claim form script
├── scripts/
│   └── new_policy_form.js       # Policy form script
├── tests/                       # Unit tests (Jest)
├── package.json                 # Lint, type check and test commands
├── upload-webresources.ps1      # Upload helper
├── config.example.md            # Environment variable setup
└── README.md                    # This file
```
