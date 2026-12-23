const fs = require("fs");
const path = require("path");
const { JSDOM, VirtualConsole } = require("jsdom");

const PAGE = fs.readFileSync(path.join(__dirname, "..", "new_ClaimLocationMap.html"), "utf8");
const SYDNEY = { latitude: -33.8611, longitude: 151.2087, address: "1 George St, Sydney" };
const NEW_YORK = { latitude: 40.7128, longitude: -74.006, address: "Broadway, New York" };
const NO_LOCATION = { latitude: null, longitude: null, address: "" };
const flush = () => new Promise(setImmediate);

function createAtlas() {
    const atlas = { maps: [] };

    atlas.Map = jest.fn(function (id, options) {
        const handlers = {};
        this.options = options;
        this.shownMarkers = [];
        this.clickHandlers = 0;
        this.events = {
            add: (name, target, handler) => {
                if (handler) this.clickHandlers += 1;
                else handlers[name] = target;
            }
        };
        this.markers = {
            add: (marker) => this.shownMarkers.push(marker),
            remove: (marker) => { this.shownMarkers = this.shownMarkers.filter((shown) => shown !== marker); }
        };
        this.setCamera = jest.fn();
        this.raise = (name, event) => handlers[name](event);
        atlas.maps.push(this);
    });
    atlas.HtmlMarker = function (options) {
        this.options = options;
        this.setOptions = (changes) => Object.assign(this.options, changes);
    };
    atlas.Popup = function (options) {
        this.options = options;
        this.setOptions = (changes) => Object.assign(this.options, changes);
        this.open = jest.fn();
        this.close = jest.fn();
        atlas.lastPopup = this;
    };

    return atlas;
}

function openPage({ value, defaultValue, webApi, claimLocation, atlas = createAtlas() } = {}) {
    const retrieveMultipleRecords = jest.fn(webApi || ((table) => Promise.resolve({
        entities: table === "environmentvariablevalue"
            ? (value === undefined ? [] : [{ value }])
            : (defaultValue === undefined ? [] : [{ defaultvalue: defaultValue }])
    })));
    const virtualConsole = new VirtualConsole();
    const errors = [];
    virtualConsole.on("error", (message) => errors.push(message));
    virtualConsole.on("jsdomError", (error) => errors.push(error.message));

    const { window } = new JSDOM(PAGE, {
        url: "https://example.crm.dynamics.com/WebResources/new_new_ClaimLocationMap",
        runScripts: "dangerously",
        virtualConsole,
        beforeParse(pageWindow) {
            // The form has the Xrm object, the page itself does not.
            Object.defineProperty(pageWindow, "parent", { value: { Xrm: { WebApi: { retrieveMultipleRecords } } } });
            if (atlas) pageWindow.atlas = atlas;
            if (claimLocation) pageWindow.claimLocation = claimLocation;
        }
    });

    const show = async (location) => {
        window.claimLocation = location;
        window.showClaimLocation();
        await flush();
    };
    const message = () => window.document.getElementById("nodata").classList.contains("hidden")
        ? null
        : window.document.getElementById("nodata-title").textContent;
    const mapIsInert = () => window.document.getElementById("map").inert;

    return { window, atlas, retrieveMultipleRecords, errors, show, message, mapIsInert };
}

describe("claim location map", () => {
    test("does not claim that the location is missing before the form has spoken", () => {
        expect(openPage({ value: "key" }).message()).toBe("Loading Map");
    });

    test("shows the claim's location with the configured key", async () => {
        const page = openPage({ value: "current-key", defaultValue: "default-key" });

        await page.show(SYDNEY);
        expect(page.message()).toBe("Loading Map");
        const [map] = page.atlas.maps;
        map.raise("ready");

        expect(map.options.authOptions).toEqual({ authType: "subscriptionKey", subscriptionKey: "current-key" });
        expect(page.message()).toBeNull();
        expect(map.shownMarkers).toHaveLength(1);
        expect(map.shownMarkers[0].options.position).toEqual([151.2087, -33.8611]);
        expect(page.atlas.lastPopup.options.content).toContain("1 George St, Sydney");
        expect(page.atlas.lastPopup.open).toHaveBeenCalledWith(map);
        expect(page.retrieveMultipleRecords).toHaveBeenCalledWith("environmentvariablevalue",
            "?$select=value&$filter=EnvironmentVariableDefinitionId/schemaname eq 'new_azuremapskey' and statecode eq 0");
    });

    test("shows a location that the form set before the page had loaded", async () => {
        const page = openPage({ value: "key", claimLocation: SYDNEY });
        await flush();

        expect(page.atlas.maps).toHaveLength(1);
    });

    test.each([[undefined], [""], [null]])("uses the default key when the current value is %p", async (value) => {
        const page = openPage({ value, defaultValue: "default-key" });

        await page.show(SYDNEY);

        expect(page.atlas.maps[0].options.authOptions.subscriptionKey).toBe("default-key");
        expect(page.retrieveMultipleRecords).toHaveBeenLastCalledWith("environmentvariabledefinition",
            "?$select=defaultvalue&$filter=schemaname eq 'new_azuremapskey'");
    });

    test("says that the map is not set up when there is no key", async () => {
        const page = openPage();

        await page.show(SYDNEY);

        expect(page.message()).toBe("Map Not Set Up");
        expect(page.atlas.maps).toHaveLength(0);
    });

    test("tells the user when the key cannot be read, and tries again on the next change", async () => {
        let refuse = true;
        const page = openPage({
            webApi: () => refuse ? Promise.reject(new Error("Principal user is missing prvRead")) : Promise.resolve({ entities: [{ value: "key" }] })
        });

        await page.show(SYDNEY);
        expect(page.message()).toBe("Map Not Available");
        expect(page.window.document.getElementById("nodata").textContent).not.toContain("prvRead");
        expect(page.errors.join()).toContain("prvRead");

        refuse = false;
        await page.show(SYDNEY);
        expect(page.atlas.maps).toHaveLength(1);
    });

    test("two changes in a row share one key lookup", async () => {
        const page = openPage({ value: "key" });
        page.window.claimLocation = SYDNEY;
        page.window.showClaimLocation();

        await page.show(NEW_YORK);

        expect(page.retrieveMultipleRecords).toHaveBeenCalledTimes(1);
        expect(page.atlas.maps).toHaveLength(1);
    });

    test("looks for the key again after the administrator has entered it", async () => {
        let key = "";
        const page = openPage({ webApi: () => Promise.resolve({ entities: [{ value: key, defaultvalue: null }] }) });
        await page.show(SYDNEY);
        expect(page.message()).toBe("Map Not Set Up");

        key = "new-key";
        await page.show(SYDNEY);

        expect(page.atlas.maps[0].options.authOptions.subscriptionKey).toBe("new-key");
    });

    test("a late failure does not hide that the claim has no location", async () => {
        let fail;
        const page = openPage({ webApi: () => new Promise((_, reject) => { fail = reject; }) });
        await page.show(SYDNEY);
        await page.show(NO_LOCATION);

        fail(new Error("Too many requests"));
        await flush();

        expect(page.message()).toBe("No Location Set");
    });

    test("tells the user when the page is opened outside a form", async () => {
        const page = openPage();
        delete page.window.parent.Xrm;

        await page.show(SYDNEY);

        expect(page.message()).toBe("Map Not Available");
    });

    test("tells the user when the Azure Maps library has not loaded", async () => {
        const page = openPage({ value: "key", atlas: null });

        await page.show(SYDNEY);

        expect(page.message()).toBe("Map Not Available");
    });

    test.each([
        ["no coordinates", NO_LOCATION],
        ["one coordinate", { latitude: -33.8611, longitude: null, address: "" }],
        ["a latitude out of range", { latitude: 90.1, longitude: 0, address: "" }],
        ["a longitude out of range", { latitude: 0, longitude: -180.1, address: "" }]
    ])("asks for a location when the claim has %s", async (_, location) => {
        const page = openPage({ value: "key" });

        await page.show(location);

        expect(page.message()).toBe("No Location Set");
        expect(page.retrieveMultipleRecords).not.toHaveBeenCalled();
    });

    test("explains why an address without coordinates is not on the map", async () => {
        const page = openPage({ value: "key" });

        await page.show({ ...NO_LOCATION, address: "1 George St, Sydney" });

        expect(page.message()).toBe("Not On The Map Yet");
        expect(page.window.document.getElementById("nodata-message").textContent).toContain("Refresh the record");
    });

    test("accepts zero as a coordinate", async () => {
        const page = openPage({ value: "key" });

        await page.show({ latitude: 0, longitude: 0, address: "" });

        expect(page.atlas.maps[0].options.center).toEqual([0, 0]);
    });

    test("marks the latest location when the claim changes before the map is ready", async () => {
        const page = openPage({ value: "key" });
        await page.show(SYDNEY);
        await page.show(NEW_YORK);
        const [map] = page.atlas.maps;

        map.raise("ready");

        expect(page.atlas.maps).toHaveLength(1);
        expect(map.shownMarkers.map((marker) => marker.options.position)).toEqual([[-74.006, 40.7128]]);
        expect(map.setCamera).toHaveBeenLastCalledWith({ center: [-74.006, 40.7128], zoom: 15 });
    });

    test("does not start a map when the coordinates are cleared while the key is read", async () => {
        const page = openPage({ value: "key" });
        page.window.claimLocation = SYDNEY;
        page.window.showClaimLocation();

        await page.show(NO_LOCATION);

        expect(page.message()).toBe("No Location Set");
        expect(page.atlas.maps).toHaveLength(0);
    });

    test("moves the marker, hides the map and shows it again as the claim changes", async () => {
        const page = openPage({ value: "key" });
        await page.show(SYDNEY);
        const [map] = page.atlas.maps;
        map.raise("ready");

        await page.show(NEW_YORK);
        expect(map.shownMarkers.map((marker) => marker.options.position)).toEqual([[-74.006, 40.7128]]);
        expect(page.atlas.lastPopup.options.position).toEqual([-74.006, 40.7128]);
        expect(page.mapIsInert()).toBe(false);

        await page.show(NO_LOCATION);
        expect(page.message()).toBe("No Location Set");
        expect(page.mapIsInert()).toBe(true);

        await page.show(SYDNEY);
        expect(page.message()).toBeNull();
        expect(page.mapIsInert()).toBe(false);
        expect(map.shownMarkers.map((marker) => marker.options.position)).toEqual([[151.2087, -33.8611]]);
        expect(map.clickHandlers).toBe(1);
        expect(page.retrieveMultipleRecords).toHaveBeenCalledTimes(1);
    });

    test("only a new position moves the map, or a map that was covered", async () => {
        const page = openPage({ value: "key" });
        await page.show(SYDNEY);
        const [map] = page.atlas.maps;
        map.raise("ready");
        map.setCamera.mockClear();

        await page.show({ ...SYDNEY, address: "Shed 7, Sydney" });
        expect(map.setCamera).not.toHaveBeenCalled();
        expect(page.atlas.lastPopup.options.content).toContain("Shed 7, Sydney");

        await page.show(NEW_YORK);
        expect(map.setCamera).toHaveBeenCalledTimes(1);

        await page.show(NO_LOCATION);
        await page.show(NEW_YORK);
        expect(map.setCamera).toHaveBeenCalledTimes(2);
    });

    test("the status region stays when the map covers the message, so the next message is announced", async () => {
        const page = openPage({ value: "key" });
        await page.show(SYDNEY);
        page.atlas.maps[0].raise("ready");

        const status = page.window.document.querySelector("[role=status]");
        expect(status.contains(page.window.document.getElementById("nodata-title"))).toBe(true);
        expect(status.closest(".hidden")).toBeNull();
    });

    test.each([401, 403])("tells the user when the key is refused with %i, also after a change", async (status) => {
        const page = openPage({ value: "wrong-key" });
        await page.show(SYDNEY);
        const [map] = page.atlas.maps;
        map.raise("ready");
        map.raise("error", { error: Object.assign(new Error("AJAXError"), { status }) });
        expect(page.message()).toBe("Map Not Available");

        await page.show(NO_LOCATION);
        expect(page.message()).toBe("No Location Set");

        await page.show(NEW_YORK);
        expect(page.message()).toBe("Map Not Available");
        expect(page.atlas.maps).toHaveLength(1);
    });

    test("a refused key stays refused when the map becomes ready later", async () => {
        const page = openPage({ value: "wrong-key" });
        await page.show(SYDNEY);

        page.atlas.maps[0].raise("error", { error: Object.assign(new Error("AJAXError"), { status: 401 }) });
        page.atlas.maps[0].raise("ready");

        expect(page.message()).toBe("Map Not Available");
    });

    test("tells the user when the map cannot start, and shows it if it recovers", async () => {
        const page = openPage({ value: "key" });
        await page.show(SYDNEY);
        const [map] = page.atlas.maps;

        map.raise("error", { error: new Error("Failed to fetch") });
        expect(page.message()).toBe("Map Not Available");

        map.raise("ready");
        expect(page.message()).toBeNull();
        expect(map.shownMarkers).toHaveLength(1);
    });

    test("a map error does not hide that the claim has no location", async () => {
        const page = openPage({ value: "wrong-key" });
        await page.show(SYDNEY);
        await page.show(NO_LOCATION);

        page.atlas.maps[0].raise("error", { error: new Error("401") });

        expect(page.message()).toBe("No Location Set");
    });

    test("ignores errors of a map that is already shown", async () => {
        const page = openPage({ value: "key" });
        await page.show(SYDNEY);
        page.atlas.maps[0].raise("ready");

        page.atlas.maps[0].raise("error", { error: new Error("One tile failed") });

        expect(page.message()).toBeNull();
    });

    test("shows an address as text, never as markup", async () => {
        const page = openPage({ value: "key" });
        await page.show({ ...SYDNEY, address: "<img src=x onerror=alert(1)>" });
        page.atlas.maps[0].raise("ready");

        expect(page.atlas.lastPopup.options.content).toContain("&lt;img src=x onerror=alert(1)&gt;");
    });
});
