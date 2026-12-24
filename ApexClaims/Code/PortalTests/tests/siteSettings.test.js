const { createWebApi } = require("./fakeWebApi");
const { openNewClaim, REPLACEABLE_MINUTES } = require("./newClaimPage");
const { openPage, until } = require("./portalPage");
const { NAME, CUSTOMER_ID, OTHER_CUSTOMER_ID, claim, policy } = require("./records");
const { customerAccess } = require("./trackedSettings");

const OWN = { policy: policy(), claim: claim() };
const OTHER = {
    policy: policy({
        new_policyid: "bbbbbbbb-0000-4000-8000-000000000002",
        new_policynumber: "POL-000002",
        _new_customerid_value: OTHER_CUSTOMER_ID,
        [`_new_customerid_value${NAME}`]: "Kim Sample"
    }),
    claim: claim({
        new_claimid: "cccccccc-0000-4000-8000-000000000002",
        new_claimnumber: "CLM-0002",
        _new_customer_value: OTHER_CUSTOMER_ID,
        [`_new_customer_value${NAME}`]: "Kim Sample"
    })
};

// The portal as one signed-in customer sees it, with the records of two customers in Dataverse
function signIn({ claims = [{ ...OWN.claim }, { ...OTHER.claim }], documents = [] } = {}) {
    const api = createWebApi({
        access: customerAccess(CUSTOMER_ID),
        contact: [{ contactid: CUSTOMER_ID, fullname: "Alex Sample" }, { contactid: OTHER_CUSTOMER_ID, fullname: "Kim Sample" }],
        new_policy: [OWN.policy, OTHER.policy],
        new_claim: claims,
        new_claimdocument: documents
    });
    const request = (path, options) => api.fetch(`/_api/${path}`, { headers: { __RequestVerificationToken: "token" }, ...options });
    const read = async (path) => (await request(path)).json();
    const send = async (method, path, values) => (await request(path, { method, body: JSON.stringify(values) })).status;
    return { api, read, send };
}

const DOCUMENT = {
    new_claimdocumentid: "dddddddd-0000-4000-8000-000000000001",
    _new_claim_value: OWN.claim.new_claimid,
    new_documentname: "report.pdf",
    new_documenttype: 100000003,
    new_filesize: 1000
};

const newClaim = (values) => ({
    "new_Customer@odata.bind": `/contacts(${CUSTOMER_ID})`,
    "new_Policy@odata.bind": `/new_policies(${OWN.policy.new_policyid})`,
    new_description: "A tree fell on the parked car.",
    statuscode: 100000003,
    ...values
});

describe("the tracked settings let a customer", () => {
    test("file a claim with a signature and files", async () => {
        const { api } = signIn({ claims: [] });
        const page = await openNewClaim(api);
        await page.checkPolicy();
        await page.fillIn({ documents: ["report.pdf"] });

        expect(await page.submit()).toBe("Your claim has been submitted successfully!");

        const [saved] = api.records.new_claim;
        expect(saved).toMatchObject({ _new_customer_value: CUSTOMER_ID, _new_policy_value: OWN.policy.new_policyid, statuscode: 100000003 });
        expect(saved.new_digitalsignature).toBeDefined();
        expect(api.records.new_claimdocument).toHaveLength(2);
        for (const document of api.records.new_claimdocument) {
            expect(document._new_claim_value).toBe(saved.new_claimid);
            expect(document.new_file).toBeDefined();
        }
    });

    test("go on with a claim and a document that are saved already", async () => {
        const { api } = signIn({ claims: [] });
        const page = await openNewClaim(api);
        await page.checkPolicy();
        await page.fillIn();
        const hasLostAnswer = new Set();
        api.answerInstead = ({ method, table }, save) => {
            if (method !== "POST" || hasLostAnswer.has(table)) return undefined;
            hasLostAnswer.add(table);
            save();
            throw new TypeError("Failed to fetch");
        };

        expect(await page.submit()).toContain("Your claim may be saved already.");
        expect(await page.submit()).toContain("Your claim is saved, but the upload is not complete.");
        expect(await page.submit()).toBe("Your claim has been submitted successfully!");

        expect(api.records.new_claim).toHaveLength(1);
        expect(api.records.new_claimdocument).toHaveLength(1);
    });

    test("go on with a signature and a file that are stored already and can no longer be replaced", async () => {
        const { api } = signIn({ claims: [] });
        const page = await openNewClaim(api);
        await page.checkPolicy();
        await page.fillIn();
        api.canReplace = false;
        // The answer to every upload that is stored gets lost
        api.answerInstead = ({ method }, save) => {
            if (method !== "PATCH") return undefined;
            const answer = save();
            if (answer.ok) throw new TypeError("Failed to fetch");
            return answer;
        };

        expect(await page.submit()).toContain("Signature: The site did not answer.");
        page.passMinutes(REPLACEABLE_MINUTES);
        expect(await page.submit()).toContain("damage.jpg: The site did not answer.");
        page.passMinutes(REPLACEABLE_MINUTES);
        expect(await page.submit()).toContain("Already stored earlier, so not replaced: Signature, damage.jpg.");
    });

    test("see the own claims on the dashboard, and no others", async () => {
        const page = await openPage("Claims-Dashboard", signIn().api);
        await until(() => !page.text("claims-tbody").includes("Loading"));

        expect(page.text("claims-tbody")).toContain("CLM-0001");
        expect(page.text("stat-total")).toBe("1");
    });

    test("open a claim with its policy and signature", async () => {
        const { api } = signIn({ claims: [{ ...OWN.claim, new_digitalsignature: "signature" }] });
        const page = await openPage("Claim-Detail", api, `?id=${OWN.claim.new_claimid}`);
        await until(() => page.isShown("signature-section"));

        expect(page.text("customer-name")).toBe("Alex Sample");
        expect(page.text("policy-number")).toBe("POL-000001");
        expect(page.isShown("policy-lookup-error")).toBe(false);
    });
});

describe("the tracked settings keep a customer from", () => {
    test("reading the policy of another customer", async () => {
        const { api, read } = signIn();

        expect(await read("new_policies?$select=new_policynumber")).toEqual({ value: [{ new_policynumber: "POL-000001" }] });

        const page = await openNewClaim(api);
        await page.checkPolicy("POL-000002");
        expect(page.text("policy-error")).toBe("Policy not found");
    });

    test("reading more of a contact than the own id", async () => {
        const { read } = signIn();

        expect(await read("contacts?$select=contactid")).toEqual({ value: [{ contactid: CUSTOMER_ID }] });
        expect((await read("contacts?$select=contactid,fullname")).error.message).toBe("The Web API is off for contact.fullname");
    });

    test("reading the events of a claim", async () => {
        const { read } = signIn();
        const fetchXml = '<fetch><entity name="new_claimtimeline"><attribute name="new_eventtype" /></entity></fetch>';

        const { error } = await read(`new_claimtimelines?fetchXml=${encodeURIComponent(fetchXml)}`);

        expect(error.message).toBe("The Web API is off for new_claimtimeline");
    });

    test.each([
        ["statuscode", 100000004],
        ["new_estimatedamount", 90000],
        ["new_approvedamount", 90000]
    ])("changing %s of a claim after submitting it", async (column, value) => {
        const { api, send } = signIn();

        expect(await send("PATCH", `new_claims(${OWN.claim.new_claimid})`, { [column]: value })).toBe(403);
        expect(api.records.new_claim[0][column]).toBe(OWN.claim[column]);
    });

    test.each([
        ["for another customer", { "new_Customer@odata.bind": `/contacts(${OTHER_CUSTOMER_ID})` }],
        ["on the policy of another customer", { "new_Policy@odata.bind": `/new_policies(${OTHER.policy.new_policyid})` }],
        ["with an approved amount", { new_approvedamount: 90000 }],
        ["with a claim number of their own", { new_claimnumber: "CLM-9999" }],
        ["with ids for a flow to look up", { new_customeridtext: OTHER_CUSTOMER_ID }]
    ])("filing a claim %s", async (_, values) => {
        const { api, send } = signIn({ claims: [] });

        expect(await send("POST", "new_claims", newClaim(values))).toBe(403);
        expect(await send("POST", "new_claims", newClaim())).toBe(204);
        expect(api.records.new_claim).toHaveLength(1);
    });

    test.each([
        ["new_documentname", "invoice.pdf"],
        ["new_documenttype", 100000002],
        ["new_filesize", 1],
        ["new_Claim@odata.bind", `/new_claims(${OWN.claim.new_claimid})`]
    ])("changing %s of a document after adding it", async (column, value) => {
        const { api, send } = signIn({ documents: [{ ...DOCUMENT }] });

        expect(await send("PATCH", `new_claimdocuments(${DOCUMENT.new_claimdocumentid})`, { [column]: value })).toBe(403);
        expect(api.records.new_claimdocument).toEqual([DOCUMENT]);
    });

    test("adding a document to the claim of another customer", async () => {
        const { send } = signIn();
        const addTo = ({ new_claimid: claimId }) => send("POST", "new_claimdocuments",
            { new_documentname: "report.pdf", "new_Claim@odata.bind": `/new_claims(${claimId})` });

        expect(await addTo(OTHER.claim)).toBe(403);
        expect(await addTo(OWN.claim)).toBe(204);
    });
});
