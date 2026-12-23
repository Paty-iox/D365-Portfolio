# Web Resources Configuration

The web resources require the following Dataverse Environment Variables to be configured:

## Required Environment Variables

| Schema Name | Display Name | Description |
|-------------|--------------|-------------|
| `new_azuremapskey` | Azure Maps Key | Azure Maps subscription key for the map on the claim form |

## Setup Instructions

1. In your Dynamics 365 environment, go to **Settings** > **Solutions**
2. Open the Apex Claims solution
3. Navigate to **Environment Variables**
4. Create or update the following variables with your actual values:

### new_azuremapskey
- **Type**: Text
- **Value**: Your Azure Maps subscription key (from Azure Portal > Azure Maps Account > Authentication)

## Notes

- Never commit actual API keys to source control
- The browser of everyone who opens a claim receives this key. Use a separate Azure Maps account for the map, so that its key can be replaced without stopping the geocoding function. For production, use Microsoft Entra ID or a SAS token instead of a key
- Environment variables allow different values per environment (dev/test/prod)
- Keys are retrieved at runtime via the Dataverse Web API
