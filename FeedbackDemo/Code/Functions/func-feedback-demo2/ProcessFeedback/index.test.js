const https = require('https');
const processFeedback = require('./index');
const template = require('../../../Infrastructure/arm-template.json');
const { FEEDBACK, fakeServices, json, language, reply } = require('../fakeServices');

jest.mock('https');

const GERMAN = language('de', 'German');

// Text Analytics answers with status 200 also when it refuses the text.
const refusal = (error) => json({ documents: [], errors: [{ id: '1', error }] });

async function run(feedback = FEEDBACK) {
    const context = { log: Object.assign(jest.fn(), { error: jest.fn(), warn: jest.fn() }) };
    // The clock runs for two minutes, so every time limit passes.
    const [{ reason }] = await Promise.allSettled([processFeedback(context, feedback), jest.advanceTimersByTimeAsync(120000)]);
    if (reason) throw reason;
    return context;
}

function sentMessages(requests) {
    return requests.filter(({ service }) => service === 'topic').map(({ body }) => JSON.parse(body));
}

function stages(message) {
    return JSON.parse(message.processingLog).stages.map(({ name, status }) => `${name}: ${status}`);
}

function stage(message, stageName) {
    return JSON.parse(message.processingLog).stages.find(({ name }) => name === stageName);
}

describe('ProcessFeedback Azure Function', () => {
    beforeEach(() => {
        https.request.mockReset();
        jest.useFakeTimers();
    });

    afterEach(() => {
        jest.useRealTimers();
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
            keyPhrases: 'parcel',
            entities: '{"Product":[{"text":"parcel","confidence":0.8,"subcategory":null}]}',
            entitySummary: 'Products: parcel',
            autoResponse: 'Dear customer,\n\nWe are sorry.'
        });
        expect(messages[0]).not.toHaveProperty('pipelineError');
        expect(stages(messages[0])).toEqual([
            'Language Detection: Success', 'Translation: Skipped', 'Sentiment Analysis: Success',
            'Key Phrase Extraction: Success', 'Entity Extraction: Success', 'Auto-Response Generation: Success'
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

    test('keeps a character whole that arrives in parts', async () => {
        const requests = fakeServices({ language: GERMAN, translation: json([{ translations: [{ text: 'The café was closed.' }] }]) });

        await run();

        expect(sentMessages(requests)[0].translatedText).toBe('The café was closed.');
    });

    describe('when the message cannot be sent', () => {
        // Only the first send fails, so a second message in place of the analysis would get through.
        test.each([
            ['is refused', { status: 503, body: 'busy' }, 'busy'],
            ['loses the connection', { error: 'ECONNRESET' }, 'ECONNRESET'],
            ['gets no answer', { silent: true }, 'did not answer in time']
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

    describe('when there is no text', () => {
        test.each([['is missing', undefined], ['is null', null], ['is a number', 5]])('fails the run before the first request when it %s', async (_, feedbackText) => {
            const requests = fakeServices();

            await expect(run(JSON.stringify({ ...FEEDBACK, feedbackText }))).rejects.toThrow('The message has no text in feedbackText');

            expect(requests).toEqual([]);
        });

        test('sends feedback with an empty text to the topic', async () => {
            const requests = fakeServices({ language: refusal({ code: 'InvalidArgument', message: 'Document text is empty.' }) });

            await run({ ...FEEDBACK, feedbackText: '' });

            expect(sentMessages(requests)).toEqual([expect.objectContaining({ feedbackText: '', sentimentCategory: 'Neutral', priority: 'Medium' })]);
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
            ['zh_chs', 'zh-Hans'], ['zh_cht', 'zh-Hant'], ['no', 'nb'], ['tl', 'fil'], ['dgo', 'doi'], ['de', 'de']
        ])('asks for a translation of feedback in %s with the code %s', async (detected, expected) => {
            const requests = fakeServices({ language: language(detected, 'Name of the language') });

            await run();

            const { searchParams } = new URL(requests.find(({ service }) => service === 'translation').options.path, 'https://translator.example.com');
            expect(searchParams.get('from')).toBe(expected);
        });

        test.each([
            ['en', 0.4, 'Already in English'],
            ['nl', 0.5, 'Language not certain'],
            ['(Unknown)', 0, 'Language not certain']
        ])('is skipped for the language %s with the confidence %d, and the log says "%s"', async (code, confidence, reason) => {
            const requests = fakeServices({ language: language(code, 'Name of the language', confidence) });

            await run();

            expect(requests.map(({ service }) => service)).not.toContain('translation');
            expect(stage(sentMessages(requests)[0], 'Translation')).toMatchObject({ status: 'Skipped', result: { reason } });
        });

        test.each([
            ['refuses the key', { status: 401, body: '{"error":{"code":401000}}' }, 'Translator API returned 401: {"error":{"code":401000}}'],
            ['has an unknown address', { error: 'getaddrinfo ENOTFOUND' }, 'getaddrinfo ENOTFOUND'],
            ['cannot be reached at any address', { error: '', code: 'ECONNREFUSED' }, 'Translator API cannot be reached: ECONNREFUSED'],
            ['does not answer in time', { silent: true }, 'Translator API did not answer in time'],
            ['breaks off its answer', { body: '[{"translations":', breaksOff: 'aborted' }, 'aborted'],
            ['returns something other than JSON', { body: '<html></html>' }, expect.stringContaining('JSON')]
        ])('is logged as failed and stays empty when the translator %s', async (_, answer, reason) => {
            const requests = fakeServices({ language: GERMAN, translation: answer });

            await run();

            const [message] = sentMessages(requests);
            expect(message).toMatchObject({ originalText: FEEDBACK.feedbackText, translatedText: null, sentimentCategory: 'Negative' });
            expect(message).not.toHaveProperty('pipelineError');
            expect(JSON.parse(message.processingLog)).toMatchObject({
                totalStages: 6,
                successfulStages: 5,
                stages: expect.arrayContaining([expect.objectContaining({ stage: 2, name: 'Translation', status: 'Failed', error: reason })])
            });
            expect(requests.find(({ service }) => service === 'sentiment').body).toContain(FEEDBACK.feedbackText);
        });
    });

    // Text Analytics refuses a text in a language that the feature does not support.
    describe('language of the analysed text', () => {
        const documents = (requests) => ['sentiment', 'keyPhrases', 'entities']
            .map((name) => JSON.parse(requests.find(({ service }) => service === name).body).documents[0]);

        test('is English for a translation', async () => {
            const requests = fakeServices({ language: GERMAN });

            await run();

            expect(documents(requests)).toEqual(Array(3).fill({ id: '1', language: 'en', text: 'The parcel came late.' }));
        });

        test.each([
            ['de', 'de', 'de'],
            ['zh_chs', 'zh-hans', 'zh-hans'],
            ['zh_cht', 'zh-hant', 'zh-hant'],
            ['kmr', 'ku', 'ku'],
            ['tl', 'fil', 'en'],
            ['be', 'be', 'en'],
            ['mt', 'en', 'en']
        ])('for %s without a translation is %s for the sentiment and the key phrases, and %s for the entities', async (detected, expected, expectedForEntities) => {
            const requests = fakeServices({ language: language(detected, 'Name of the language'), translation: { status: 503, body: 'down' } });

            await run();

            expect(documents(requests)).toEqual([expected, expected, expectedForEntities].map((code) => ({ id: '1', language: code, text: FEEDBACK.feedbackText })));
        });

        test.each([['nl', 0.5, 'nl'], ['(Unknown)', 0, 'en']])('for %s with the confidence %d is %s', async (detected, confidence, expected) => {
            const requests = fakeServices({ language: language(detected, 'Name of the language', confidence) });

            await run();

            expect(documents(requests).map((document) => document.language)).toEqual([expected, expected, expected]);
        });
    });

    describe('rating', () => {
        const CATEGORIES = { Positive: 100000000, Neutral: 100000001, Negative: 100000002 };
        const PRIORITIES = { Low: 100000000, Medium: 100000001, High: 100000002, Critical: 100000003 };
        const TEMPLATES = { Positive: 'your wonderful feedback', Neutral: 'taking the time to share your feedback', Negative: 'bringing this to our attention' };

        const sentiment = (name, positive, negative) => {
            const neutral = Number((1 - positive - negative).toFixed(2));
            return json({ documents: [{ sentiment: name, confidenceScores: { positive, neutral, negative } }] });
        };

        test.each([
            ['positive', 0.81, 0.1, 'Positive', 0.81, 'Low'],
            ['positive', 0.8, 0.1, 'Positive', 0.8, 'Medium'],
            ['neutral', 0.1, 0.1, 'Neutral', 0.8, 'Medium'],
            ['negative', 0.1, 0.7, 'Negative', 0.7, 'High'],
            ['negative', 0.1, 0.71, 'Negative', 0.71, 'Critical'],
            ['mixed', 0.47, 0.52, 'Negative', 0.52, 'High'],
            ['mixed', 0.52, 0.47, 'Positive', 0.52, 'Medium'],
            ['mixed', 0.5, 0.5, 'Negative', 0.5, 'High'],
            ['mixed', 0.1, 0.85, 'Negative', 0.85, 'High'],
            ['mixed', 0.85, 0.1, 'Positive', 0.85, 'Medium']
        ])('of %s feedback with the scores %d positive and %d negative is %s, %d, %s', async (name, positive, negative, category, score, priority) => {
            const requests = fakeServices({ sentiment: sentiment(name, positive, negative) });

            await run();

            expect(sentMessages(requests)).toEqual([expect.objectContaining({
                sentimentCategory: category, sentimentCategoryValue: CATEGORIES[category], sentimentScore: score,
                priority, priorityValue: PRIORITIES[priority]
            })]);
            // The subscription for the alert reads the label.
            expect(JSON.parse(requests.at(-1).options.headers.BrokerProperties).Label).toBe(category);
        });

        test.each([
            ['positive', 0.8, 0.1, 'Positive'],
            ['neutral', 0.1, 0.1, 'Neutral'],
            ['negative', 0.1, 0.8, 'Negative'],
            ['mixed', 0.52, 0.47, 'Neutral'],
            ['mixed', 0.47, 0.52, 'Negative']
        ])('of %s feedback with the scores %d positive and %d negative leads to the %s reply', async (name, positive, negative, reply) => {
            const requests = fakeServices({ sentiment: sentiment(name, positive, negative), reply: { status: 503, body: 'down' } });

            await run();

            // OpenAI is asked for the same reply as the template that replaces it.
            expect(requests.find(({ service }) => service === 'reply').body).toContain(`Sentiment: ${reply}`);
            expect(sentMessages(requests)[0].autoResponse).toContain(TEMPLATES[reply]);
        });

        test.each([['mixed', true], ['negative', false]])('of %s feedback has mixed: %s in the processing log', async (name, mixed) => {
            const requests = fakeServices({ sentiment: sentiment(name, 0.1, 0.7) });

            await run();

            expect(stage(sentMessages(requests)[0], 'Sentiment Analysis').result).toEqual({ sentiment: 'Negative', mixed, confidence: 0.7, priority: 'High' });
        });
    });

    // Dataverse refuses the whole update when one text is longer than its column.
    describe('results for columns with 2000 characters', () => {
        const parcels = (count) => Array.from({ length: count }, (_, i) => ({ text: `parcel ${i + 1}`, category: 'Product', confidenceScore: 0.8 }));

        test('leaves room in the processing log when there are many entities', async () => {
            const requests = fakeServices({ entities: json({ documents: [{ entities: parcels(30) }] }) });

            await run();

            const [message] = sentMessages(requests);
            expect(message.processingLog.length).toBeLessThanOrEqual(2000);
            expect(stage(message, 'Entity Extraction').result).toEqual({ found: 30, stored: 30 });
            expect(JSON.parse(message.entities).Product).toHaveLength(30);
        });

        test('leaves room in the processing log when several requests fail with a long text', async () => {
            // Every quote takes two characters in the log.
            const text = '"'.repeat(1000);
            const requests = fakeServices({
                language: GERMAN,
                translation: { status: 502, body: text },
                keyPhrases: { status: 502, body: text },
                entities: refusal({ code: 'InternalServerError', message: text }),
                reply: { error: text }
            });

            await run();

            expect(sentMessages(requests)[0].processingLog.length).toBeLessThanOrEqual(2000);
        });

        test('stores as many entities as the column holds', async () => {
            const requests = fakeServices({ entities: json({ documents: [{ entities: parcels(100) }] }) });

            await run();

            const [message] = sentMessages(requests);
            const { Product } = JSON.parse(message.entities);
            expect(message.entities.length).toBeLessThanOrEqual(2000);
            expect(message.entities.length).toBeGreaterThan(1900);
            expect(Product.at(-1).text).toBe(`parcel ${Product.length}`);
            expect(stage(message, 'Entity Extraction').result).toEqual({ found: 100, stored: Product.length });
        });

        test.each([
            ['of 2000 characters', 'x'.repeat(2000), 'x'.repeat(2000)],
            ['of 2001 characters', 'x'.repeat(2001), `${'x'.repeat(1999)}…`],
            ['with an emoji where it is cut', `${'x'.repeat(1998)}😀😀`, `${'x'.repeat(1998)}…`]
        ])('analyses all of a translation %s and stores what the column holds', async (_, text, stored) => {
            const requests = fakeServices({ language: GERMAN, translation: json([{ translations: [{ text }] }]) });

            await run();

            expect(sentMessages(requests)[0].translatedText).toBe(stored);
            expect(requests.find(({ service }) => service === 'sentiment').body).toContain(text);
        });
    });

    describe('time limits', () => {
        test.each([
            ['language', 10], ['translation', 10], ['sentiment', 10], ['keyPhrases', 10], ['entities', 10], ['reply', 60]
        ])('ends the %s request after %i seconds without an answer, and the feedback still arrives', async (service, seconds) => {
            const requests = fakeServices({ language: GERMAN, [service]: { silent: true } });

            await run();

            expect(requests.find((request) => request.service === service).givenUpAfter).toBe(seconds * 1000);
            expect(sentMessages(requests)).toHaveLength(1);
        });

        test('ends a send after 10 seconds without an answer', async () => {
            const requests = fakeServices({ topic: { silent: true } });

            await run().catch(() => { /* The run fails, so that the feedback is delivered again */ });

            expect(requests.at(-1)).toMatchObject({ service: 'topic', givenUpAfter: 10000 });
        });

        test('gives no more time to an answer that arrives in small pieces', async () => {
            const requests = fakeServices({ entities: { trickles: true } });

            await run();

            expect(requests.find(({ service }) => service === 'entities').givenUpAfter).toBe(10000);
            expect(stage(sentMessages(requests)[0], 'Entity Extraction').error).toBe('Cognitive API did not answer in time');
        });

        test('leaves a request alone that was answered', async () => {
            const requests = fakeServices();

            await run();

            expect(requests.map(({ givenUpAfter }) => givenUpAfter)).toEqual(requests.map(() => undefined));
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

        test.each([
            ['Your supervisor was unhelpful', 'Negative'],
            ['Even the badge looks great', 'Positive'],
            ['Whatever we asked for, they were useful', 'Positive'],
            ['The greatest service', 'Positive'],
            ['A superb box', 'Positive'],
            ['Superfast delivery', 'Positive'],
            ['Superior quality', 'Positive'],
            ['The staff were hateful', 'Negative'],
            ['It was packed badly', 'Negative'],
            ['The delivery was terribly slow', 'Negative'],
            ['The service was disappointing', 'Negative'],
            ['I was greatly disappointed', 'Negative'],
            ['We greatly appreciate the quick answer', 'Positive'],
            ['Such a frustrating call', 'Negative'],
            ['I want to speak to your superior about this', 'Neutral'],
            ['The staff were not helpful', 'Negative'],
            ['The answer wasn’t very useful', 'Negative'],
            ["It isn't as great as it looks", 'Negative'],
            ['The staff were not terribly helpful', 'Negative'],
            ['There was no useful answer', 'Negative'],
            ['The app is no longer useful', 'Negative'],
            ['They were not only helpful but also quick', 'Positive'],
            ['Any problems? No\nGreat service', 'Positive'],
            ["I couldn't love it more", 'Positive'],
            ['The staff have never been so helpful', 'Positive'],
            ['I have never been so disappointed', 'Negative'],
            ['It should not be so frustrating', 'Negative'],
            ['Oh no awful service', 'Negative'],
            ['The food was not bad', 'Neutral'],
            ['You won’t be disappointed', 'Neutral'],
            ['It was not at all disappointing', 'Neutral'],
            ['No frustration at all, great support', 'Positive'],
            ['The food did not disappoint', 'Neutral']
        ])('the word list rates "%s" as %s', async (feedbackText, expected) => {
            const requests = fakeServices({ sentiment: { status: 503, body: 'down' } });

            await run({ ...FEEDBACK, feedbackText });

            expect(sentMessages(requests)[0].sentimentCategory).toBe(expected);
        });

        test('looks for the words of the list in the translation', async () => {
            const requests = fakeServices({
                language: GERMAN,
                translation: json([{ translations: [{ text: 'The service was terrible.' }] }]),
                sentiment: { status: 503, body: 'down' }
            });

            await run();

            expect(sentMessages(requests)[0].sentimentCategory).toBe('Negative');
        });

        test.each([
            ['keyPhrases', 'Key Phrase Extraction'],
            ['entities', 'Entity Extraction']
        ])('keeps the sentiment and still replies when the %s request fails', async (service, name) => {
            const requests = fakeServices({ [service]: { status: 503, body: 'down' } });

            await run();

            const [message] = sentMessages(requests);
            expect(message).toMatchObject({ sentimentCategory: 'Negative', sentimentScore: 0.95, priority: 'Critical', priorityValue: 100000003, autoResponse: 'Dear customer,\n\nWe are sorry.' });
            expect(message).not.toHaveProperty(service);
            expect(message).not.toHaveProperty('pipelineError');
            expect(stage(message, name)).toMatchObject({ status: 'Failed', error: 'Cognitive API returned 503: down' });
            expect(stages(message).at(-1)).toBe('Auto-Response Generation: Success');
        });

        test.each([
            ['language', 'Pipeline Failure'],
            ['sentiment', 'Pipeline Failure'],
            ['keyPhrases', 'Key Phrase Extraction'],
            ['entities', 'Entity Extraction']
        ])('logs why the text was refused in the %s request', async (service, name) => {
            const innererror = { code: 'InvalidDocument', message: 'Document text is empty.' };
            const requests = fakeServices({ [service]: refusal({ code: 'InvalidArgument', message: 'Invalid document in request.', innererror }) });

            await run();

            expect(stage(sentMessages(requests)[0], name)).toMatchObject({ status: 'Failed', error: 'Cognitive API returned an error: Document text is empty.' });
        });

        test('logs the general message when a refusal has no inner error', async () => {
            const requests = fakeServices({ sentiment: refusal({ code: 'InternalServerError', message: 'Try again later.' }) });

            await run();

            expect(sentMessages(requests)[0].pipelineError).toBe('Cognitive API returned an error: Try again later.');
        });

        test.each([
            ['with the entities', {}, true],
            ['without the entities when their request fails', { entities: { status: 503, body: 'down' } }, false]
        ])('asks for a reply %s', async (_, answers, expected) => {
            const requests = fakeServices(answers);

            await run();

            expect(requests.find(({ service }) => service === 'reply').body.includes('Entities Mentioned')).toBe(expected);
        });
    });

    describe('reply', () => {
        const FROM_TEMPLATE = /^Dear Test Customer,\n\nThank you for bringing this to our attention\./;
        const replyRequest = (requests) => requests.find(({ service }) => service === 'reply');

        test.each(['https://openai.example.com', 'https://openai.example.com/'])('is requested in a form that current models accept, from %s', async (endpoint) => {
            const requests = fakeServices();
            process.env.OPENAI_ENDPOINT = endpoint;

            await run();

            const { options, body } = replyRequest(requests);
            expect(options).toMatchObject({ hostname: 'openai.example.com', path: '/openai/v1/chat/completions', method: 'POST', headers: { 'api-key': 'test-key' } });
            // They refuse max_tokens, and many of them also a temperature.
            expect(JSON.parse(body)).toEqual({
                model: 'reply-model',
                messages: [{ role: 'system', content: expect.any(String) }, { role: 'user', content: expect.stringContaining(FEEDBACK.feedbackText) }],
                max_completion_tokens: 25000
            });
        });

        test('is requested from the deployment in the ARM template when the settings name none', async () => {
            const requests = fakeServices();
            delete process.env.OPENAI_DEPLOYMENT;

            await run();

            const deployments = template.resources.filter(({ type }) => type === 'Microsoft.CognitiveServices/accounts/deployments');
            const { model } = JSON.parse(replyRequest(requests).body);
            expect(deployments.map(({ name }) => name)).toEqual([expect.stringContaining(`'/${model}'`)]);
        });

        test('is used when it just fits the column', async () => {
            const requests = fakeServices({ reply: reply('x'.repeat(2000)) });

            await run();

            const [message] = sentMessages(requests);
            expect(message.autoResponse).toBe('x'.repeat(2000));
            expect(stage(message, 'Auto-Response Generation')).toMatchObject({ status: 'Success', result: { responseLength: 2000 } });
        });

        test.each([
            ['is down', { status: 503, body: 'down' }, 'OpenAI API returned 503: down'],
            ['does not answer in time', { silent: true }, 'OpenAI API did not answer in time'],
            ['holds the text back', reply(undefined, 'content_filter'), 'OpenAI API returned no complete reply (content_filter)'],
            ['stops in the middle of the text', reply('Dear Test Customer, we are', 'length'), 'OpenAI API returned no complete reply (length)'],
            ['returns only blanks', reply(' \n '), 'OpenAI API returned no complete reply (stop)'],
            ['returns more than the column holds', reply('x'.repeat(2001)), 'OpenAI API returned a reply that is too long']
        ])('comes from the template when OpenAI %s, and the log has the reason', async (_, answer, error) => {
            const requests = fakeServices({ reply: answer });

            await run();

            const [message] = sentMessages(requests);
            expect(message.autoResponse).toMatch(FROM_TEMPLATE);
            expect(stage(message, 'Auto-Response Generation')).toMatchObject({ status: 'Failed', error });
            expect(JSON.parse(message.processingLog).successfulStages).toBe(4);
            expect(message).toMatchObject({ sentimentCategory: 'Negative', priority: 'Critical' });
            expect(message).not.toHaveProperty('pipelineError');
        });

        test('comes from the template when OPENAI_ENDPOINT is not an address, and the log has the reason', async () => {
            const requests = fakeServices();
            process.env.OPENAI_ENDPOINT = 'openai.example.com';

            await run();

            const [message] = sentMessages(requests);
            expect(message.autoResponse).toMatch(FROM_TEMPLATE);
            expect(stage(message, 'Auto-Response Generation')).toMatchObject({ status: 'Failed', error: 'Invalid URL' });
        });

        test.each(['OPENAI_ENDPOINT', 'OPENAI_KEY'])('comes from the template without the setting %s, and the log has the step as skipped', async (setting) => {
            const requests = fakeServices();
            delete process.env[setting];

            await run();

            const [message] = sentMessages(requests);
            expect(replyRequest(requests)).toBeUndefined();
            expect(message.autoResponse).toMatch(FROM_TEMPLATE);
            expect(stage(message, 'Auto-Response Generation')).toMatchObject({ status: 'Skipped', result: { reason: 'OpenAI not configured' } });
        });
    });
});
