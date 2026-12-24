// Returns feedback statistics for the dashboard
//
// ============================================================
// DEMO/PORTFOLIO MODE: Static sample data for demonstration
// PRODUCTION: Replace with Dataverse Web API queries
// ============================================================

module.exports = async function (context, req) {
    context.log('Fetch Feedback Stats');

    const startDate = req.body?.startDate || getYesterday();
    const endDate = req.body?.endDate || getToday();

    context.log('Date range:', startDate, 'to', endDate);

    // ----------------------------------------------------------
    // DEMO DATA - Replace with Dataverse query in production
    // Example: GET /api/data/v9.2/new_customerfeedbacks?$apply=..., see docs/PRODUCTION_SWAP_GUIDE.md
    // ----------------------------------------------------------
    const stats = {
        dateRange: { start: startDate, end: endDate },
        totalFeedback: 47,
        bySentiment: {
            positive: 28,
            neutral: 12,
            negative: 7
        },
        byCategory: {
            product: 18,
            service: 15,
            support: 10,
            other: 4
        },
        byPriority: {
            low: 25,
            medium: 12,
            high: 7,
            critical: 3
        },
        byLanguage: {
            english: 38,
            spanish: 5,
            german: 3,
            french: 1
        },
        avgSentimentScore: 0.72,
        avgResponseTime: "2.3 hours",
        topKeyPhrases: [
            { phrase: "customer service", count: 12 },
            { phrase: "product quality", count: 9 },
            { phrase: "delivery time", count: 7 },
            { phrase: "easy to use", count: 6 },
            { phrase: "great experience", count: 5 }
        ],
        criticalCases: [
            { id: "FB-001", customer: "John Smith", issue: "Product defect", waitTime: "48 hours" },
            { id: "FB-002", customer: "Jane Doe", issue: "Billing error", waitTime: "24 hours" },
            { id: "FB-003", customer: "Bob Wilson", issue: "Service outage", waitTime: "12 hours" }
        ],
        generatedAt: new Date().toISOString()
    };

    context.res = {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
        body: stats
    };
};

function getYesterday() {
    const d = new Date(getToday());
    d.setUTCDate(d.getUTCDate() - 1);
    return d.toISOString().split('T')[0];
}

// The day in the time zone of the schedule in logic-daily-analytics.json, like the date in GenerateReport.
// Swedish dates are written yyyy-mm-dd.
function getToday() {
    return new Date().toLocaleDateString('sv-SE', { timeZone: 'Australia/Sydney' });
}
