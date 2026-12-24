// Stands in for the services that ProcessFeedback calls. Only for tests that mock 'https'.
const { EventEmitter } = require('events');
const https = require('https');
const { PassThrough } = require('stream');

const FEEDBACK = {
    id: '11111111-2222-3333-4444-555555555555',
    customerName: 'Test Customer',
    customerEmail: 'customer@example.com',
    feedbackText: 'The parcel came late and nobody called me back.',
    category: 'Service',
    submittedOn: '2026-12-23T01:30:00Z'
};

const SETTINGS = {
    COGNITIVE_ENDPOINT: 'https://cognitive.example.com',
    COGNITIVE_KEY: 'test-key',
    OPENAI_ENDPOINT: 'https://openai.example.com',
    OPENAI_KEY: 'test-key',
    OPENAI_DEPLOYMENT: 'reply-model',
    'sb-feedback-demo_RootManageSharedAccessKey_SERVICEBUS': 'SharedAccessKey=test-key'
};

const PATHS = {
    language: '/languages',
    translation: '/translate',
    sentiment: '/sentiment',
    keyPhrases: '/keyPhrases',
    entities: '/entities/',
    reply: '/chat/completions',
    topic: '/feedback-analyzed/messages'
};

function json(body) {
    return { status: 200, body: JSON.stringify(body) };
}

function language(code, name, confidenceScore = 0.99) {
    return json({ documents: [{ detectedLanguage: { iso6391Name: code, name, confidenceScore } }] });
}

function reply(content, finish_reason = 'stop') {
    return json({ choices: [{ finish_reason, message: { role: 'assistant', content } }] });
}

// Angry feedback in English
const ANSWERS = {
    language: language('en', 'English'),
    translation: json([{ translations: [{ text: 'The parcel came late.' }] }]),
    sentiment: json({ documents: [{ sentiment: 'negative', confidenceScores: { positive: 0.01, neutral: 0.04, negative: 0.95 } }] }),
    keyPhrases: json({ documents: [{ keyPhrases: ['parcel'] }] }),
    entities: json({ documents: [{ entities: [{ text: 'parcel', category: 'Product', confidenceScore: 0.8 }] }] }),
    reply: reply('Dear customer,\n\nWe are sorry.'),
    topic: { status: 201, body: '' }
};

/**
 * Answers each request and returns the list of requests, which grows during the run.
 * The changes name a service and what it does instead: { status, body }, { body, breaksOff }, { error, code },
 * { silent } or { trickles }. A list is for the first calls only. After it the service answers as usual.
 * A request that was given up has the time in givenUpAfter, in milliseconds.
 */
function fakeServices(changes = {}) {
    Object.assign(process.env, SETTINGS);
    const answers = { ...ANSWERS, ...changes };
    const requests = [];

    https.request.mockImplementation((options, onResponse) => {
        const service = Object.keys(PATHS).find((name) => options.path.includes(PATHS[name]));
        const request = Object.assign(new EventEmitter(), { service, options, body: '' });
        const start = Date.now();
        let trickle;
        request.destroy = () => { request.givenUpAfter = Date.now() - start; clearInterval(trickle); };
        request.write = (chunk) => { request.body += chunk; };
        request.end = () => setImmediate(() => {
            const answer = (Array.isArray(answers[service]) ? answers[service].shift() : answers[service]) || ANSWERS[service];
            if (answer.silent) return;
            if ('error' in answer) {
                request.emit('error', Object.assign(new Error(answer.error), { code: answer.code }));
                request.emit('close');
                return;
            }
            const response = Object.assign(new PassThrough(), { statusCode: answer.status || 200 });
            response.on('close', () => request.emit('close'));
            onResponse(response);
            if (answer.trickles) { trickle = setInterval(() => response.write(' '), 1000); return; }
            // Byte by byte, so that a character can arrive in parts
            for (const byte of Buffer.from(answer.body)) response.write(Buffer.of(byte));
            if (answer.breaksOff) response.destroy(new Error(answer.breaksOff));
            else response.end();
        });
        requests.push(request);
        return request;
    });

    return requests;
}

module.exports = { FEEDBACK, fakeServices, json, language, reply };
