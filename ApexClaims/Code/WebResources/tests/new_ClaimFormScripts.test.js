const { loadScript, createForm } = require("./fakeForm");

const MAP_CONTROL = "WebResource_ClaimLocationMap";
const flush = () => new Promise(setImmediate);

function openClaim(values, mapWindow, id) {
    const tab = {
        handlers: [],
        state: "expanded",
        getDisplayState() { return this.state; },
        addTabStateChange(handler) { this.handlers.push(handler); },
        removeTabStateChange(handler) { this.handlers = this.handlers.filter((added) => added !== handler); }
    };
    const mapControl = {
        getContentWindow: jest.fn(() => Promise.resolve(mapWindow)),
        getParent: () => ({ getParent: () => tab })
    };
    const form = createForm({
        new_incidentlocation: "1 George St, Sydney",
        new_incidentlatitude: -33.8611,
        new_incidentlongitude: 151.2087,
        ...values
    }, { [MAP_CONTROL]: mapControl }, id);

    return { ...form, tab, mapControl };
}

describe("ApexInsurance.ClaimForm", () => {
    let claimForm;

    beforeEach(() => {
        claimForm = loadScript("new_ClaimFormScripts.js").ApexInsurance.ClaimForm;
    });

    test("onLoad gives the claim's location to the map and shows it", async () => {
        const mapWindow = { showClaimLocation: jest.fn() };
        const { executionContext } = openClaim({}, mapWindow);

        claimForm.onLoad(executionContext);
        await flush();

        expect(mapWindow.claimLocation).toEqual({
            latitude: -33.8611,
            longitude: 151.2087,
            address: "1 George St, Sydney"
        });
        expect(mapWindow.showClaimLocation).toHaveBeenCalledTimes(1);
    });

    test("onLoad leaves the location for a map page that is still loading", async () => {
        const mapWindow = {};
        const { executionContext, formContext } = openClaim({}, mapWindow);

        claimForm.onLoad(executionContext);
        await flush();

        expect(mapWindow.claimLocation.latitude).toBe(-33.8611);
        expect(formContext.ui.setFormNotification).not.toHaveBeenCalled();
    });

    test("the values are read during the event, not after the wait", async () => {
        const mapWindow = { showClaimLocation: jest.fn() };
        const { executionContext, formContext } = openClaim({}, mapWindow);

        claimForm.onCoordinatesChange(executionContext);
        formContext.attributes.new_incidentlatitude.value = null;
        await flush();

        expect(mapWindow.claimLocation.latitude).toBe(-33.8611);
    });

    test("onCoordinatesChange shows the changed location", async () => {
        const mapWindow = { showClaimLocation: jest.fn() };
        const { executionContext } = openClaim({ new_incidentlatitude: 40.7128, new_incidentlongitude: -74.006 }, mapWindow);

        claimForm.onCoordinatesChange(executionContext);
        await flush();

        expect(mapWindow.claimLocation).toMatchObject({ latitude: 40.7128, longitude: -74.006 });
        expect(mapWindow.showClaimLocation).toHaveBeenCalledTimes(1);
    });

    test("the map is shown again when the user comes back to its tab", async () => {
        const mapWindow = { showClaimLocation: jest.fn() };
        const { executionContext, tab } = openClaim({}, mapWindow);
        claimForm.onLoad(executionContext);
        await flush();
        const [onTabStateChange] = tab.handlers;

        tab.state = "collapsed";
        onTabStateChange(executionContext);
        await flush();
        expect(mapWindow.showClaimLocation).toHaveBeenCalledTimes(1);

        tab.state = "expanded";
        onTabStateChange(executionContext);
        await flush();
        expect(mapWindow.showClaimLocation).toHaveBeenCalledTimes(2);
    });

    test.each(["expanded", "collapsed"])("a changed address keeps the old pin until the coordinates change (map tab %s at first)", async (state) => {
        const mapWindow = {};
        const { executionContext, formContext: { attributes }, tab } = openClaim({}, mapWindow);
        tab.state = state;
        claimForm.onLoad(executionContext);

        attributes.new_incidentlocation.value = "1 Collins Street, Melbourne";
        tab.state = "expanded";
        tab.handlers[0](executionContext);
        await flush();
        expect(mapWindow.claimLocation).toEqual({ latitude: -33.8611, longitude: 151.2087, address: "1 George St, Sydney" });

        attributes.new_incidentlatitude.value = -37.8136;
        attributes.new_incidentlongitude.value = 144.9631;
        claimForm.onCoordinatesChange(executionContext);
        await flush();
        expect(mapWindow.claimLocation).toEqual({ latitude: -37.8136, longitude: 144.9631, address: "1 Collins Street, Melbourne" });
    });

    test.each([["latitude", -33.9], ["longitude", 151.3]])("a new %s alone is a new position", async (name, value) => {
        const mapWindow = {};
        const { executionContext, formContext } = openClaim({}, mapWindow);
        claimForm.onLoad(executionContext);

        formContext.attributes["new_incident" + name].value = value;
        claimForm.onCoordinatesChange(executionContext);
        await flush();

        expect(mapWindow.claimLocation[name]).toBe(value);
    });

    test.each([["latitude", -33.9], ["longitude", 151.3]])("a typed %s belongs to the address that is typed after it", async (name, value) => {
        const mapWindow = {};
        const { executionContext, formContext: { attributes } } = openClaim({}, mapWindow);
        claimForm.onLoad(executionContext);

        Object.assign(attributes["new_incident" + name], { value, isDirty: true });
        claimForm.onCoordinatesChange(executionContext);
        attributes.new_incidentlocation.value = "Shed 7, Sydney";
        attributes.new_incidentlocation.onChange[0](executionContext);
        await flush();

        expect(mapWindow.claimLocation).toMatchObject({ [name]: value, address: "Shed 7, Sydney" });
    });

    test.each([[null, null], [-33.8611, null], [null, 151.2087]])("a new address reaches a map without a pin (%p, %p)", async (latitude, longitude) => {
        const mapWindow = {};
        const { executionContext, formContext } = openClaim({ new_incidentlocation: null, new_incidentlatitude: latitude, new_incidentlongitude: longitude }, mapWindow);
        claimForm.onLoad(executionContext);

        formContext.attributes.new_incidentlocation.value = "1 George St, Sydney";
        formContext.attributes.new_incidentlocation.onChange[0](executionContext);
        await flush();

        expect(mapWindow.claimLocation).toEqual({ latitude, longitude, address: "1 George St, Sydney" });
    });

    test("a claim that is opened again shows its current address", async () => {
        const mapWindow = {};
        const { executionContext, formContext } = openClaim({}, mapWindow);
        claimForm.onLoad(executionContext);

        formContext.attributes.new_incidentlocation.value = "1 George Street, Sydney NSW";
        claimForm.onLoad(executionContext);
        await flush();

        expect(mapWindow.claimLocation.address).toBe("1 George Street, Sydney NSW");
    });

    test("two open claims do not mix up their locations", async () => {
        const firstWindow = {};
        const first = openClaim({}, firstWindow, "{A}");
        const second = openClaim({ new_incidentlocation: "Broadway, New York" }, {}, "{B}");
        claimForm.onLoad(first.executionContext);
        claimForm.onLoad(second.executionContext);

        first.tab.handlers[0](first.executionContext);
        await flush();

        expect(firstWindow.claimLocation.address).toBe("1 George St, Sydney");
    });

    test("a claim that opens on another tab does not report a missing map", async () => {
        const { executionContext, formContext, tab, mapControl } = openClaim({}, {});
        mapControl.getContentWindow.mockImplementation(() => Promise.reject(new Error("There is no map yet")));
        tab.state = "collapsed";

        claimForm.onLoad(executionContext);
        await flush();

        expect(formContext.ui.setFormNotification).not.toHaveBeenCalled();
        expect(tab.handlers).toHaveLength(1);
    });

    test("a second OnLoad does not register the handlers twice", () => {
        const { executionContext, formContext, tab } = openClaim({}, {});

        claimForm.onLoad(executionContext);
        claimForm.onLoad(executionContext);

        expect(tab.handlers).toHaveLength(1);
        expect(formContext.attributes.new_incidentlocation.onChange).toHaveLength(1);
    });

    test("cleared coordinates are passed on as empty", async () => {
        const mapWindow = { showClaimLocation: jest.fn() };
        const { executionContext } = openClaim({ new_incidentlatitude: null, new_incidentlongitude: null }, mapWindow);

        claimForm.onCoordinatesChange(executionContext);
        await flush();

        expect(mapWindow.claimLocation).toMatchObject({ latitude: null, longitude: null });
    });

    test("a form without the map or without the columns does nothing", () => {
        const { executionContext } = createForm({});

        expect(() => {
            claimForm.onLoad(executionContext);
            claimForm.onCoordinatesChange(executionContext);
        }).not.toThrow();
    });

    test("the user is told when the map cannot be shown, until it can", async () => {
        const { executionContext, formContext: { ui }, mapControl } = openClaim({}, {});
        mapControl.getContentWindow.mockImplementationOnce(() => Promise.reject(new Error("The control is gone")));

        claimForm.onLoad(executionContext);
        await flush();
        expect(ui.setFormNotification).toHaveBeenCalledWith("The map could not be shown. Refresh the page to try again.", "WARNING", "claim_map");
        expect(ui.clearFormNotification).not.toHaveBeenCalled();

        claimForm.onCoordinatesChange(executionContext);
        await flush();
        expect(ui.setFormNotification).toHaveBeenCalledTimes(1);
        expect(ui.clearFormNotification).toHaveBeenCalledWith("claim_map");
    });

    test("the user is told when the map page fails", async () => {
        const mapWindow = { showClaimLocation: () => { throw new Error("The page is broken"); } };
        const { executionContext, formContext } = openClaim({}, mapWindow);

        claimForm.onLoad(executionContext);
        await flush();

        expect(formContext.ui.setFormNotification).toHaveBeenCalledTimes(1);
    });
});
