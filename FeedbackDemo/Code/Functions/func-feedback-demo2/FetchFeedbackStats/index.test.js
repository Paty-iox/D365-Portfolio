const fetchFeedbackStats = require('./index');

async function dateRange(body) {
    const context = { log: jest.fn(), res: null };
    await fetchFeedbackStats(context, { body });
    return context.res.body.dateRange;
}

describe('FetchFeedbackStats Azure Function', () => {
    afterEach(() => {
        jest.useRealTimers();
    });

    // The daily Logic App sends no dates
    test.each([
        ['at 8:00 in summer', '2026-12-23T21:00:00Z', '2026-12-23', '2026-12-24'],
        ['at 8:00 in winter', '2026-06-30T22:00:00Z', '2026-06-30', '2026-07-01'],
        ['at 8:00 on New Year\'s Day', '2026-12-31T21:00:00Z', '2026-12-31', '2027-01-01'],
        ['at 0:30 on the day after the clocks go forward', '2026-10-04T13:30:00Z', '2026-10-04', '2026-10-05']
    ])('covers yesterday and today in Sydney %s', async (_, now, start, end) => {
        jest.useFakeTimers({ now: new Date(now) });

        expect(await dateRange({})).toEqual({ start, end });
    });

    test('uses the dates of the request', async () => {
        expect(await dateRange({ startDate: '2026-11-01', endDate: '2026-11-30' })).toEqual({ start: '2026-11-01', end: '2026-11-30' });
    });
});
