import { act, within } from "@testing-library/react";
import { FraudRiskBar } from "./index";

type Options = "showLabel" | "showTicks" | "showHeader" | "enableAnimation" | "enablePulse";
type Inputs = Partial<Record<Options, boolean | null>> & { barHeight?: number | null };

let controls: FraudRiskBar[];
let resizeTo: (width: number) => void;
const disconnect = jest.fn();

function setReducedMotion(matches: boolean) {
    window.matchMedia = jest.fn((query: string) => ({ matches: matches && query === "(prefers-reduced-motion: reduce)" })) as never;
}

/** Runs the control the way a form does: init once, then updateView for each change. */
function startControl() {
    const container = document.body.appendChild(document.createElement("div"));
    const control = new FraudRiskBar();
    control.init({} as never, jest.fn(), {}, container);
    controls.push(control);

    return {
        control,
        container,
        view: within(container),
        update(riskScore: number | null, inputs: Inputs = {}) {
            const parameters = Object.fromEntries(
                Object.entries({ riskScore, ...inputs }).map(([name, raw]) => [name, { raw }]));
            act(() => control.updateView({ parameters } as never));
        },
        track: () => container.querySelector<HTMLElement>(".fraud-risk-track")!,
        fill: () => container.querySelector<HTMLElement>(".fraud-risk-fill")!
    };
}

beforeEach(() => {
    jest.useFakeTimers();
    jest.spyOn(console, "error");
    controls = [];
    setReducedMotion(false);
    disconnect.mockClear();
    window.ResizeObserver = class {
        constructor(callback: (entries: unknown[]) => void) {
            resizeTo = (width) => act(() => callback([{ contentRect: { width } }]));
        }
        observe = jest.fn();
        disconnect = disconnect;
    } as never;
});

afterEach(() => {
    act(() => controls.forEach((control) => control.destroy()));
    document.body.replaceChildren();
    jest.useRealTimers();

    // React reports deprecated calls and missing cleanup here.
    expect(console.error).not.toHaveBeenCalled();
    jest.restoreAllMocks();
});

describe("FraudRiskBar control", () => {
    test("shows the score and its level, and each later score", () => {
        const { container, view, update, fill } = startControl();

        update(80);
        expect(view.getByRole("img", { name: "Fraud Risk Score: 80 - Critical Risk" })).toBeTruthy();
        expect(view.getByText("80")).toBeTruthy();
        expect(view.getByText("Critical Risk")).toBeTruthy();
        expect(fill().style.backgroundColor).toBe("rgb(239, 68, 68)");

        update(10);
        expect(view.getByRole("img", { name: "Fraud Risk Score: 10 - Low Risk" })).toBeTruthy();
        expect(view.queryByText("Critical Risk")).toBeNull();
        expect(container.childElementCount).toBe(1);
    });

    test("a score above 100 counts as 100", () => {
        const { view, update, fill } = startControl();

        update(150, { enableAnimation: false });

        expect(view.getByRole("img", { name: "Fraud Risk Score: 100 - Critical Risk" })).toBeTruthy();
        expect(fill().style.width).toBe("100%");
    });

    test("says so when the claim has no score yet", () => {
        const { view, update, fill } = startControl();

        update(null);

        expect(view.getByRole("img", { name: "Fraud Risk Score: No score available" })).toBeTruthy();
        expect(view.getByText("No Score")).toBeTruthy();
        expect(view.getByText("—")).toBeTruthy();
        expect(fill()).toBeNull();
    });

    test("uses the defaults when the maker left the options empty", () => {
        const { view, update, track } = startControl();

        update(30, { showLabel: null, showTicks: null, showHeader: null, barHeight: null });

        expect(view.getByText("Medium Risk")).toBeTruthy();
        expect(view.getByText("30")).toBeTruthy();
        expect(view.getByText("75")).toBeTruthy();
        expect(track().style.height).toBe("16px");
    });

    test.each([
        ["showLabel", ["30", "75"]],
        ["showTicks", ["Medium Risk", "30"]],
        ["showHeader", ["Medium Risk", "75"]]
    ] as const)("%s switched off leaves out that part only", (option, rest) => {
        const { view, update } = startControl();

        update(30, { [option]: false });

        expect(["Medium Risk", "30", "75"].filter((text) => view.queryByText(text))).toEqual(rest);
    });

    test.each([[24, "24px"], [0, "16px"], [-5, "16px"]])("a bar height of %i gives a bar of %s", (barHeight, height) => {
        const { update, track } = startControl();

        update(30, { barHeight });

        expect(track().style.height).toBe(height);
    });

    test("a thin bar still has room for the text of a claim without a score", () => {
        const { update, track } = startControl();

        update(null, { barHeight: 8 });
        expect(track().style.height).toBe("14px");

        update(30, { barHeight: 8 });
        expect(track().style.height).toBe("8px");
    });

    test("moves the bar to a new score", () => {
        const { update, fill } = startControl();

        update(40);
        act(() => { jest.advanceTimersByTime(50); });
        const width = parseFloat(fill().style.width);
        expect(width).toBeGreaterThan(0);
        expect(width).toBeLessThan(40);

        act(() => { jest.advanceTimersByTime(300); });
        expect(fill().style.width).toBe("40%");
    });

    test.each([
        ["the maker switched the animation off", false, false],
        ["the user asked the system for less motion", true, true]
    ])("puts the bar at the score at once when %s", (_, enableAnimation, reducedMotion) => {
        setReducedMotion(reducedMotion);
        const { update, fill } = startControl();

        update(40, { enableAnimation });

        expect(fill().style.width).toBe("40%");
        expect(fill().style.transition).toBe("none");
    });

    test.each([[76, true, true], [75, true, false], [76, false, false]])(
        "score %i with the pulse set to %s: pulse is %s", (score, enablePulse, pulses) => {
            const { view, update } = startControl();

            update(score, { enablePulse });

            expect(view.getByRole("img").classList.contains("critical")).toBe(pulses);
        });

    test("shows only the bar in a column narrower than 200 px", () => {
        const { view, update, fill } = startControl();
        update(80);

        resizeTo(199);
        expect(view.queryByText("Critical Risk")).toBeNull();
        expect(view.queryByText("80")).toBeNull();
        expect(view.queryByText("25")).toBeNull();
        expect(fill()).toBeTruthy();
        expect(view.getByRole("img", { name: "Fraud Risk Score: 80 - Critical Risk" })).toBeTruthy();

        resizeTo(200);
        expect(view.getByText("Critical Risk")).toBeTruthy();
        expect(view.getByText("25")).toBeTruthy();
    });

    test("removal in the middle of the animation leaves nothing behind", () => {
        const { control, container, update } = startControl();
        update(80);
        act(() => { jest.advanceTimersByTime(50); });

        act(() => control.destroy());
        controls = [];

        expect(container.childElementCount).toBe(0);
        expect(disconnect).toHaveBeenCalledTimes(1);
        expect(jest.getTimerCount()).toBe(0);
    });
});
