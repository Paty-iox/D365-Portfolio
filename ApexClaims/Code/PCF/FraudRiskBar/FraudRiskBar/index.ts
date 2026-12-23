import { IInputs, IOutputs } from "./generated/ManifestTypes";
import * as React from "react";
import { createRoot, Root } from "react-dom/client";
import { RiskBar, RiskBarProps } from "./components/RiskBar";

const DEFAULT_BAR_HEIGHT = 16;

export class FraudRiskBar implements ComponentFramework.StandardControl<IInputs, IOutputs> {
    private root: Root;

    public init(
        context: ComponentFramework.Context<IInputs>,
        notifyOutputChanged: () => void,
        state: ComponentFramework.Dictionary,
        container: HTMLDivElement
    ): void {
        this.root = createRoot(container);
    }

    public updateView(context: ComponentFramework.Context<IInputs>): void {
        const barHeight = context.parameters.barHeight?.raw ?? DEFAULT_BAR_HEIGHT;

        const props: RiskBarProps = {
            score: context.parameters.riskScore.raw,
            showLabel: context.parameters.showLabel?.raw ?? true,
            showTicks: context.parameters.showTicks?.raw ?? true,
            showHeader: context.parameters.showHeader?.raw ?? true,
            enableAnimation: context.parameters.enableAnimation?.raw ?? true,
            enablePulse: context.parameters.enablePulse?.raw ?? true,
            barHeight: barHeight > 0 ? barHeight : DEFAULT_BAR_HEIGHT
        };

        this.root.render(React.createElement(RiskBar, props));
    }

    public getOutputs(): IOutputs {
        return {};
    }

    public destroy(): void {
        this.root.unmount();
    }
}
