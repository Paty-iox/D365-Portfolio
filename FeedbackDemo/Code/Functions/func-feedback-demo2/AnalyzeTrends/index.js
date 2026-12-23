// Compares current period stats against previous period
// Generates alerts for spikes and insights for the report
//
// ============================================================
// DEMO/PORTFOLIO MODE: Uses static baseline for demonstration
// PRODUCTION: Query previous period from Dataverse
// ============================================================

module.exports = async function (context, req) {
    context.log('Analyze Trends');

    const currentStats = req.body?.currentStats;

    if (!currentStats) {
        context.res = { status: 400, body: { error: 'currentStats required' } };
        return;
    }

    // ----------------------------------------------------------
    // DEMO DATA - Replace with Dataverse query in production
    // Example: Query previous period stats for comparison
    // ----------------------------------------------------------
    const previousPeriod = {
        totalFeedback: 42,
        bySentiment: { positive: 25, neutral: 10, negative: 7 }
    };

    context.res = {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
        body: comparePeriods(currentStats, previousPeriod)
    };
};

function comparePeriods(currentStats, previousPeriod) {
    const trends = {
        volumeChange: {
            current: currentStats.totalFeedback,
            previous: previousPeriod.totalFeedback,
            change: currentStats.totalFeedback - previousPeriod.totalFeedback,
            percentChange: getPercentChange(currentStats.totalFeedback, previousPeriod.totalFeedback),
            trend: getTrend(currentStats.totalFeedback, previousPeriod.totalFeedback, 'increasing', 'decreasing')
        },
        sentimentChange: compareShares(getPositiveShare(currentStats), getPositiveShare(previousPeriod)),
        alerts: [],
        insights: []
    };

    // Check for negative feedback spike
    const negative = currentStats.bySentiment.negative;
    const previousNegative = previousPeriod.bySentiment.negative;
    if (negative > previousNegative * 1.5) {
        const increase = previousNegative > 0 ? `by ${((negative / previousNegative - 1) * 100).toFixed(0)}%` : `from 0 to ${negative}`;
        trends.alerts.push({
            type: 'warning',
            title: 'Negative Feedback Spike',
            message: `Negative feedback increased ${increase} compared to previous period`
        });
    }

    // Flag if too many critical cases
    if (currentStats.byPriority.critical > 2) {
        trends.alerts.push({
            type: 'critical',
            title: 'Critical Cases Pending',
            message: `${currentStats.byPriority.critical} critical cases require immediate attention`
        });
    }

    // Find top category
    const topCategory = Object.entries(currentStats.byCategory)
        .sort((a, b) => b[1] - a[1])[0];

    if (currentStats.totalFeedback === 0) {
        trends.insights.push({
            type: 'info',
            title: 'No Feedback',
            message: 'No feedback was received in this period'
        });
    } else {
        trends.insights.push({
            type: 'info',
            title: 'Top Feedback Category',
            message: `"${topCategory[0]}" received the most feedback with ${topCategory[1]} submissions`
        });
    }

    // Check multilingual activity
    if (currentStats.byLanguage.english < currentStats.totalFeedback * 0.9) {
        const nonEnglish = currentStats.totalFeedback - currentStats.byLanguage.english;
        trends.insights.push({
            type: 'info',
            title: 'Multilingual Customers',
            message: `${nonEnglish} feedbacks (${(nonEnglish/currentStats.totalFeedback*100).toFixed(0)}%) were from non-English speaking customers`
        });
    }

    const { current: positiveShare, trend } = trends.sentimentChange;
    if (positiveShare !== null) {
        trends.insights.push({
            type: 'success',
            title: 'Sentiment Overview',
            message: `Overall sentiment ${trend ? `is ${trend} with` : 'stands at'} ${(positiveShare * 100).toFixed(0)}% positive feedback`
        });
    }

    // Recommendations
    trends.recommendations = [];

    if (currentStats.byPriority.critical > 0) {
        trends.recommendations.push('Prioritize resolution of critical cases within 24 hours');
    }

    if (currentStats.bySentiment.negative > currentStats.bySentiment.positive * 0.3) {
        trends.recommendations.push('Review negative feedback patterns and identify root causes');
    }

    trends.recommendations.push('Continue monitoring top key phrases for emerging issues');

    trends.analyzedAt = new Date().toISOString();

    return trends;
}

// Null means that a period had no feedback, so there is nothing to compare.
function compareShares(current, previous) {
    if (current === null || previous === null) return { current, previous, change: null, trend: null };
    // The trend follows the rounded change, so that a change of 0.00 always reads as unchanged.
    const change = Number((current - previous).toFixed(2));
    return { current, previous, change: change.toFixed(2), trend: getTrend(change, 0, 'improving', 'declining') };
}

function getTrend(current, previous, up, down) {
    if (current === previous) return 'unchanged';
    return current > previous ? up : down;
}

// Null means a start from zero, which has no percentage.
function getPercentChange(current, previous) {
    if (current === previous) return '0.0';
    if (previous === 0) return null;
    return ((current - previous) / previous * 100).toFixed(1);
}

// Taken from the counts. The average confidence is also high when all feedback is negative.
function getPositiveShare(stats) {
    return stats.totalFeedback === 0 ? null : stats.bySentiment.positive / stats.totalFeedback;
}

// For the tests. The demo baseline never starts from zero.
module.exports.comparePeriods = comparePeriods;
