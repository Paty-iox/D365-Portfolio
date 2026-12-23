const { createWebApi, errorResponse } = require("./fakeWebApi");
const { openPage, until } = require("./portalPage");
const { claim, policy } = require("./records");

async function openClaim({ claims = [claim()], policies = [policy()], answerInstead } = {}) {
    const api = createWebApi({ new_claim: claims, new_policy: policies });
    if (answerInstead) api.answerInstead = answerInstead;
    const page = await openPage("Claim-Detail", api, `?id=${claims[0].new_claimid}`);
    await until(() => page.isShown("claim-content"));
    return Object.assign(page, { api });
}

const policyMessages = (page) => ["policy-lookup-error", "policy-not-available"].filter(page.isShown);

describe("claim detail", () => {
    test("shows the claim with its customer and policy", async () => {
        const page = await openClaim();

        expect(page.text("claim-number")).toBe("CLM-0001");
        expect(page.text("customer-name")).toBe("Alex Sample");
        expect(page.text("policy-number")).toBe("POL-000001");
        expect(page.text("coverage-limit")).toBe("$50,000.00");
        expect(policyMessages(page)).toEqual([]);
    });

    test("shows the date and time of the incident as they were entered", async () => {
        const page = await openClaim({ claims: [claim({ new_incidentdate: "2026-12-22T02:00:00Z" })] });

        expect(page.text("incident-date")).toBe("Dec 22, 2026 at 2:00 AM");
    });

    test.each([
        [100000000, "Auto"],
        [100000001, "Home"],
        [100000002, "Commercial"]
    ])("shows coverage type %i as %s", async (coverageType, label) => {
        const page = await openClaim({ policies: [policy({ new_coveragetype: coverageType })] });

        expect(page.text("coverage-type")).toBe(label);
    });

    test.each([
        ["could not be loaded", "policy-lookup-error", { answerInstead: ({ table }) => table === "new_policy" ? errorResponse("No permission") : undefined }],
        ["is not available to the customer", "policy-not-available", { policies: [] }]
    ])("says that the policy %s", async (_, message, setup) => {
        const page = await openClaim(setup);

        expect(policyMessages(page)).toEqual([message]);
        expect(page.text("claim-number")).toBe("CLM-0001");
    });

    test("shows a claim without a policy without an error", async () => {
        const page = await openClaim({ claims: [claim({ _new_policy_value: null })] });

        expect(page.text("policy-number")).toBe("-");
        expect(policyMessages(page)).toEqual([]);
    });

    test("shows the signature", async () => {
        const page = await openClaim({ claims: [claim({ new_digitalsignature: "signature" })] });

        await until(() => page.isShown("signature-section"));

        expect(page.isShown("signature-lookup-error")).toBe(false);
    });

    test("shows a claim without a signature without an error", async () => {
        const page = await openClaim();

        await until(() => page.api.requests.at(-1).column === "new_digitalsignature");
        await new Promise((resolve) => setTimeout(resolve, 20));

        expect(page.isShown("signature-section")).toBe(false);
        expect(page.isShown("signature-lookup-error")).toBe(false);
    });

    test("says that the signature could not be loaded", async () => {
        const page = await openClaim({
            answerInstead: ({ column }) => column === "new_digitalsignature" ? errorResponse("No permission") : undefined
        });

        await until(() => page.isShown("signature-lookup-error"));

        expect(page.isShown("signature-section")).toBe(false);
        expect(page.text("claim-number")).toBe("CLM-0001");
    });

    test("prints nothing to the browser console", async () => {
        const page = await openClaim({ claims: [claim({ new_digitalsignature: "signature" })] });

        await until(() => page.isShown("signature-section"));

        expect(page.console).toEqual([]);
    });
});
