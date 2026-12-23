const https = require('https');

const OPEN_METEO_HOST = 'archive-api.open-meteo.com';
const API_TIMEOUT_MS = 10000;

const WEATHER_CODES = {
    0: 'Clear Sky', 1: 'Mainly Clear', 2: 'Partly Cloudy', 3: 'Overcast',
    45: 'Foggy', 48: 'Depositing Rime Fog',
    51: 'Light Drizzle', 53: 'Moderate Drizzle', 55: 'Dense Drizzle',
    56: 'Light Freezing Drizzle', 57: 'Dense Freezing Drizzle',
    61: 'Slight Rain', 63: 'Moderate Rain', 65: 'Heavy Rain',
    66: 'Light Freezing Rain', 67: 'Heavy Freezing Rain',
    71: 'Slight Snow', 73: 'Moderate Snow', 75: 'Heavy Snow', 77: 'Snow Grains',
    80: 'Slight Rain Showers', 81: 'Moderate Rain Showers', 82: 'Violent Rain Showers',
    85: 'Slight Snow Showers', 86: 'Heavy Snow Showers',
    95: 'Thunderstorm', 96: 'Thunderstorm with Slight Hail', 99: 'Thunderstorm with Heavy Hail'
};

function celsiusToFahrenheit(c) { return Math.round(c * 9 / 5 + 32); }
function kmhToMph(kmh) { return Math.round(kmh * 0.621371); }
function mmToInches(mm) { return (mm * 0.0393701).toFixed(2); }
function getWeatherDescription(code) { return WEATHER_CODES[code] || 'Unknown'; }
function firstValue(values) { return values?.[0] ?? null; }

function parseDate(dateInput) {
    if (!dateInput) return { valid: false, error: 'Date is required' };
    if (typeof dateInput !== 'string') return { valid: false, error: 'Date must be in YYYY-MM-DD format' };

    let dateStr = dateInput.includes('T') ? dateInput.split('T')[0] : dateInput;
    if (!/^\d{4}-\d{2}-\d{2}$/.test(dateStr)) return { valid: false, error: 'Date must be in YYYY-MM-DD format' };

    const date = new Date(dateStr + 'T00:00:00Z');
    if (isNaN(date.getTime())) return { valid: false, error: 'Invalid date' };

    const today = new Date();
    today.setUTCHours(0, 0, 0, 0);
    if (new Date(dateStr + 'T00:00:00Z') > today) {
        return { valid: false, error: 'Date cannot be in the future. Historical weather API only supports past dates.' };
    }

    return { valid: true, date: dateStr };
}

function validateCoordinates(latitude, longitude) {
    if (latitude === undefined || latitude === null) return { valid: false, error: 'Latitude is required' };
    if (longitude === undefined || longitude === null) return { valid: false, error: 'Longitude is required' };

    const lat = parseFloat(latitude);
    const lon = parseFloat(longitude);

    if (isNaN(lat) || lat < -90 || lat > 90) return { valid: false, error: 'Latitude must be between -90 and 90' };
    if (isNaN(lon) || lon < -180 || lon > 180) return { valid: false, error: 'Longitude must be between -180 and 180' };

    return { valid: true, latitude: lat, longitude: lon };
}

function callOpenMeteoApi(latitude, longitude, date) {
    return new Promise((resolve, reject) => {
        const params = new URLSearchParams({
            latitude: latitude.toString(),
            longitude: longitude.toString(),
            start_date: date,
            end_date: date,
            daily: 'temperature_2m_max,temperature_2m_min,precipitation_sum,windspeed_10m_max,weathercode',
            timezone: 'auto'
        });

        const options = {
            hostname: OPEN_METEO_HOST,
            port: 443,
            path: `/v1/archive?${params.toString()}`,
            method: 'GET',
            timeout: API_TIMEOUT_MS
        };

        const req = https.request(options, (res) => {
            let data = '';
            res.on('error', (e) => reject(new Error(`API response broke off: ${e.message}`)));
            res.on('data', (chunk) => { data += chunk; });
            res.on('end', () => {
                let json = null;
                try { json = JSON.parse(data); } catch (e) { /* reported below */ }

                if (res.statusCode !== 200) {
                    reject(new Error((json && json.reason) || `API returned status ${res.statusCode}`));
                } else if (!json) {
                    reject(new Error('Failed to parse API response'));
                } else {
                    resolve(json);
                }
            });
        });

        req.on('error', (e) => reject(new Error(`API request failed: ${e.message}`)));
        req.on('timeout', () => { req.destroy(); reject(new Error('API request timed out')); });
        req.end();
    });
}

// A day without temperatures counts as no data. Rain and wind can be missing on their own, and are never reported as 0.
function buildConditionsSummary(weatherData) {
    const daily = weatherData.daily;
    if (!daily || !daily.time || daily.time.length === 0) return null;

    const weatherCode = firstValue(daily.weathercode);
    const tempMaxC = firstValue(daily.temperature_2m_max);
    const tempMinC = firstValue(daily.temperature_2m_min);
    const precipMm = firstValue(daily.precipitation_sum);
    const windKmh = firstValue(daily.windspeed_10m_max);

    if (tempMaxC === null || tempMinC === null) return null;

    const weatherDescription = getWeatherDescription(weatherCode);
    const tempMaxF = celsiusToFahrenheit(tempMaxC);
    const tempMinF = celsiusToFahrenheit(tempMinC);
    const windMph = windKmh === null ? null : kmhToMph(windKmh);
    const precipIn = precipMm === null ? null : mmToInches(precipMm);

    const details = {
        weatherCode, weatherDescription,
        temperatureMaxC: Math.round(tempMaxC), temperatureMinC: Math.round(tempMinC),
        temperatureMaxF: tempMaxF, temperatureMinF: tempMinF,
        precipitationMm: precipMm === null ? null : Math.round(precipMm * 10) / 10,
        precipitationIn: precipIn === null ? null : parseFloat(precipIn),
        windSpeedKmh: windKmh === null ? null : Math.round(windKmh),
        windSpeedMph: windMph
    };

    const wind = windMph === null ? 'not available' : `${windMph} mph`;
    const precip = precipIn === null ? 'not available' : `${precipIn} in`;
    const summary = `${weatherDescription}, High: ${tempMaxF} degF (${Math.round(tempMaxC)} degC), Low: ${tempMinF} degF (${Math.round(tempMinC)} degC), Wind: ${wind}, Precip: ${precip}`;

    return { conditions: summary, details };
}

// success: false with status 200 means there is no weather for that place and date.
// Every failure is an HTTP error, so callers can tell it apart and try again.
module.exports = async function (context, req) {
    context.log('WeatherLookup request');

    const headers = {
        'Content-Type': 'application/json',
        'Access-Control-Allow-Origin': '*',
        'Access-Control-Allow-Methods': 'POST, OPTIONS',
        'Access-Control-Allow-Headers': 'Content-Type, x-functions-key'
    };

    if (req.method === 'OPTIONS') {
        context.res = { status: 204, headers, body: '' };
        return;
    }

    const noData = { status: 200, headers, body: JSON.stringify({ success: false, conditions: null, error: 'Weather data not available for the specified date' }) };

    try {
        const body = req.body || {};
        const { latitude, longitude, date } = body;

        if (latitude === undefined || longitude === undefined || !date) {
            context.res = { status: 400, headers, body: JSON.stringify({ success: false, error: 'latitude, longitude, and date are required' }) };
            return;
        }

        const coordValidation = validateCoordinates(latitude, longitude);
        if (!coordValidation.valid) {
            context.res = { status: 400, headers, body: JSON.stringify({ success: false, error: coordValidation.error }) };
            return;
        }

        const dateValidation = parseDate(date);
        if (!dateValidation.valid) {
            context.res = { status: 400, headers, body: JSON.stringify({ success: false, error: dateValidation.error }) };
            return;
        }

        const weatherData = await callOpenMeteoApi(coordValidation.latitude, coordValidation.longitude, dateValidation.date);
        const result = buildConditionsSummary(weatherData);

        if (!result) {
            context.res = noData;
            return;
        }

        context.res = { status: 200, headers, body: JSON.stringify({ success: true, conditions: result.conditions, details: result.details }) };

    } catch (error) {
        context.log.error(`WeatherLookup error: ${error.message}`);

        // The archive gives this reason for a date it does not cover. Everything else is a failure.
        const isOutsideArchive = /out of allowed range/i.test(error.message);
        context.res = isOutsideArchive
            ? noData
            : { status: 500, headers, body: JSON.stringify({ success: false, conditions: null, error: 'Weather service unavailable' }) };
    }
};
