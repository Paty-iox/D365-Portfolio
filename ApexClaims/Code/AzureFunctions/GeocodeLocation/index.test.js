const { EventEmitter } = require('events');
const https = require('https');
const geocodeLocation = require('./index');

jest.mock('https');

/** Makes the next Azure Maps request answer with a status and body, break off after the body, or fail with an error. */
function azureMaps({ status = 200, body = '', breaksOff, error, timeout }) {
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

async function call(body) {
    const context = { log: Object.assign(jest.fn(), { error: jest.fn() }), res: null };
    await geocodeLocation(context, { method: 'POST', body });
    return context.res;
}

// ClaimGeocoder reads status 200 with success: false as "this address has no match" and clears the
// claim's coordinates, so a failure must never be reported that way.
describe('GeocodeLocation Azure Function', () => {
    beforeEach(() => {
        https.request.mockReset();
        process.env.AZURE_MAPS_KEY = 'test-key';
    });

    afterEach(() => {
        delete process.env.AZURE_MAPS_KEY;
    });

    test('returns the coordinates of the best match', async () => {
        azureMaps({ body: JSON.stringify({ results: [{ score: 9.5, position: { lat: -37.8136, lon: 144.9631 }, address: { freeformAddress: '1 Collins Street' } }] }) });

        const { status, body } = await call({ address: ' 1 Collins Street ' });

        expect(status).toBe(200);
        expect(body).toEqual({ success: true, latitude: -37.8136, longitude: 144.9631, formattedAddress: '1 Collins Street', confidence: 'High' });
        const options = https.request.mock.calls[0][0];
        expect(options).toMatchObject({ hostname: 'atlas.microsoft.com', timeout: 10000 });
        expect(options.path).toBe('/search/address/json?api-version=1.0&subscription-key=test-key&query=1%20Collins%20Street&limit=1&language=en-US');
    });

    test('reports an address without a match with status 200', async () => {
        azureMaps({ body: JSON.stringify({ results: [] }) });

        const { status, body } = await call({ address: 'Nowhere' });

        expect(status).toBe(200);
        expect(body.success).toBe(false);
        expect(body.error).toBe('No results found');
    });

    test.each([[undefined], [{}], [{ address: '' }], [{ address: '   ' }], [{ address: 42 }]])('returns 400 for %j', async (body) => {
        expect((await call(body)).status).toBe(400);
        expect(https.request).not.toHaveBeenCalled();
    });

    test.each([
        ['refuses the key', { status: 401, body: '{}' }],
        ['has a server error', { status: 503, body: '' }],
        ['returns something other than JSON', { body: '<html></html>' }],
        ['cannot be reached', { error: 'getaddrinfo ENOTFOUND' }],
        ['breaks off its answer', { body: '{"results":', breaksOff: 'aborted' }],
        ['does not answer in time', { timeout: true }]
    ])('returns 500 when Azure Maps %s', async (_, answer) => {
        azureMaps(answer);

        const { status, body } = await call({ address: '1 Collins Street' });

        expect(status).toBe(500);
        expect(body).toEqual({ success: false, error: 'Geocoding service unavailable' });
    });

    test('returns 500 when the key is not configured', async () => {
        delete process.env.AZURE_MAPS_KEY;

        expect((await call({ address: '1 Collins Street' })).status).toBe(500);
    });
});
