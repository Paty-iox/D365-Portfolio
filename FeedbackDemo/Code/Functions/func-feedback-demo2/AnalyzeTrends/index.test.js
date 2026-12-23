const analyzeTrends = require('./index');

const { comparePeriods } = analyzeTrends;

/** Statistics for a period. The average confidence is always high, so that a result that uses it is noticed. */
function period(positive, neutral, negative) {
    const totalFeedback = positive + neutral + negative;
    return {
        totalFeedback,
        bySentiment: { positive, neutral, negative },
        byCategory: totalFeedback > 0 ? { product: totalFeedback } : {},
        byPriority: { critical: 0 },
        byLanguage: { english: totalFeedback },
        avgSentimentScore: totalFeedback > 0 ? 0.95 : 0
    };
}

async function call(body) {
    const context = { log: jest.fn(), res: null };
    await analyzeTrends(context, { body });
    return context.res;
}

function messages(entries) {
    return entries.map(({ message }) => message);
}

// The baseline in the function has 42 entries: 25 positive, 10 neutral and 7 negative.
const BASELINE_SHARE = 25 / 42;

describe('AnalyzeTrends Azure Function', () => {
    test('reports the same numbers as unchanged', async () => {
        const { status, body } = await call({ currentStats: period(25, 10, 7) });

        expect(status).toBe(200);
        expect(body.volumeChange).toEqual({ current: 42, previous: 42, change: 0, percentChange: '0.0', trend: 'unchanged' });
        expect(body.sentimentChange).toEqual({ current: BASELINE_SHARE, previous: BASELINE_SHARE, change: '0.00', trend: 'unchanged' });
        expect(messages(body.insights)).toContain('Overall sentiment is unchanged with 60% positive feedback');
    });

    test.each([
        ['more and better', period(44, 10, 1), { change: 13, percentChange: '31.0', trend: 'increasing' }, { current: 0.8, change: '0.20', trend: 'improving' }],
        ['less and worse', period(10, 10, 1), { change: -21, percentChange: '-50.0', trend: 'decreasing' }, { current: 10 / 21, change: '-0.12', trend: 'declining' }]
    ])('reports %s feedback', async (_, currentStats, volumeChange, sentimentChange) => {
        const { body } = await call({ currentStats });

        expect(body.volumeChange).toMatchObject(volumeChange);
        expect(body.sentimentChange).toMatchObject(sentimentChange);
    });

    // Each share rounds to 59 or 60 percent, so only the exact shares give the right answer.
    test.each([
        ['a rise of 0.9 points', [302, 198], { change: '0.01', trend: 'improving' }],
        ['a rise of 0.4 points', [599, 401], { change: '0.00', trend: 'unchanged' }],
        ['a fall of 0.1 points', [297, 203], { change: '0.00', trend: 'unchanged' }],
        ['a fall of 0.9 points', [586, 414], { change: '-0.01', trend: 'declining' }]
    ])('compares the exact shares for %s', async (_, [positive, negative], expected) => {
        const { body } = await call({ currentStats: period(positive, 0, negative) });

        expect(body.sentimentChange).toMatchObject(expected);
    });

    test('takes the sentiment from the counts and not from the confidence', async () => {
        const { body } = await call({ currentStats: period(0, 0, 10) });

        expect(body.sentimentChange).toEqual({ current: 0, previous: BASELINE_SHARE, change: '-0.60', trend: 'declining' });
        expect(messages(body.insights)).toContain('Overall sentiment is declining with 0% positive feedback');
    });

    test('reports a period without feedback', async () => {
        const { status, body } = await call({ currentStats: period(0, 0, 0) });

        expect(status).toBe(200);
        expect(body.volumeChange).toMatchObject({ change: -42, percentChange: '-100.0', trend: 'decreasing' });
        expect(body.sentimentChange).toEqual({ current: null, previous: BASELINE_SHARE, change: null, trend: null });
        expect(messages(body.insights)).toEqual(['No feedback was received in this period']);
    });

    test('gives no percentage for a start from zero', () => {
        const trends = comparePeriods(period(3, 1, 1), period(0, 0, 0));

        expect(trends.volumeChange).toEqual({ current: 5, previous: 0, change: 5, percentChange: null, trend: 'increasing' });
        expect(trends.sentimentChange).toEqual({ current: 0.6, previous: null, change: null, trend: null });
        expect(messages(trends.alerts)).toEqual(['Negative feedback increased from 0 to 1 compared to previous period']);
        expect(messages(trends.insights)).toContain('Overall sentiment stands at 60% positive feedback');
    });

    test('reports two periods without feedback as unchanged', () => {
        const trends = comparePeriods(period(0, 0, 0), period(0, 0, 0));

        expect(trends.volumeChange).toEqual({ current: 0, previous: 0, change: 0, percentChange: '0.0', trend: 'unchanged' });
        expect(trends.alerts).toEqual([]);
    });

    test('warns about a rise in negative feedback', async () => {
        const { body } = await call({ currentStats: period(25, 10, 14) });

        expect(messages(body.alerts)).toEqual(['Negative feedback increased by 100% compared to previous period']);
    });

    test('returns 400 without statistics', async () => {
        expect((await call({})).status).toBe(400);
        expect((await call(undefined)).status).toBe(400);
    });
});
