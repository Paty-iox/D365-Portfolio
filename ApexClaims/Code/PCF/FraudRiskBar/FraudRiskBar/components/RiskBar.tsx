import * as React from "react";
import { RiskLabel } from "./RiskLabel";
import {
    clampScore,
    getRiskLevel,
    getFillColor,
    isCritical,
    getAriaLabel,
    TICK_MARKS
} from "../utils/riskLevels";

export interface RiskBarProps {
    score: number | null;
    showLabel: boolean;
    showTicks: boolean;
    showHeader: boolean;
    enableAnimation: boolean;
    enablePulse: boolean;
    barHeight: number;
}

const NO_SCORE_TEXT_COLOR = "#374151";
const NO_SCORE_TEXT_HEIGHT = 14;

export const RiskBar: React.FC<RiskBarProps> = ({
    score,
    showLabel,
    showTicks,
    showHeader,
    enableAnimation,
    enablePulse,
    barHeight
}) => {
    const [animatedWidth, setAnimatedWidth] = React.useState<number>(0);
    const [containerWidth, setContainerWidth] = React.useState<number>(400);
    const containerRef = React.useRef<HTMLDivElement>(null);

    const clampedScore = clampScore(score);
    const riskLevel = getRiskLevel(clampedScore);
    const fillColor = clampedScore !== null ? getFillColor(clampedScore) : "#9CA3AF";
    const showCriticalPulse = enablePulse && isCritical(clampedScore);
    const isMinimal = containerWidth < 200;
    const animate = enableAnimation && !window.matchMedia("(prefers-reduced-motion: reduce)").matches;

    React.useEffect(() => {
        if (!containerRef.current) return;

        const resizeObserver = new ResizeObserver((entries) => {
            for (const entry of entries) {
                setContainerWidth(entry.contentRect.width);
            }
        });

        resizeObserver.observe(containerRef.current);
        return () => resizeObserver.disconnect();
    }, []);

    React.useEffect(() => {
        if (clampedScore === null) {
            setAnimatedWidth(0);
            return;
        }

        if (!animate) {
            setAnimatedWidth(clampedScore);
            return;
        }

        const startWidth = animatedWidth;
        const duration = 200;
        const startTime = performance.now();
        let animationId: number;

        const step = (currentTime: number) => {
            const elapsed = currentTime - startTime;
            const progress = Math.min(elapsed / duration, 1);

            // Ease-out cubic
            const easeOut = 1 - Math.pow(1 - progress, 3);
            const currentWidth = startWidth + (clampedScore - startWidth) * easeOut;

            setAnimatedWidth(currentWidth);

            if (progress < 1) {
                animationId = requestAnimationFrame(step);
            }
        };

        animationId = requestAnimationFrame(step);

        return () => {
            if (animationId) cancelAnimationFrame(animationId);
        };
    }, [clampedScore, animate]);

    const trackBackground = "#E5E7EB";
    const trackHeight = clampedScore === null ? Math.max(barHeight, NO_SCORE_TEXT_HEIGHT) : barHeight;

    const containerStyle: React.CSSProperties = {
        width: "100%",
        maxWidth: "450px",
        minWidth: "150px",
        fontFamily: "'Segoe UI', Tahoma, Geneva, Verdana, sans-serif"
    };

    const scoreDisplayStyle: React.CSSProperties = {
        fontSize: "18px",
        fontWeight: 700,
        color: riskLevel?.textColor ?? NO_SCORE_TEXT_COLOR
    };

    const trackStyle: React.CSSProperties = {
        position: "relative",
        width: "100%",
        height: `${trackHeight}px`,
        borderRadius: `${trackHeight / 2}px`,
        background: trackBackground,
        overflow: "hidden"
    };

    const fillStyle: React.CSSProperties = {
        position: "absolute",
        top: 0,
        left: 0,
        height: "100%",
        width: `${animatedWidth}%`,
        backgroundColor: fillColor,
        borderRadius: `${trackHeight / 2}px`,
        transition: animate ? "background-color 0.15s ease-out" : "none"
    };

    const ticksContainerStyle: React.CSSProperties = {
        position: "relative",
        height: "20px",
        marginTop: "4px"
    };

    const getTickStyle = (tick: number): React.CSSProperties => ({
        position: "absolute",
        left: `${tick}%`,
        transform: "translateX(-50%)",
        display: "flex",
        flexDirection: "column",
        alignItems: "center"
    });

    const tickMarkStyle: React.CSSProperties = {
        width: "1px",
        height: "6px",
        backgroundColor: "#9CA3AF"
    };

    const tickLabelStyle: React.CSSProperties = {
        fontSize: "10px",
        color: "#6B7280",
        marginTop: "2px"
    };

    const noScoreStyle: React.CSSProperties = {
        position: "absolute",
        top: "50%",
        left: "50%",
        transform: "translate(-50%, -50%)",
        fontSize: "12px",
        lineHeight: `${NO_SCORE_TEXT_HEIGHT}px`,
        color: NO_SCORE_TEXT_COLOR,
        fontWeight: 500
    };

    return (
        <div
            ref={containerRef}
            className={`fraud-risk-bar ${showCriticalPulse ? "critical" : ""}`}
            style={containerStyle}
            role="img"
            aria-label={getAriaLabel(clampedScore)}
            tabIndex={0}
        >
            {!isMinimal && (showLabel || showHeader) && (
                <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginBottom: "6px" }}>
                    {showLabel ? (
                        <RiskLabel riskLevel={riskLevel} visible={clampedScore !== null} />
                    ) : <span />}
                    {showHeader && (
                        <span style={scoreDisplayStyle}>
                            {clampedScore ?? "—"}
                        </span>
                    )}
                </div>
            )}

            <div style={trackStyle} className="fraud-risk-track">
                {clampedScore !== null ? (
                    <div style={fillStyle} className="fraud-risk-fill" />
                ) : (
                    <span style={noScoreStyle}>No Score</span>
                )}
            </div>

            {showTicks && !isMinimal && (
                <div style={ticksContainerStyle}>
                    {TICK_MARKS.map((tick) => (
                        <div key={tick} style={getTickStyle(tick)}>
                            <div style={tickMarkStyle} />
                            <span style={tickLabelStyle}>{tick}</span>
                        </div>
                    ))}
                </div>
            )}
        </div>
    );
};
