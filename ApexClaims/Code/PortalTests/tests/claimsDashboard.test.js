const { createWebApi } = require("./fakeWebApi");
const { openPage, until } = require("./portalPage");
const { claim } = require("./records");

const STATUSES = [
    [1, "Draft"],
    [2, "Denied"],
    [100000001, "Under Review"],
    [100000002, "Fraud Review"],
    [100000003, "Submitted"],
    [100000004, "Approved"],
    [100000005, "Closed"]
];
const ONE_OF_EACH = STATUSES.map(([statuscode, label], index) =>
    claim({ new_claimid: `cccccccc-0000-4000-8000-00000000000${index}`, new_claimnumber: `CLM ${label}`, statuscode }));

async function openDashboard(claims) {
    const page = await openPage("Claims-Dashboard", createWebApi({ new_claim: claims }));
    const all = (selector) => [...page.window.document.querySelectorAll(selector)];
    await until(() => all("#claims-tbody .claim-link").length === claims.length);
    return { page, all };
}

describe("claims dashboard", () => {
    test.each(STATUSES)("shows status %i as %s with its own colors", async (statuscode, label) => {
        const { page, all } = await openDashboard([claim({ statuscode })]);

        const [badge] = all(".status-badge");
        const color = () => page.window.getComputedStyle(badge).backgroundColor;
        expect(badge.textContent).toBe(label);
        const ownColor = color();
        badge.className = "status-badge";
        expect(ownColor).not.toBe(color());
    });

    test("counts the open, approved and denied claims", async () => {
        const [approved, denied] = [100000004, 2].map((statuscode) => claim({ statuscode }));
        const { page } = await openDashboard([...ONE_OF_EACH, approved, denied, denied, denied]);

        expect(page.text("stat-total")).toBe("11");
        expect(page.text("stat-open")).toBe("3");
        expect(page.element("stat-open").nextElementSibling.textContent).toBe("Open");
        expect(page.text("stat-approved")).toBe("2");
        expect(page.text("stat-denied")).toBe("4");
    });

    test.each(STATUSES)("filters by status %i with the choice %s", async (statuscode, label) => {
        const { page, all } = await openDashboard(ONE_OF_EACH);
        const filter = page.element("filter-status");

        filter.value = all("#filter-status option").find((option) => option.textContent === label).value;
        filter.dispatchEvent(new page.window.Event("change"));

        expect(all(".claim-link").map((link) => link.textContent)).toEqual([`CLM ${label}`]);
    });

    test("shows the day of the incident as it was entered, and the local day on which the claim was created", async () => {
        const { all } = await openDashboard([claim({ new_incidentdate: "2026-12-22T02:00:00Z", createdon: "2026-12-24T03:00:00Z" })]);

        const cells = all("#claims-tbody td").map((cell) => cell.textContent);
        expect(cells[3]).toBe("Dec 22, 2026");
        expect(cells[5]).toBe("Dec 23, 2026");
    });
});
