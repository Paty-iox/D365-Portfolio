const { EventEmitter } = require('events');
const https = require('https');
const weatherLookup = require('./index');

jest.mock('https');

const DAY = {
    daily: {
        time: ['2026-03-09'],
        temperature_2m_max: [21.2],
        temperature_2m_min: [14.6],
        precipitation_sum: [17.2],
        windspeed_10m_max: [21.1],
        weathercode: [65]
    }
};

/** Makes the next Open-Meteo request answer with a status and body, break off after the body, or fail with an error. */
function openMeteo({ status = 200, body = '', breaksOff, error, timeout }) {
    https.request.mockImplementation((options, onResponse) => {
        const request = new EventEmitter();
        request.destroy = jest.fn();
        request.end = () => {
            if (error) { request.emit('error', new Error(error)); return; }
            if (timeout) { request.emit('timeout'); return; }
            const response = new EventEmitter();
            response.statusCode = status;
            onResponse(response);
            response.emit('data', body);
            if (breaksOff) Promise.resolve().then(() => response.emit('error', new Error(breaksOff)));
            else response.emit('end');
        };
        return request;
    });
}

async function call(body, method = 'POST') {
    const context = { log: Object.assign(jest.fn(), { error: jest.fn() }), res: null };
    await weatherLookup(context, { method, body });
    return { status: context.res.status, body: context.res.body && JSON.parse(context.res.body), context };
}

describe('WeatherLookup Azure Function', () => {
    const request = { latitude: -33.8688, longitude: 151.2093, date: '2026-03-09' };

    beforeEach(() => {
        https.request.mockReset();
        jest.useFakeTimers({ now: new Date('2026-12-23T00:30:00Z') });
    });

    afterEach(() => {
        jest.useRealTimers();
    });

    test('returns the weather for a place and date', async () => {
        openMeteo({ body: JSON.stringify(DAY) });

        const { status, body } = await call(request);

        expect(status).toBe(200);
        expect(body.success).toBe(true);
        expect(body.conditions).toBe('Heavy Rain, High: 70 degF (21 degC), Low: 58 degF (15 degC), Wind: 13 mph, Precip: 0.68 in');
        const options = https.request.mock.calls[0][0];
        expect(options).toMatchObject({ hostname: 'archive-api.open-meteo.com', timeout: 10000 });
        expect(options.path).toBe('/v1/archive?latitude=-33.8688&longitude=151.2093&start_date=2026-03-09&end_date=2026-03-09' +
            '&daily=temperature_2m_max%2Ctemperature_2m_min%2Cprecipitation_sum%2Cwindspeed_10m_max%2Cweathercode&timezone=auto');
    });

    test('reports a dry and calm day as zero', async () => {
        openMeteo({ body: JSON.stringify({ daily: { ...DAY.daily, precipitation_sum: [0], windspeed_10m_max: [0], weathercode: [0] } }) });

        const { body } = await call(request);

        expect(body.conditions).toBe('Clear Sky, High: 70 degF (21 degC), Low: 58 degF (15 degC), Wind: 0 mph, Precip: 0.00 in');
        expect(body.details).toMatchObject({ precipitationMm: 0, precipitationIn: 0, windSpeedKmh: 0, windSpeedMph: 0 });
    });

    test.each([
        ['empty', { precipitation_sum: [null], windspeed_10m_max: [null], weathercode: [null] }],
        ['absent', { precipitation_sum: undefined, windspeed_10m_max: undefined, weathercode: undefined }],
        ['an empty list', { precipitation_sum: [], windspeed_10m_max: [], weathercode: [] }]
    ])('does not report missing rain and wind as zero when they are %s', async (_, change) => {
        openMeteo({ body: JSON.stringify({ daily: { ...DAY.daily, ...change } }) });

        const { body } = await call(request);

        expect(body.conditions).toBe('Unknown, High: 70 degF (21 degC), Low: 58 degF (15 degC), Wind: not available, Precip: not available');
        expect(body.details).toMatchObject({ weatherCode: null, precipitationMm: null, precipitationIn: null, windSpeedKmh: null, windSpeedMph: null });
    });

    test('reads the date from an ISO timestamp', async () => {
        openMeteo({ body: JSON.stringify(DAY) });

        await call({ ...request, date: '2026-03-09T22:30:00Z' });

        expect(https.request.mock.calls[0][0].path).toContain('start_date=2026-03-09');
    });

    test('accepts today in UTC', async () => {
        openMeteo({ body: JSON.stringify(DAY) });

        expect((await call({ ...request, date: '2026-12-23' })).status).toBe(200);
    });

    test.each([
        ['latitude is missing', { latitude: undefined }],
        ['longitude is missing', { longitude: undefined }],
        ['date is missing', { date: undefined }],
        ['latitude is null', { latitude: null }],
        ['latitude is out of range', { latitude: 91 }],
        ['longitude is out of range', { longitude: -181 }],
        ['longitude is not a number', { longitude: 'east' }],
        ['date is not a date', { date: 'yesterday' }],
        ['date is not text', { date: 20260309 }],
        ['date is in the future', { date: '2026-12-24' }]
    ])('returns 400 when %s', async (_, change) => {
        const { status, body } = await call({ ...request, ...change });

        expect(status).toBe(400);
        expect(body.success).toBe(false);
        expect(https.request).not.toHaveBeenCalled();
    });

    test.each([
        ['the archive has no reading for the day', { body: JSON.stringify({ daily: { time: ['2026-03-09'], temperature_2m_max: [null], temperature_2m_min: [null] } }) }],
        ['the archive returns no days', { body: JSON.stringify({ daily: { time: [] } }) }],
        ['only one temperature is known', { body: JSON.stringify({ daily: { ...DAY.daily, temperature_2m_min: undefined } }) }],
        ['the archive does not cover the date', { status: 400, body: JSON.stringify({ error: true, reason: "Parameter 'start_date' is out of allowed range from 1940-01-01 to 2026-12-23" }) }]
    ])('reports no data with status 200 when %s', async (_, answer) => {
        openMeteo(answer);

        const { status, body } = await call(request);

        expect(status).toBe(200);
        expect(body).toEqual({ success: false, conditions: null, error: 'Weather data not available for the specified date' });
    });

    test.each([
        ['is rate limiting', { status: 429, body: JSON.stringify({ error: true, reason: 'Hourly API request limit exceeded' }) }, 'Hourly API request limit exceeded'],
        ['has a server error', { status: 502, body: '<html>Bad gateway</html>' }, 'API returned status 502'],
        ['returns something other than JSON', { body: '<html></html>' }, 'Failed to parse API response'],
        ['does not know a parameter', { status: 400, body: JSON.stringify({ error: true, reason: 'Cannot initialize ForecastVariableDaily from invalid String value' }) }, 'Cannot initialize'],
        ['refuses the request without a reason', { status: 400, body: '<html>Bad request</html>' }, 'API returned status 400'],
        ['cannot be reached', { error: 'getaddrinfo ENOTFOUND' }, 'getaddrinfo ENOTFOUND'],
        ['breaks off its answer', { body: '{"daily":', breaksOff: 'aborted' }, 'API response broke off: aborted'],
        ['does not answer in time', { timeout: true }, 'API request timed out']
    ])('returns 500 and logs the detail when Open-Meteo %s', async (_, answer, detail) => {
        openMeteo(answer);

        const { status, body, context } = await call(request);

        expect(status).toBe(500);
        expect(body).toEqual({ success: false, conditions: null, error: 'Weather service unavailable' });
        expect(context.log.error).toHaveBeenCalledWith(expect.stringContaining(detail));
    });

    test('keeps the place and date of the claim out of the log', async () => {
        openMeteo({ body: JSON.stringify(DAY) });

        const { context } = await call(request);

        const log = JSON.stringify(context.log.mock.calls);
        expect(log).not.toMatch(/33\.8688|151\.2093|2026-03-09/);
    });

    test('answers a CORS preflight without calling Open-Meteo', async () => {
        const { status } = await call(undefined, 'OPTIONS');

        expect(status).toBe(204);
        expect(https.request).not.toHaveBeenCalled();
    });
});
