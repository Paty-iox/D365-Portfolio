const fetchFeedbackStats = require('../FetchFeedbackStats');
const analyzeTrends = require('../AnalyzeTrends');
const generateReport = require('./index');

// The average confidence is always high here, so that a report that uses it is noticed.
const STATS = {
    totalFeedback: 10,
    bySentiment: { positive: 6, neutral: 3, negative: 1 },
    byPriority: { critical: 0 },
    avgSentimentScore: 0.95,
    topKeyPhrases: [],
    criticalCases: []
};
const NO_FEEDBACK = { totalFeedback: 0, bySentiment: { positive: 0, neutral: 0, negative: 0 }, avgSentimentScore: 0 };

async function call(fn, body) {
    const context = { log: jest.fn(), res: null };
    await fn(context, { body });
    return context.res;
}

/** Returns both reports, the executive summary and the volume tile of the HTML report, and the score for other callers. */
async function report(stats = {}, volumeChange = { trend: 'increasing', percentChange: '25.0' }) {
    const trends = { volumeChange, alerts: [], insights: [], recommendations: [] };
    const { body } = await call(generateReport, { stats: { ...STATS, ...stats }, trends });
    return read(body);
}

function read({ htmlReport, teamsSummary, executiveSummary }) {
    const html = htmlReport.slice(htmlReport.indexOf('<body>'));
    const plain = (text) => text.replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').trim();
    const [, tileClass, tileText] = html.match(/Total Feedback<\/div>\s*<div class="metric-change ?(\w*)">([^<]*)</);
    return {
        html,
        teams: teamsSummary,
        score: executiveSummary.sentimentScore,
        summary: plain(html.match(/Executive Summary<\/h2>([\s\S]*?)<\/p>/)[1]),
        tile: { class: tileClass, text: tileText.trim() }
    };
}

describe('GenerateReport Azure Function', () => {
    afterEach(() => {
        jest.useRealTimers();
    });

    test.each([
        [10, 'positive'],
        [7, 'positive'],
        [6, 'moderate'],
        [4, 'moderate'],
        [3, 'concerning'],
        [0, 'concerning']
    ])('reads %i positive entries out of 10 as %s', async (positive, label) => {
        const { summary, score } = await report({ bySentiment: { positive, neutral: 0, negative: 10 - positive } });

        expect(summary).toContain(`Overall sentiment remains ${label} with a ${positive * 10}% favorability score.`);
        expect(score).toBe(positive / 10);
    });

    test.each([
        ['an increase', { trend: 'increasing', percentChange: '11.9' }, 'a 11.9% increase compared to the previous period', { class: 'positive', text: '+11.9%' }],
        ['a decrease', { trend: 'decreasing', percentChange: '-10.0' }, 'a 10% decrease compared to the previous period', { class: 'negative', text: '-10.0%' }],
        ['no change', { trend: 'unchanged', percentChange: '0.0' }, 'no change compared to the previous period', { class: '', text: '0.0%' }],
        ['a start from zero', { trend: 'increasing', percentChange: null }, 'an increase from zero in the previous period', { class: 'positive', text: 'from 0' }]
    ])('describes %s in both reports', async (_, volumeChange, expected, tile) => {
        const result = await report({}, volumeChange);

        expect(result.summary).toContain(`received 10 customer feedback submissions, representing ${expected}.`);
        expect(result.teams).toContain(`received 10 customer feedback submissions, representing ${expected}.`);
        expect(result.tile).toEqual(tile);
    });

    test('reports a day without feedback', async () => {
        const { html, teams, summary, score } = await report(NO_FEEDBACK, { trend: 'unchanged', percentChange: '0.0' });

        expect(html + teams).not.toMatch(/NaN|Infinity|null|undefined/);
        expect(summary).toBe('During the reporting period, the organization received 0 customer feedback submissions, ' +
            'representing no change compared to the previous period. No critical cases are pending.');
        expect(html).toContain('Positive: 0 (0%)');
        expect(teams).toContain('- Negative: 0 (0%)');
        expect(score).toBeNull();
    });

    test.each([
        ['8:00 in summer', '2026-12-23T21:00:00Z', 'Thursday December 24, 2026', 'Report Date: December 24 2026'],
        ['8:00 in winter', '2026-06-30T22:00:00Z', 'Wednesday July 1, 2026', 'Report Date: July 1 2026'],
        ['23:30 in winter', '2026-07-01T13:30:00Z', 'Wednesday July 1, 2026', 'Report Date: July 1 2026']
    ])('carries the date in Sydney at %s', async (_, now, reportDate, footer) => {
        jest.useFakeTimers({ now: new Date(now) });

        const { html, teams } = await report();

        for (const text of [html, teams]) {
            expect(text).toContain(reportDate);
            expect(text).toContain(footer);
        }
    });

    test('gives the same share of positive feedback everywhere', async () => {
        const stats = (await call(fetchFeedbackStats, {})).body;
        const trends = (await call(analyzeTrends, { currentStats: stats })).body;
        const { html, teams, summary, score } = read((await call(generateReport, { stats, trends })).body);

        expect(summary).toContain('with a 60% favorability score');
        expect(html).toContain('Positive: 28 (60%)');
        expect(html).toContain('with 60% positive feedback');
        expect(teams).toContain('- Positive: 28 (60%)');
        expect(score).toBe(0.6);
    });

    test('escapes text from customers', async () => {
        const { html } = await report({ criticalCases: [{ id: 'FB-1', customer: '<b>Test</b>', issue: 'a & b', waitTime: '1 hour' }] });

        expect(html).toContain('<td>&lt;b&gt;Test&lt;/b&gt;</td>');
        expect(html).toContain('<td>a &amp; b</td>');
    });

    test('returns 400 without statistics or trends', async () => {
        expect((await call(generateReport, undefined)).status).toBe(400);
        expect((await call(generateReport, { trends: {} })).status).toBe(400);
        expect((await call(generateReport, { stats: STATS })).status).toBe(400);
    });
});
