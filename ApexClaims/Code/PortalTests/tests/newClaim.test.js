const { createWebApi, dataverseError, errorResponse } = require("./fakeWebApi");
const { openNewClaim, REPLACEABLE_MINUTES } = require("./newClaimPage");
const { until } = require("./portalPage");
const { NAME, CUSTOMER_ID, claim, policy } = require("./records");

const HOME_POLICY = policy({
    new_policyid: "bbbbbbbb-0000-4000-8000-000000000002",
    new_policynumber: "POL-000002",
    new_coveragetype: 100000001
});

async function openPage(policies = [policy(), HOME_POLICY]) {
    const api = createWebApi({ new_policy: policies });
    return { api, page: await openNewClaim(api) };
}

async function openFilledIn(files) {
    const { api, page } = await openPage();
    await page.checkPolicy();
    await page.fillIn(files);
    return { api, page };
}

const SUBMITTED = "Your claim has been submitted successfully!";
const FINGER = ["touchstart", "touchmove", "touchend"];

const uploads = (api, column) => api.requests
    .filter((request) => request.method === "PATCH" && request.column === column)
    .map((request) => request.headers["x-ms-file-name"]);

const savedTypes = (api) => api.records.new_claimdocument
    .map((document) => [document.new_documentname, document.new_documenttype]);

const isNew = (table) => (request) => request.method === "POST" && request.table === table;

const loseAnswer = () => { throw new TypeError("Failed to fetch"); };

// Answers the next request of a kind in another way. "save" does what the request asks for.
function answerOnce(api, isMeant, answerInstead) {
    api.answerInstead = (request, save) => {
        if (!isMeant(request)) return undefined;
        api.answerInstead = () => undefined;
        return answerInstead(save);
    };
}

describe("policy check", () => {
    test.each([
        [2, "Expired", "This policy has expired."],
        [100000001, "Pending", "This policy is not active yet."],
        [100000002, "Cancelled", "This policy is cancelled."]
    ])("shows status %i as %s with a warning", async (statuscode, label, reason) => {
        const { page } = await openPage([policy({ statuscode })]);

        await page.checkPolicy();

        expect(page.text("policy-card-status")).toBe(label);
        expect(page.isShown("policy-warning")).toBe(true);
        expect(page.text("policy-warning")).toBe(`⚠ ${reason} Claims submitted may not be covered.`);
    });

    test("shows an active policy without a warning", async () => {
        const { page } = await openPage([policy({ statuscode: 1 })]);

        await page.checkPolicy();

        expect(page.text("policy-card-status")).toBe("Active");
        expect(page.isShown("policy-warning")).toBe(false);
    });

    test("blocks Next from the first key until the answer is there", async () => {
        const { page } = await openPage();
        const next = page.element("btn-next");

        page.enter("policy-number", "POL-000001");
        expect(next.disabled).toBe(true);
        page.endTimers();
        expect(next.disabled).toBe(true);

        await until(() => page.isShown("policy-card"));
        next.click();
        expect(page.currentStep()).toBe(2);
    });

    test.each([
        ["answer", undefined],
        ["error", () => errorResponse("Too many requests", 429)]
    ])("ignores a late %s for a number that is no longer in the box", async (_, lateAnswer) => {
        const { api, page } = await openPage();
        const isFirst = (request) => request.url.includes("POL-000001");
        let release;
        api.waitFor = (request) => isFirst(request) ? new Promise((resolve) => { release = resolve; }) : undefined;
        if (lateAnswer) api.answerInstead = (request) => isFirst(request) ? lateAnswer() : undefined;

        page.enter("policy-number", "POL-000001");
        page.endTimers();
        await page.checkPolicy("POL-000002");
        release();
        await new Promise((resolve) => setTimeout(resolve, 20));

        expect(page.text("policy-error")).toBe("");
        expect(page.text("policy-coverage-type")).toBe("Home");
        await page.fillIn();
        expect(page.text("review-policy")).toContain("POL-000002");
    });

    test("keeps no policy when the check of the next number fails", async () => {
        const { api, page } = await openPage();
        await page.checkPolicy("POL-000001");
        api.answerInstead = () => errorResponse("Something went wrong", 500);

        await page.checkPolicy("POL-000002");

        expect(page.isShown("policy-card")).toBe(false);
        page.click("btn-next");
        expect(page.currentStep()).toBe(1);
    });

    test("takes a quote as part of the number", async () => {
        const { page } = await openPage([policy({ new_policynumber: "POL-O'1" })]);

        await page.checkPolicy("POL-O'1");

        expect(page.isShown("policy-card")).toBe(true);
    });
});

describe("review", () => {
    test("shows the day and time of the incident as they were entered", async () => {
        const { page } = await openFilledIn();

        expect(page.text("review-incident")).toContain("Dec 22, 2026 at 02:00");
    });

    test("shows a number and a name with special characters as they are", async () => {
        const { page } = await openPage([policy({ new_policynumber: "POL<b>1", [`_new_customerid_value${NAME}`]: "Sample <Sons> & Co" })]);
        await page.checkPolicy("POL<b>1");
        await page.fillIn();

        expect(page.text("review-policy")).toContain("POL<b>1");
        expect(page.text("review-policy")).toContain("Sample <Sons> & Co");
    });
});

describe("files", () => {
    test.each([["photo"], ["doc"]])("names each %s after the tenth", async (kind) => {
        const { page } = await openPage();
        const names = Array.from({ length: 12 }, (_, index) => `file${index + 1}.jpg`);

        await page.addFiles(kind, names);

        expect(page.element(`${kind}-preview`).children).toHaveLength(10);
        expect(page.text(`${kind}-error`)).toBe("You can upload up to 10 files. Not added: file11.jpg, file12.jpg.");
        expect(page.element(`${kind}-error`).classList).toContain("show");
    });

    test("names a file that is too large and takes the others", async () => {
        const { page } = await openPage();
        const film = new page.window.File(["film"], "film.gif", { type: "image/gif" });
        Object.defineProperty(film, "size", { value: 25 * 1024 * 1024 + 1 });

        await page.addFiles("photo", [film, "damage.jpg"]);

        expect(page.element("photo-preview").children).toHaveLength(1);
        expect(page.text("photo-error")).toBe("Files can have up to 25MB. Not added: film.gif.");
    });

    test("saves a document as Other when the customer chooses no type", async () => {
        const { api, page } = await openFilledIn({ documents: ["letter.pdf"] });

        await page.submit();

        expect(savedTypes(api)).toEqual([["damage.jpg", 100000000], ["letter.pdf", 100000004]]);
    });

    test("saves each document with the type that the customer chose", async () => {
        const { api, page } = await openFilledIn({ documents: ["report.pdf", "receipt.pdf", "passport.pdf"] });
        const [report, receipt, passport] = page.typeSelects();
        page.chooseType(report, "Police Report");
        page.chooseType(receipt, "Receipt");
        page.chooseType(passport, "ID Document");

        await page.submit();

        expect(savedTypes(api).slice(1)).toEqual([["report.pdf", 100000003], ["receipt.pdf", 100000002], ["passport.pdf", 100000001]]);
    });
});

describe("submission", () => {
    test("saves the claim with its customer, its policy and the time as entered", async () => {
        const { api, page } = await openFilledIn();

        expect(await page.submit()).toBe(SUBMITTED);

        expect(page.hasLeft).toBe(true);
        expect(page.console).toEqual([]);
        expect(api.sent("POST", "new_claim")[0].values).toEqual({
            "new_Customer@odata.bind": `/contacts(${CUSTOMER_ID})`,
            "new_Policy@odata.bind": `/new_policies(${policy().new_policyid})`,
            new_claimtype: 100000000,
            new_description: "A tree fell on the parked car during the storm last night.",
            new_estimatedamount: 1500,
            new_incidentdate: "2026-12-22T02:00:00Z",
            new_incidentlocation: "1 Main St, New York",
            statuscode: 100000003
        });
        const [{ new_claimid: claimId }] = api.records.new_claim;
        expect(api.sent("POST", "new_claimdocument")[0].values["new_Claim@odata.bind"]).toBe(`/new_claims(${claimId})`);
    });

    test("saves the texts without the spaces around them", async () => {
        const { api, page } = await openFilledIn();
        page.enter("incident-location", " 1 Main St, New York ");
        page.enter("description", `${claim().new_description}\n`);

        await page.submit();

        expect(api.records.new_claim[0]).toMatchObject({
            new_incidentlocation: "1 Main St, New York",
            new_description: claim().new_description
        });
    });

    test("sends everything once after a double click", async () => {
        const { api, page } = await openFilledIn();

        page.click("btn-submit");
        expect(await page.submit()).toBe(SUBMITTED);

        expect(api.records.new_claim).toHaveLength(1);
        expect(api.records.new_claimdocument).toHaveLength(1);
    });

    test.each([["entityid"], ["OData-EntityId"]])("finds the new claim by the header %s", async (header) => {
        const { api, page } = await openFilledIn();
        api.idHeaders = [header];

        await page.submit();

        expect(uploads(api, "new_digitalsignature")).toEqual(["signature.png"]);
        expect(uploads(api, "new_file")).toEqual(["damage.jpg"]);
    });

    test.each([
        ["goes back", (page) => page.click("btn-previous")],
        ["clears the signature", (page) => page.click("clear-signature")],
        ["signs with a mouse", (page) => page.sign()],
        ["signs with a finger", (page) => page.sign(FINGER)]
    ])("sends what was on the page when the customer %s in the meantime", async (_, act) => {
        const { api, page } = await openFilledIn();
        let release;
        api.waitFor = () => new Promise((resolve) => { release = resolve; });
        const submission = page.submit();
        await until(() => release);

        act(page);

        api.waitFor = () => undefined;
        release();
        expect(await submission).toBe(SUBMITTED);
        expect(page.currentStep()).toBe(5);
        // One line, as signed before the submission
        expect(api.records.new_claim[0].new_digitalsignature.size).toBe(1);
    });

    describe.each([
        ["the claim", "new_claims", "Error submitting claim: "],
        ["the signature", "new_digitalsignature", "Signature: "],
        ["a document", "new_claimdocuments", "damage.jpg: "]
    ])("an error for %s", (_, path, start) => {
        async function submitWith(answer) {
            const { api, page } = await openFilledIn();
            api.answerInstead = ({ url }) => url.endsWith(path) ? answer() : undefined;
            return page.submit();
        }

        test("is shown with its message, not its JSON", async () => {
            const message = await submitWith(() => errorResponse("You do not have permission."));

            expect(message).toContain(`${start}You do not have permission.`);
            expect(message).not.toContain("{");
        });

        test("is explained when it comes from Dataverse, because its message says nothing", async () => {
            const message = await submitWith(dataverseError);

            expect(message).toContain(`${start}The claims system could not process this. If it keeps happening, contact your claims adjuster.`);
            expect(message).not.toContain("Common Data Service");
        });
    });

    test.each([
        ["an error page", 403],
        ["a page instead of data", 200]
    ])("does not show %s to the customer", async (_, status) => {
        const { api, page } = await openFilledIn();
        api.answerInstead = () => new Response("<html><body>Please sign in</body></html>", { status });

        expect(await page.submit()).toBe("Error submitting claim: The site answered with an error.");
        expect(page.element("btn-submit").disabled).toBe(false);
    });
});

describe("a second click after an error", () => {
    // The site has saved the record, but the page does not get to know its id
    const UNCLEAR_ANSWERS = [
        ["gets lost", loseAnswer, "The site did not answer."],
        ["is an error page", () => new Response("<html><body>Bad Gateway</body></html>", { status: 502 }), "The site answered with an error."],
        ["is an unexpected error", () => errorResponse("An unexpected error occurred.", 500), "An unexpected error occurred."],
        ["has no id", () => new Response(null, { status: 204 }), "The site did not return the ID of the new record."]
    ];

    test("goes on with the same claim after a failed upload", async () => {
        const { api, page } = await openFilledIn({ photos: ["one.jpg", "two.jpg"], documents: ["report.pdf"] });
        answerOnce(api, ({ column, headers }) => column === "new_file" && headers["x-ms-file-name"] === "two.jpg",
            () => errorResponse("The file store is not available.", 500));

        const firstMessage = await page.submit();
        const hadLeft = page.hasLeft;
        const secondMessage = await page.submit();

        expect(api.records.new_claim).toHaveLength(1);
        expect(api.records.new_claimdocument.map((document) => document.new_documentname)).toEqual(["one.jpg", "two.jpg", "report.pdf"]);
        expect(uploads(api, "new_digitalsignature")).toHaveLength(1);
        expect(uploads(api, "new_file")).toEqual(["one.jpg", "two.jpg", "two.jpg", "report.pdf"]);
        expect(firstMessage).toContain("Your claim is saved");
        expect(firstMessage).toContain("two.jpg: The file store is not available.");
        expect(hadLeft).toBe(false);
        expect(secondMessage).toBe(SUBMITTED);
    });

    test.each([
        ["the signature", "new_digitalsignature", "Signature: The site did not answer."],
        ["a file", "new_file", "damage.jpg: The site did not answer."]
    ])("sends %s again when the site did not answer", async (_, column, reason) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, (request) => request.column === column, loseAnswer);

        expect(await page.submit()).toContain(reason);
        expect(await page.submit()).toBe(SUBMITTED);

        expect(uploads(api, column)).toHaveLength(2);
    });

    test.each([
        ["a mouse", undefined],
        ["a finger", FINGER]
    ])("sends the signature again after the customer has signed again with %s", async (_, events) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, ({ column }) => column === "new_file", () => errorResponse("The file store is not available.", 500));
        await page.submit();

        page.sign(events);
        await page.submit();

        expect(uploads(api, "new_digitalsignature")).toHaveLength(2);
        expect(api.records.new_claim[0].new_digitalsignature.size).toBe(2);
    });

    test("lets the customer change only what is not saved yet", async () => {
        const { api, page } = await openFilledIn({ documents: ["report.pdf", "receipt.pdf"] });
        const removeButton = (kind) => page.element(`${kind}-preview`).querySelector("button");
        const [report, receipt] = page.typeSelects();
        answerOnce(api, ({ column, headers }) => column === "new_file" && headers["x-ms-file-name"] === "report.pdf",
            () => errorResponse("This type of file is not allowed."));

        await page.submit();

        for (const id of ["policy-number", "incident-location", "description"]) {
            expect(page.element(id).disabled).toBe(true);
        }
        expect(removeButton("photo")).toBeNull();
        expect(report.disabled).toBe(true);
        expect(receipt.disabled).toBe(false);

        removeButton("doc").click();
        page.chooseType(receipt, "Receipt");

        expect(await page.submit()).toBe(SUBMITTED);
        expect(uploads(api, "new_file")).toEqual(["damage.jpg", "report.pdf", "receipt.pdf"]);
        expect(savedTypes(api).at(-1)).toEqual(["receipt.pdf", 100000002]);
    });

    test.each([
        ["photo", "damage.jpg"],
        ["doc", "report.pdf"]
    ])("goes on with the record of a %s that is removed and added again", async (kind, name) => {
        const { api, page } = await openFilledIn({ documents: ["report.pdf"] });
        page.chooseType(page.typeSelects()[0], "Police Report");
        answerOnce(api, ({ column, headers }) => column === "new_file" && headers["x-ms-file-name"] === name,
            () => errorResponse("The file store is not available.", 500));
        await page.submit();

        page.element(`${kind}-preview`).querySelector("button").click();
        // The file can have changed in the meantime
        await page.addFiles(kind, [new page.window.File([name.toUpperCase()], name)]);

        expect(await page.submit()).toBe(SUBMITTED);
        expect(savedTypes(api)).toEqual([["damage.jpg", 100000000], ["report.pdf", 100000003]]);
        const saved = api.records.new_claimdocument.find((document) => document.new_documentname === name);
        expect(await page.read(saved.new_file)).toBe(name.toUpperCase());
    });

    test("goes on with the record of a removed file only once", async () => {
        const { api, page } = await openFilledIn();
        answerOnce(api, ({ column }) => column === "new_file", () => errorResponse("The file store is not available.", 500));
        await page.submit();

        page.element("photo-preview").querySelector("button").click();
        await page.addFiles("photo", ["damage.jpg", "damage.jpg"]);

        expect(await page.submit()).toBe(SUBMITTED);
        expect(api.records.new_claimdocument.map((document) => document.new_file !== undefined)).toEqual([true, true]);
    });

    test("does not take the record of a removed file for another file with the same name", async () => {
        const { api, page } = await openFilledIn({ photos: ["image.jpg", "image.jpg"] });
        answerOnce(api, ({ column }) => column === "new_file", () => errorResponse("The file store is not available.", 500));
        await page.submit();

        page.element("photo-preview").querySelector("button").click();
        answerOnce(api, isNew("new_claimdocument"), (save) => { save(); return loseAnswer(); });
        await page.submit();

        expect(await page.submit()).toBe(SUBMITTED);
        expect(api.records.new_claimdocument.map((document) => document.new_file !== undefined)).toEqual([false, true]);
    });

    test("saves a removed photo that is added as a document with the type of a document", async () => {
        const { api, page } = await openFilledIn();
        answerOnce(api, ({ column }) => column === "new_file", () => errorResponse("The file store is not available.", 500));
        await page.submit();

        page.element("photo-preview").querySelector("button").click();
        await page.addFiles("doc", ["damage.jpg"]);

        expect(await page.submit()).toBe(SUBMITTED);
        expect(savedTypes(api)).toEqual([["damage.jpg", 100000000], ["damage.jpg", 100000004]]);
    });

    test("keeps the type of a document that is removed and added again", async () => {
        const { api, page } = await openFilledIn({ documents: ["report.pdf"] });
        page.chooseType(page.typeSelects()[0], "Police Report");
        answerOnce(api, ({ column, headers }) => column === "new_file" && headers["x-ms-file-name"] === "report.pdf",
            () => errorResponse("The file store is not available.", 500));
        await page.submit();

        page.element("doc-preview").querySelector("button").click();
        await page.addFiles("doc", ["report.pdf"]);

        expect(page.typeSelects()[0]).toMatchObject({ value: "100000003", disabled: true });
    });

    test.each([
        ["another name", "garage.jpg", "damage.jpg"],
        ["another size", "damage.jpg", "smaller"]
    ])("saves a new document for a file with %s than the removed one", async (_, name, content) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, ({ column }) => column === "new_file", () => errorResponse("This file is not allowed."));
        await page.submit();

        page.element("photo-preview").querySelector("button").click();
        await page.addFiles("photo", [new page.window.File([content], name, { type: "image/jpeg" })]);
        await page.submit();

        expect(api.records.new_claimdocument.map((document) => [document.new_documentname, document.new_filesize]))
            .toEqual([["damage.jpg", "damage.jpg".length], [name, content.length]]);
    });

    test.each(UNCLEAR_ANSWERS)("goes on with the saved claim when its answer %s", async (_, answer, reason) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, isNew("new_claim"), (save) => { save(); return answer(); });

        expect(await page.submit()).toBe(
            `Your claim may be saved already.\n\n${reason}\n\nClick Submit Claim to go on. A claim that is saved is not sent a second time. ` +
            "If this message keeps coming back, check your claims dashboard before you start again.");
        expect(await page.submit()).toBe(SUBMITTED);

        expect(api.records.new_claim).toHaveLength(1);
        const [{ new_claimid: claimId, new_digitalsignature: signature }] = api.records.new_claim;
        expect(signature).toBeDefined();
        expect(api.records.new_claimdocument.map((document) => document._new_claim_value)).toEqual([claimId]);
    });

    test.each(UNCLEAR_ANSWERS)("goes on with the saved document when its answer %s", async (_, answer, reason) => {
        // Photos from a phone can all have the same name
        const { api, page } = await openFilledIn({ photos: ["image.jpg", "image.jpg"], documents: ["report.pdf"] });
        const isSecond = (request) => isNew("new_claimdocument")(request) && api.records.new_claimdocument.length === 1;
        answerOnce(api, isSecond, (save) => { save(); return answer(); });

        expect(await page.submit()).toContain(`image.jpg: ${reason}`);
        expect(await page.submit()).toBe(SUBMITTED);

        expect(api.records.new_claimdocument.map((document) => [document.new_documentname, document.new_file !== undefined]))
            .toEqual([["image.jpg", true], ["image.jpg", true], ["report.pdf", true]]);
    });

    test.each([
        ["claim", "new_claim"],
        ["document", "new_claimdocument"]
    ])("does not send a %s twice when it is saved only after the second click", async (_, table) => {
        const { api, page } = await openFilledIn();
        let finishSaving;
        answerOnce(api, isNew(table), (save) => { finishSaving = save; return loseAnswer(); });
        await page.submit();

        const message = await page.submit();
        finishSaving();

        expect(message).toContain("The site may still be saving it. Please try again in a few minutes.");
        expect(await page.submit()).toBe(SUBMITTED);
        expect(api.records[table]).toHaveLength(1);
    });

    test.each([
        ["claim", "new_claim"],
        ["document", "new_claimdocument"]
    ])("sends a %s again that did not reach the site, but not before 6 minutes", async (_, table) => {
        const { api, page } = await openFilledIn();
        // The time counts from the end of the first request, which can take minutes itself
        answerOnce(api, isNew(table), () => { page.passMinutes(5); return loseAnswer(); });
        await page.submit();

        page.passMinutes(5);
        await page.submit();
        expect(api.sent("POST", table)).toHaveLength(1);

        page.passMinutes(1);
        expect(await page.submit()).toBe(SUBMITTED);
        expect(api.records[table]).toHaveLength(1);
    });

    test.each([
        ["for another policy", { _new_policy_value: HOME_POLICY.new_policyid }],
        ["from another time", { new_incidentdate: "2026-12-22T03:00:00Z" }],
        ["with another description", { new_description: "A tree fell on the garage." }]
    ])("does not take a claim %s for the one that was sent", async (_, difference) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, isNew("new_claim"), loseAnswer);
        await page.submit();
        api.records.new_claim.push(claim(difference));

        page.passMinutes(6);
        await page.submit();

        expect(api.records.new_claim.map((record) => record.new_digitalsignature !== undefined)).toEqual([false, true]);
    });

    test.each([
        ["is lost", loseAnswer],
        ["is saved without an answer", (save) => { save(); return loseAnswer(); }]
    ])("leaves older claims with the same values alone when the new one %s", async (_, answer) => {
        const { api, page } = await openFilledIn();
        api.records.new_claim.push(claim(), claim({ new_claimid: "cccccccc-0000-4000-8000-000000000002" }));
        answerOnce(api, isNew("new_claim"), answer);
        await page.submit();

        page.passMinutes(6);
        expect(await page.submit()).toBe(SUBMITTED);

        expect(api.records.new_claim.map((record) => record.new_digitalsignature !== undefined)).toEqual([false, false, true]);
    });

    test.each([
        ["with another name", { new_documentname: "garage.jpg" }],
        ["of another type", { new_documenttype: 100000004 }],
        ["of another size", { new_filesize: 1 }],
        ["of another claim", { _new_claim_value: claim().new_claimid }]
    ])("does not take a document %s for the one that was sent", async (_, difference) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, isNew("new_claimdocument"), loseAnswer);
        await page.submit();
        api.records.new_claimdocument.push({
            new_claimdocumentid: "dddddddd-0000-4000-8000-000000000001",
            _new_claim_value: api.records.new_claim[0].new_claimid,
            new_documentname: "damage.jpg",
            new_documenttype: 100000000,
            new_filesize: "damage.jpg".length,
            ...difference
        });

        page.passMinutes(6);
        await page.submit();

        expect(api.records.new_claimdocument.map((document) => document.new_file !== undefined)).toEqual([false, true]);
    });

    test.each([
        ["does not answer", loseAnswer, "The site did not answer."],
        ["refuses the question", () => errorResponse("You do not have permission."), "You do not have permission."]
    ])("sends nothing while it is unclear what is saved, because the site %s", async (_, answer, reason) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, isNew("new_claim"), (save) => { save(); return loseAnswer(); });
        await page.submit();
        api.answerInstead = answer;

        page.passMinutes(6);
        const message = await page.submit();

        expect(message).toContain("Your claim may be saved already.");
        expect(message).toContain(reason);
        expect(api.sent("POST", "new_claim")).toHaveLength(1);
    });

    test.each([
        ["the claim", ({ table }) => table === "new_claim", (page) => page.element("description")],
        ["the type of a document", ({ values }) => values.new_documentname === "report.pdf", (page) => page.typeSelects()[0]]
    ])("keeps %s as it was sent until the site refuses it", async (_, isMeant, getField) => {
        const { api, page } = await openFilledIn({ documents: ["report.pdf"] });
        const isSent = (request) => request.method === "POST" && isMeant(request);

        answerOnce(api, isSent, loseAnswer);
        await page.submit();
        expect(getField(page).disabled).toBe(true);

        answerOnce(api, isSent, () => errorResponse("Something is missing.", 400));
        page.passMinutes(6);
        await page.submit();
        expect(getField(page).disabled).toBe(false);
    });
});

describe("a second click after a lost answer to an upload", () => {
    const UPLOADS = [["signature", "signature.png", "Signature"], ["file", "damage.jpg", "damage.jpg"]];
    // The page counts from the answer to the request for the record. The record can be up to 6 minutes older.
    const RETRY_MINUTES = REPLACEABLE_MINUTES - 6;
    const isUpload = (fileName) => ({ headers }) => headers["x-ms-file-name"] === fileName;
    const saveWithoutAnswer = (save) => { save(); return loseAnswer(); };
    const fileStoreError = () => errorResponse("The file store is not available.", 500);
    const keeping = (name) => `${SUBMITTED}\n\nAlready stored earlier, so not replaced: ${name}. Contact your claims adjuster if this has to change.`;

    async function openAfterLostAnswer(fileName, answer) {
        const { api, page } = await openFilledIn({ photos: ["garage.jpg", "damage.jpg"], documents: ["report.pdf"] });
        answerOnce(api, isUpload(fileName), answer);
        await page.submit();
        return { api, page };
    }

    function endReplaceableTime(api, page) {
        page.passMinutes(REPLACEABLE_MINUTES);
        api.canReplace = false;
    }

    test.each(UPLOADS)("keeps a stored %s that can no longer be replaced, and sends the rest", async (_, fileName, name) => {
        const { api, page } = await openAfterLostAnswer(fileName, saveWithoutAnswer);
        endReplaceableTime(api, page);

        expect(await page.submit()).toBe(keeping(name));

        expect(page.hasLeft).toBe(true);
        expect(api.records.new_claimdocument.map((document) => document.new_file !== undefined)).toEqual([true, true, true]);
    });

    test("keeps the first signature when the customer signs again too late, and names it once", async () => {
        const { api, page } = await openAfterLostAnswer("damage.jpg", loseAnswer);
        endReplaceableTime(api, page);

        page.sign();
        answerOnce(api, isUpload("damage.jpg"), fileStoreError);
        await page.submit();
        page.sign();

        expect(await page.submit()).toBe(keeping("Signature"));
        expect(api.records.new_claim[0].new_digitalsignature.size).toBe(1);
    });

    test("does not name a signature that is replaced in the end", async () => {
        const { api, page } = await openAfterLostAnswer("signature.png", saveWithoutAnswer);
        page.passMinutes(RETRY_MINUTES);
        answerOnce(api, isUpload("signature.png"), () => {
            answerOnce(api, isUpload("damage.jpg"), fileStoreError);
            return fileStoreError();
        });
        expect(await page.submit()).toContain("damage.jpg: The file store is not available.");

        page.sign();

        expect(await page.submit()).toBe(SUBMITTED);
    });

    test.each(UPLOADS)("replaces a stored %s in time, also when that needs another try", async (_, fileName, name) => {
        const { api, page } = await openAfterLostAnswer(fileName, saveWithoutAnswer);
        page.passMinutes(RETRY_MINUTES - 1);
        answerOnce(api, isUpload(fileName), fileStoreError);

        expect(await page.submit()).toContain(`${name}: The file store is not available.`);
        expect(await page.submit()).toBe(SUBMITTED);
    });

    test.each([
        ["signature", "new_claim", "signature.png", "Signature"],
        ["file", "new_claimdocument", "damage.jpg", "damage.jpg"]
    ])("keeps a stored %s also when the site took minutes to answer the request for its record", async (_, table, fileName, name) => {
        const { api, page } = await openFilledIn();
        answerOnce(api, isNew(table), (save) => {
            const answer = save();
            page.passMinutes(6);
            answerOnce(api, isUpload(fileName), saveWithoutAnswer);
            return answer;
        });
        await page.submit();
        page.passMinutes(RETRY_MINUTES);
        api.canReplace = false;

        expect(await page.submit()).toBe(keeping(name));
    });

    test("names everything it keeps, also two files with the same name", async () => {
        const { api, page } = await openFilledIn({ photos: ["image.jpg", "image.jpg"] });
        api.canReplace = false;
        // The answer to every upload that is stored gets lost
        api.answerInstead = ({ method }, save) => {
            if (method !== "PATCH") return undefined;
            const answer = save();
            return answer.ok ? loseAnswer() : answer;
        };

        for (const name of ["Signature", "image.jpg", "image.jpg"]) {
            expect(await page.submit()).toContain(`${name}: The site did not answer.`);
            page.passMinutes(REPLACEABLE_MINUTES);
        }

        expect(await page.submit()).toBe(keeping("Signature, image.jpg, image.jpg"));
    });

    test("counts the time of a file from its own record, which can be newer than the claim", async () => {
        const { api, page } = await openAfterLostAnswer("signature.png", loseAnswer);
        page.passMinutes(REPLACEABLE_MINUTES);
        answerOnce(api, isUpload("damage.jpg"), saveWithoutAnswer);
        await page.submit();
        answerOnce(api, isUpload("damage.jpg"), fileStoreError);

        expect(await page.submit()).toContain("damage.jpg: The file store is not available.");
    });

    test.each(UPLOADS)("sends a %s again that is not stored, and shows when that fails", async (_, fileName, name) => {
        const { api, page } = await openAfterLostAnswer(fileName, loseAnswer);
        endReplaceableTime(api, page);
        answerOnce(api, isUpload(fileName), fileStoreError);

        expect(await page.submit()).toContain(`${name}: The file store is not available.`);
        expect(await page.submit()).toBe(SUBMITTED);
    });

    describe.each(UPLOADS)("shows the error of the upload when it is unclear whether the %s is stored", (_, fileName, name) => {
        test.each([
            ["does not answer", loseAnswer],
            ["refuses the question", () => errorResponse("You do not have permission.")],
            ["answers with a page", () => new Response("<html><body>Please sign in</body></html>", { headers: { "Content-Type": "text/html; charset=utf-8" } })]
        ])("because the site %s", async (__, answer) => {
            const { api, page } = await openAfterLostAnswer(fileName, saveWithoutAnswer);
            endReplaceableTime(api, page);
            answerOnce(api, ({ method }) => method === "GET", answer);

            expect(await page.submit()).toContain(`${name}: The claims system could not process this.`);
            expect(await page.submit()).toBe(keeping(name));
        });
    });
});
