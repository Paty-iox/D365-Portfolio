/** @jest-environment node */
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { RiskBar } from "./RiskBar";

test("the first drawing has the score next to its level", () => {
    const bar = createElement(RiskBar, {
        score: 80, showLabel: true, showTicks: false, showHeader: true, enableAnimation: false, enablePulse: true, barHeight: 16
    });

    expect(renderToStaticMarkup(bar)).toMatch(/Critical Risk.*>80</);
});
