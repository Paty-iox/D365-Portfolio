const fs = require("fs");
const path = require("path");
const { JSDOM, VirtualConsole } = require("jsdom");

const PORTAL = path.join(__dirname, "..", "..", "..", "Portal");

// Every test that opens a page also checks that its script ran without an error
const openWindows = [];
const scriptErrors = [];
afterEach(() => {
    openWindows.splice(0).forEach((window) => window.close());
    expect(scriptErrors.splice(0)).toEqual([]);
});

// Waits until the page has done something, because its requests and file readers end at different times
async function until(condition) {
    for (let attempt = 0; attempt < 500; attempt += 1) {
        if (condition()) return;
        await new Promise((resolve) => setTimeout(resolve, 2));
    }
    throw new Error(`The page did not get to: ${condition}`);
}

// Opens a page of the portal with its own script and styles, connected to a fake Web API
async function openPage(name, api, query = "") {
    const read = (extension) => fs.readFileSync(
        path.join(PORTAL, "web-pages", name.toLowerCase(), "content-pages", `${name}.en-US.webpage.${extension}`), "utf8");
    const page = { console: [], alert: jest.fn(), hasLeft: false };
    const timers = [];

    const virtualConsole = new VirtualConsole();
    for (const method of ["log", "info", "warn", "error", "debug"]) {
        virtualConsole.on(method, (...values) => page.console.push(values.map((value) =>
            value && typeof value === "object" && !("message" in value) ? JSON.stringify(value) : String(value)).join(" ")));
    }
    virtualConsole.on("jsdomError", (error) => {
        // jsdom does not load another page. It only reports that the script asked for one.
        if (error.message.includes("navigation")) page.hasLeft = true;
        else scriptErrors.push(error.message);
    });

    const { window } = new JSDOM(
        `<style>${read("custom_css.css")}</style>
         <input type="hidden" name="__RequestVerificationToken" value="token">
         ${read("copy.html")}
         <script>${read("custom_javascript.js")}</script>`,
        {
            url: `https://portal.example.com/${name.toLowerCase()}${query}`,
            runScripts: "dangerously",
            virtualConsole,
            beforeParse(pageWindow) {
                pageWindow.fetch = api.fetch;
                pageWindow.alert = page.alert;
                // The wait after the last key ends when the test says so
                pageWindow.setTimeout = (callback) => timers.push(callback);
                pageWindow.clearTimeout = (timer) => { delete timers[timer - 1]; };

                // Not part of jsdom. An image of the canvas holds one character for each line on it.
                let lines = "";
                pageWindow.URL.createObjectURL = () => "blob:signature";
                pageWindow.Element.prototype.scrollIntoView = () => {};
                pageWindow.HTMLCanvasElement.prototype.getContext = () =>
                    ({ fillRect() { lines = ""; }, beginPath() {}, moveTo() {}, lineTo() {}, stroke() { lines += "-"; } });
                pageWindow.HTMLCanvasElement.prototype.toBlob = (callback) => callback(new pageWindow.Blob([lines]));
            }
        });
    openWindows.push(window);
    await until(() => window.document.readyState === "complete");

    const element = (id) => window.document.getElementById(id);
    return Object.assign(page, {
        window,
        element,
        text: (id) => element(id).textContent.trim(),
        isShown: (id) => window.getComputedStyle(element(id)).display !== "none",
        endTimers: () => timers.splice(0).forEach((callback) => callback())
    });
}

module.exports = { PORTAL, openPage, until };
