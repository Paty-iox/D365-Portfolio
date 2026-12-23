# Production Swap Guide

This document outlines the demo/static data used in this portfolio and provides guidance for replacing it with production implementations.

## Overview

Several components use static demo data for portfolio demonstration purposes. Each section below identifies the demo code and provides production implementation guidance.

---

## FeedbackDemo Functions

### FetchFeedbackStats

**Location:** `FeedbackDemo/Code/Functions/func-feedback-demo2/FetchFeedbackStats/index.js`

**Demo Behavior:** Returns hardcoded statistics (47 total feedback, sentiment breakdown, etc.)

**Production Swap:**
```javascript
// Replace static stats object with Dataverse Web API query:
const response = await fetch(
    `${process.env.DATAVERSE_URL}/api/data/v9.2/new_customerfeedbacks?$apply=` +
    `groupby((new_sentimentcategory),aggregate($count as count))`,
    {
        headers: {
            'Authorization': `Bearer ${accessToken}`,
            'OData-MaxVersion': '4.0',
            'OData-Version': '4.0'
        }
    }
);
const stats = await response.json();
```

**Required Configuration:**
- `DATAVERSE_URL` - Environment URL (e.g., `https://org.crm.dynamics.com`)
- OAuth token acquisition via MSAL or managed identity

---

### AnalyzeTrends

**Location:** `FeedbackDemo/Code/Functions/func-feedback-demo2/AnalyzeTrends/index.js`

**Demo Behavior:** Uses static `previousPeriod` baseline for comparison

**Production Swap:**
```javascript
// Query previous period from Dataverse:
const previousStart = new Date(currentStats.dateRange.start);
previousStart.setDate(previousStart.getDate() - 7);
const previousEnd = new Date(currentStats.dateRange.start);

const previousPeriod = await fetchStatsForPeriod(previousStart, previousEnd);
```

---

## ApexClaims Plugins

### Retry & Resilience Pattern

Both `ClaimGeocoder` and `ClaimWeather` call their function through `Shared/FunctionClient.cs`. It makes one attempt of at most 15 seconds and leaves repeating it to Dataverse:

```csharp
throw new InvalidPluginExecutionException(OperationStatus.Retry, errorCode, message);
```

The asynchronous service then runs the job again. After four failed attempts, the job ends as failed.

**Transient errors that trigger retry:**
- No complete answer within 15 seconds
- Connection, name resolution and certificate errors
- HTTP 408, 429 and 5xx status codes

**Errors that fail the job at once:**
- Any other HTTP error, such as 401 for a wrong key
- An answer that is not the expected JSON
- A function URL that does not start with `https://`

---

## Idempotency Patterns

### ClaimGeocoder
- Runs only when the location is part of the save
- Clears the coordinates of the old location if the location was emptied, the new one has no match or the lookup fails. The pre-image tells which coordinates are old. Without it they are only cleared if the location was emptied
- Keeps coordinates that came with the save or later. If only one of the two is new, a match replaces both, and without a match both stay
- Reads the claim again before writing: writes a match only if it differs and the claim still has the location that was looked up
- Writes only if nobody has saved the claim since then, and otherwise reads and decides again
- Clears nothing if the location was replaced again during the job, because the job of that save looks the new one up
- Runs again before it clears old coordinates, if a location was entered after the job had found none

### ClaimWeather
- Validates coordinates exist before API call
- Skips future dates (no forecast data available)
- Clears the old weather after a change of place or day if the claim now has no usable place or date, or the lookup finds nothing or fails. The pre-image tells which weather is old, and without it nothing is cleared, as on a claim that had no coordinates or no incident date before
- Keeps weather that came with the save or later
- Reads the claim again before writing: writes a result only if it differs and the claim still has the place and day that were looked up
- Writes only if nobody has saved the claim since then, and otherwise reads and decides again
- Clears nothing if the place or day was replaced again during the job, because the job of that save looks the new ones up
- Runs again before it clears old weather, if place and date were completed after the job had found them incomplete

---

## ContosoDemo OData API

### Compliance Registry

**Location:** `ContosoDemo/Code/ContosoErpODataApi/Services/ComplianceDataService.cs`

**Demo Behavior:** Returns a fixed list of 14 registry records (SAM.gov status, debarment, OSHA violations)

**Production Swap:** Read the records from the real sources in `IComplianceDataService`. Keep the column names, because the virtual table is mapped to them.

---

## Environment Variable Configuration

The components read their URLs and keys from Dataverse Environment Variables:

| Component | Variable | Purpose |
|-----------|----------|---------|
| ClaimGeocoder | `new_geocodeapiurl` | Azure Function URL |
| ClaimGeocoder | `new_geocodeapikey` | Function key |
| ClaimWeather | `new_weatherapiurl` | Azure Function URL |
| ClaimWeather | `new_weatherapikey` | Function key |
| Claim intake flow | `new_FraudDetectionApiUrl` | Azure Function URL |
| Claim intake flow | `new_frauddetectionapikey` | Function key |
| Web Resources | `new_azuremapskey` | Azure Maps key |

**Production Setup:**
1. Create Environment Variable Definitions in Dataverse solution
2. Set Environment Variable Values per environment (dev/test/prod)
3. Never hardcode secrets in code
4. Everyone who can read environment variables can read these keys, because they are stored as plain text. Replace the function keys with a managed identity, which Dataverse plugins support

---

## Azure Functions Local Development

1. Copy `local.settings.json.sample` to `local.settings.json`
2. Add your actual API keys
3. `local.settings.json` is in `.gitignore` - never committed

```json
{
  "Values": {
    "AZURE_MAPS_KEY": "<your-key-here>"
  }
}
```

---

## Checklist for Production Deployment

- [ ] Replace FetchFeedbackStats demo data with Dataverse queries
- [ ] Replace AnalyzeTrends baseline with historical query
- [ ] Configure all Environment Variables in target environment
- [ ] Verify retry logic handles expected failure scenarios
- [ ] Test idempotency by re-running plugins on same records
- [ ] Remove or update demo-specific comments
- [ ] Run integration tests against production-like environment
