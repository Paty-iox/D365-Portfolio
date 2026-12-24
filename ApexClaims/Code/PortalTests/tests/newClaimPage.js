const fs = require("fs");
const path = require("path");
const { openPage, until } = require("./portalPage");
const { claim } = require("./records");

// How long ClaimPortalRules lets a stored signature or file be replaced
const RULES = fs.readFileSync(path.join(__dirname, "..", "..", "Plugins", "ClaimPortalRules", "ClaimPortalRules.cs"), "utf8");
const REPLACEABLE_MINUTES = Number(/RepeatPeriod = TimeSpan\.FromMinutes\((\d+)\)/.exec(RULES)[1]);

// Opens the New Claim page and works on it like a customer
async function openNewClaim(api) {
    const page = await openPage("New-Claim", api);
    const { window, element } = page;
    const click = (id) => element(id).click();

    function enter(id, value) {
        element(id).value = value;
        element(id).dispatchEvent(new window.Event("input"));
    }

    // The files of an input cannot be set by a script, so this replaces the property
    async function addFiles(kind, files) {
        const input = element(`${kind}-input`);
        Object.defineProperty(input, "files", {
            configurable: true,
            value: files.map((file) => typeof file === "string" ? new window.File([file], file, { type: "image/jpeg" }) : file)
        });
        input.dispatchEvent(new window.Event("change"));
        // The page numbers its files by the current millisecond
        await new Promise((resolve) => setTimeout(resolve, 2));
    }

    async function checkPolicy(number = "POL-000001") {
        enter("policy-number", number);
        page.endTimers();
        await until(() => element("policy-spinner").style.display === "none");
    }

    function sign(names = ["mousedown", "mousemove", "mouseup"]) {
        for (const name of names) {
            const touches = [{ clientX: 10, clientY: 10 }];
            element("signature-pad").dispatchEvent(Object.assign(new window.Event(name), { touches }));
        }
    }

    // Steps 2 to 5, once the policy is checked
    async function fillIn({ photos = ["damage.jpg"], documents = [] } = {}) {
        click("btn-next");
        enter("incident-date", "2026-12-22");
        enter("incident-time", "02:00");
        enter("incident-location", "1 Main St, New York");
        click("btn-next");
        enter("description", claim().new_description);
        enter("estimated-amount", "1500");
        click("btn-next");
        await addFiles("photo", photos);
        await addFiles("doc", documents);
        click("btn-next");
        sign();
        element("consent-checkbox").checked = true;
    }

    // Moves the clock of the page on
    function passMinutes(minutes) {
        const { now } = window.Date;
        window.Date.now = () => now() + minutes * 60000;
    }

    // Returns the message that ends the submission
    async function submit() {
        const { calls } = page.alert.mock;
        const before = calls.length;
        click("btn-submit");
        await until(() => calls.length > before);
        return calls[before][0];
    }

    // The text of a file that the page has uploaded
    function read(file) {
        const reader = new window.FileReader();
        reader.readAsText(file);
        return new Promise((resolve) => { reader.onload = () => resolve(reader.result); });
    }

    // The choices for the types of the additional documents, in the order of the documents
    const typeSelects = () => [...window.document.querySelectorAll("#doc-preview select")];

    function chooseType(select, label) {
        select.value = [...select.options].find((option) => option.textContent === label).value;
        select.dispatchEvent(new window.Event("change"));
    }

    return Object.assign(page, {
        click, enter, addFiles, checkPolicy, sign, fillIn, passMinutes, submit, read, typeSelects, chooseType,
        currentStep: () => Number(window.document.querySelector(".step-panel.active").dataset.step)
    });
}

module.exports = { openNewClaim, REPLACEABLE_MINUTES };
