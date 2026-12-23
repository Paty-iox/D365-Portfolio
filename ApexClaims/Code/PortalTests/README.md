# Portal Tests

Unit tests for the pages and the settings of the claims portal in `ApexClaims/Portal`.

```bash
npm install
npm test
```

| File | What it checks |
|------|----------------|
| `tests/newClaim.test.js` | Policy check, files, submission and what a second click does after an error |
| `tests/claimsDashboard.test.js` | Names, counts and filter of the claim statuses |
| `tests/claimDetail.test.js` | What the detail page shows, and that it says when the policy or the signature cannot be loaded |
| `tests/siteSettings.test.js` | That the tracked settings allow every request of the pages, and which requests they refuse |

The pages run in jsdom against a small fake of the Web API. For `siteSettings.test.js`, `tests/trackedSettings.js` adds the site settings, table permissions and column permissions of the repository, by the rules in Microsoft Learn. So these tests show that pages and settings fit together, but not how a live site behaves. After an upload, file one claim with a photo and a document on the site.
