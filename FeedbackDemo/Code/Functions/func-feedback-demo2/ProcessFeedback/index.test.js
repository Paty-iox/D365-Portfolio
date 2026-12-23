const https = require('https');
const processFeedback = require('./index');
const { FEEDBACK, fakeServices, json, language } = require('../fakeServices');

jest.mock('https');

const GERMAN = language('de', 'German');

async function run() {
    const context = { log: Object.assign(jest.fn(), { error: jest.fn(), warn: jest.fn() }) };
    await processFeedback(context, FEEDBACK);
    return context;
}

function sentMessages(requests) {
    return requests.filter(({ service }) => service === 'topic').map(({ body }) => JSON.parse(body));
}

function stages(message) {
    return JSON.parse(message.processingLog).stages.map(({ name, status }) => `${name}: ${status}`);
}

describe('ProcessFeedback Azure Function', () => {
    beforeEach(() => {
        https.request.mockReset();
    });

    test('sends the analysed feedback to the topic', async () => {
        const requests = fakeServices();

        await run();

        const messages = sentMessages(requests);
        expect(messages).toHaveLength(1);
        expect(messages[0]).toMatchObject({
            ...FEEDBACK,
            detectedLanguage: 'en',
            originalText: FEEDBACK.feedbackText,
            translatedText: null,
            sentimentCategory: 'Negative',
            sentimentCategoryValue: 100000002,
            sentimentScore: 0.95,
            priority: 'Critical',
            priorityValue: 100000003,
            autoResponse: 'Dear customer,\n\nWe are sorry.'
        });
        expect(messages[0]).not.toHaveProperty('pipelineError');
        expect(stages(messages[0])).toEqual([
            'Language Detection: Success', 'Translation: Skipped', 'Sentiment Analysis: Success',
            'Entity Extraction: Success', 'Auto-Response Generation: Success'
        ]);

        const { options, body } = requests.at(-1);
        expect(options).toMatchObject({ hostname: 'sb-feedback-demo.servicebus.windows.net', path: '/feedback-analyzed/messages', method: 'POST' });
        expect(options.headers).toMatchObject({ 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body), sentimentCategory: 'Negative', priority: 'Critical' });
        expect(options.headers.Authorization).toMatch(/^SharedAccessSignature sr=https%3A%2F%2Fsb-feedback-demo\.servicebus\.windows\.net%2Ffeedback-analyzed&sig=/);
    });

    test('names the feedback in the log', async () => {
        fakeServices();

        const context = await run();

        expect(context.log).toHaveBeenCalledWith('Feedback ID:', FEEDBACK.id);
        expect(context.log).toHaveBeenCalledWith('Complete:', FEEDBACK.id, '|', 'Negative', '|', 'Critical');
    });

    describe('when the message cannot be sent', () => {
        // Only the first send fails, so a second message in place of the analysis would get through.
        test.each([
            ['is refused', { status: 503, body: 'busy' }, 'busy'],
            ['loses the connection', { error: 'ECONNRESET' }, 'ECONNRESET'],
            ['gets no answer', { timeout: true }, 'did not answer in time']
        ])('fails the run and sends nothing else when the send %s', async (_, answer, reason) => {
            const requests = fakeServices({ topic: [answer] });

            await expect(run()).rejects.toThrow(reason);

            expect(sentMessages(requests)).toEqual([expect.objectContaining({ sentimentCategory: 'Negative', priority: 'Critical', sentimentScore: 0.95 })]);
        });

        test('uses the same message id when the feedback is delivered again', async () => {
            const requests = fakeServices({ topic: [{ status: 503, body: 'busy' }] });

            await run().catch(() => { /* Service Bus delivers the feedback again */ });
            await run();

            const properties = requests.filter(({ service }) => service === 'topic').map(({ options }) => JSON.parse(options.headers.BrokerProperties));
            expect(properties).toEqual([
                { MessageId: FEEDBACK.id, Label: 'Negative' },
                { MessageId: FEEDBACK.id, Label: 'Negative' }
            ]);
        });
    });

    describe('translation', () => {
        test('analyses the translation of feedback in another language', async () => {
            const requests = fakeServices({ language: GERMAN });

            await run();

            const [message] = sentMessages(requests);
            expect(message).toMatchObject({ originalText: FEEDBACK.feedbackText, translatedText: 'The parcel came late.' });
            expect(stages(message)).toContain('Translation: Success');
            expect(requests.find(({ service }) => service === 'sentiment').body).toContain('The parcel came late.');
        });

        test.each([
            ['refuses the key', { status: 401, body: '{"error":{"code":401000}}' }, 'Translator API returned 401: {"error":{"code":401000}}'],
            ['cannot be reached', { error: 'getaddrinfo ENOTFOUND' }, 'getaddrinfo ENOTFOUND'],
            ['does not answer in time', { timeout: true }, 'Translator API did not answer in time'],
            ['breaks off its answer', { body: '[{"translations":', breaksOff: 'aborted' }, 'aborted'],
            ['returns something other than JSON', { body: '<html></html>' }, expect.stringContaining('JSON')]
        ])('is logged as failed and stays empty when the translator %s', async (_, answer, reason) => {
            const requests = fakeServices({ language: GERMAN, translation: answer });

            await run();

            const [message] = sentMessages(requests);
            expect(message).toMatchObject({ originalText: FEEDBACK.feedbackText, translatedText: null, sentimentCategory: 'Negative' });
            expect(message).not.toHaveProperty('pipelineError');
            expect(JSON.parse(message.processingLog)).toMatchObject({
                successfulStages: 4,
                stages: expect.arrayContaining([expect.objectContaining({ stage: 2, name: 'Translation', status: 'Failed', error: reason })])
            });
            expect(requests.find(({ service }) => service === 'sentiment').body).toContain(FEEDBACK.feedbackText);
        });

        test('leaves room in the processing log when the translator returns a long error page', async () => {
            const requests = fakeServices({ language: GERMAN, translation: { status: 502, body: '<html>'.repeat(1000) } });

            await run();

            // new_processingstages holds 2000 characters
            expect(sentMessages(requests)[0].processingLog.length).toBeLessThan(1500);
        });
    });

    describe('time limits', () => {
        test('every request has one', async () => {
            const requests = fakeServices({ language: GERMAN });

            await run();

            expect(Object.fromEntries(requests.map(({ service, options }) => [service, options.timeout]))).toEqual({
                language: 10000, translation: 10000, sentiment: 10000, keyPhrases: 10000, entities: 10000, reply: 30000, topic: 10000
            });
        });

        test.each([['language'], ['translation'], ['sentiment'], ['keyPhrases'], ['entities'], ['reply']])('the feedback still arrives when the %s request gets no answer', async (service) => {
            const requests = fakeServices({ language: GERMAN, [service]: { timeout: true } });

            await run();

            expect(requests.find((request) => request.service === service).destroy).toHaveBeenCalled();
            expect(sentMessages(requests)).toHaveLength(1);
        });
    });

    describe('when a step of the analysis fails', () => {
        test('uses the word list as long as there is no sentiment', async () => {
            const requests = fakeServices({ sentiment: { status: 503, body: 'down' } });

            await run();

            const [message] = sentMessages(requests);
            expect(message).toMatchObject({ sentimentCategory: 'Neutral', priority: 'Medium', priorityValue: 100000001, pipelineError: 'Cognitive API returned 503: down' });
            expect(stages(message)).toContain('Pipeline Failure: Failed');
        });

        test('keeps a sentiment that was already found', async () => {
            const requests = fakeServices({ entities: { status: 503, body: 'down' } });

            await run();

            const [message] = sentMessages(requests);
            expect(message).toMatchObject({ sentimentCategory: 'Negative', sentimentScore: 0.95, priority: 'Critical', priorityValue: 100000003, pipelineError: 'Cognitive API returned 503: down' });
            expect(message).not.toHaveProperty('autoResponse');
        });
    });

    test.each([
        ['is down', { status: 503, body: 'down' }],
        ['does not answer in time', { timeout: true }],
        ['holds the text back', json({ choices: [{ finish_reason: 'content_filter', message: { role: 'assistant' } }] })]
    ])('replies with the template when OpenAI %s', async (_, answer) => {
        const requests = fakeServices({ reply: answer });

        await run();

        const [message] = sentMessages(requests);
        expect(message.autoResponse).toMatch(/^Dear Test Customer,\n\nThank you for bringing this to our attention\./);
        expect(message).toMatchObject({ sentimentCategory: 'Negative', priority: 'Critical' });
        expect(message).not.toHaveProperty('pipelineError');
    });
});
