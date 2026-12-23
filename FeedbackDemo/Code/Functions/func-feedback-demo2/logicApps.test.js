const https = require('https');
const processFeedback = require('./ProcessFeedback');
const { FEEDBACK, fakeServices, language } = require('./fakeServices');
const feedbackProcessor = require('../../LogicApps/logic-feedback-processor.json').definition;
const dailyAnalytics = require('../../LogicApps/logic-daily-analytics.json').definition;
const armTemplate = require('../../Infrastructure/arm-template.json');

jest.mock('https');

// The Windows name of Australia/Sydney
const SYDNEY = 'AUS Eastern Standard Time';

/** Returns the message that ProcessFeedback sends when the services answer like this. */
async function processedFeedback(answers) {
    const requests = fakeServices(answers);
    await processFeedback({ log: Object.assign(jest.fn(), { error: jest.fn(), warn: jest.fn() }) }, FEEDBACK);
    return JSON.parse(requests.at(-1).body);
}

function requireText(value) {
    if (typeof value !== 'string') throw new Error(`The function expects a text and got ${value}`);
    return value;
}

/** Knows only the time zone and the format of the customer e-mail. */
function convertFromUtc(value, timeZone, format) {
    if (timeZone !== SYDNEY || format !== 'MMMM dd, yyyy') throw new Error(`Unknown time zone or format: ${timeZone}, ${format}`);
    const date = new Date(requireText(value));
    return new Intl.DateTimeFormat('en-US', { timeZone: 'Australia/Sydney', month: 'long', day: '2-digit', year: 'numeric' }).format(date);
}

function requireSchema(value, schema) {
    for (const [name, { type }] of Object.entries(schema.properties)) {
        const allowed = [].concat(type).map((t) => (t === 'integer' ? 'number' : t));
        const actual = value[name] === null ? 'null' : typeof value[name];
        if (name in value && !allowed.includes(actual)) throw new Error(`${name} is ${actual} and not ${allowed}`);
    }
}

/**
 * Runs logic-feedback-processor for one message and returns what it stores in Dataverse and which e-mails it sends.
 * This is not the Logic Apps engine. It knows the actions and functions of this one definition. Like in Azure,
 * a text function fails when it gets null, and Parse JSON fails when a value has the wrong type.
 */
function runFeedbackProcessor(message) {
    const results = {};
    const emails = [];

    const functions = {
        triggerBody: () => ({ ContentData: Buffer.from(JSON.stringify(message)).toString('base64') }),
        base64ToString: (value) => Buffer.from(value, 'base64').toString(),
        json: JSON.parse,
        body: (action) => results[action],
        outputs: (action) => results[action],
        coalesce: (...values) => values.find((value) => value !== null && value !== undefined) ?? null,
        replace: (value, from, to) => requireText(value).replaceAll(from, to),
        trim: (value) => requireText(value).trim(),
        concat: (...values) => values.join(''),
        convertFromUtc,
        float: Number,
        encodeURIComponent,
        decodeUriComponent: decodeURIComponent
    };
    const evaluate = (expression) => new Function(...Object.keys(functions), `return ${expression.replaceAll('?[', '?.[')}`)(...Object.values(functions));
    const resolve = (value) => {
        if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value).map(([key, inner]) => [key, resolve(inner)]));
        if (typeof value !== 'string') return value;
        if (/^@[^{]/.test(value)) return evaluate(value.slice(1));
        return value.replace(/@\{(.*?)\}/g, (_, expression) => evaluate(expression));
    };

    const runActions = (actions) => {
        const runAction = (name) => {
            if (name in results) return;
            const { type, inputs, runAfter, expression } = actions[name];
            Object.keys(runAfter).forEach(runAction);

            if (type === 'If') {
                const [left, right] = expression.and[0].not.equals;
                results[name] = null;
                runActions(resolve(left) !== resolve(right) ? actions[name].actions : actions[name].else.actions);
            } else if (type === 'ParseJson') {
                results[name] = resolve(inputs.content);
                requireSchema(results[name], inputs.schema);
            } else if (type === 'Compose') {
                results[name] = resolve(inputs);
            } else if (resolve(inputs.path) === '/v2/Mail') {
                results[name] = null;
                emails.push(resolve(inputs.body));
            } else {
                results[name] = { path: resolve(inputs.path), stored: resolve(inputs.body), new_customeremail: message.customerEmail, 'body/new_feedbackid': 'FB-1001' };
            }
        };
        Object.keys(actions).forEach(runAction);
    };
    runActions(feedbackProcessor.actions);

    const { path, stored } = results.Update_Dataverse_Record;
    return { path, stored, emails };
}

describe('Logic App logic-feedback-processor', () => {
    beforeEach(() => {
        https.request.mockReset();
    });

    test('stores the analysis with its priority', async () => {
        const { path, stored } = runFeedbackProcessor(await processedFeedback());

        expect(path).toBe(`/api/data/v9.1/new_customerfeedbacks(${FEEDBACK.id})`);
        expect(stored).toMatchObject({ new_priority: 100000003, new_sentimentcategory: 100000002, new_sentimentscore: 0.95, new_translatedtext: null });
    });

    test('sends the reply to the customer', async () => {
        const { emails } = runFeedbackProcessor(await processedFeedback());

        expect(emails).toHaveLength(1);
        expect(emails[0].To).toBe(FEEDBACK.customerEmail);
        expect(emails[0].Body).toContain('Dear customer,<br><br>We are sorry.<br><br>---<br><strong>Feedback Reference:</strong> FB-1001');
    });

    test.each([['keyPhrases'], ['entities']])('stores the feedback and sends the reply when the %s are missing', async (service) => {
        const { stored, emails } = runFeedbackProcessor(await processedFeedback({ [service]: { status: 503, body: 'down' } }));

        expect(stored).toMatchObject({ new_priority: 100000003, new_sentimentcategory: 100000002 });
        expect(emails).toHaveLength(1);
    });

    test('stores the feedback and sends no e-mail when the analysis ended without a reply', async () => {
        const { stored, emails } = runFeedbackProcessor(await processedFeedback({ sentiment: { status: 503, body: 'down' } }));

        expect(stored).toMatchObject({ new_priority: 100000001, new_sentimentcategory: 100000001 });
        expect(emails).toEqual([]);
    });

    test.each([[''], ['  \n ']])('sends no e-mail for the reply text %j', async (autoResponse) => {
        const { emails } = runFeedbackProcessor({ ...await processedFeedback(), autoResponse });

        expect(emails).toEqual([]);
    });

    test('clears the translated text when the translation failed', async () => {
        const { stored } = runFeedbackProcessor(await processedFeedback({ language: language('de', 'German'), translation: { status: 503, body: 'down' } }));

        expect(stored).toMatchObject({ new_originaltext: FEEDBACK.feedbackText, new_translatedtext: null });
    });

    test('escapes markup in the reply and keeps its line breaks', async () => {
        const { emails } = runFeedbackProcessor({ ...await processedFeedback(), autoResponse: 'Dear <b>Test</b> & Co,\n\nThank you.' });

        expect(emails[0].Body).toContain('>Dear &lt;b&gt;Test&lt;/b&gt; &amp; Co,<br><br>Thank you.<br>');
    });

    test('dates the e-mail in the time zone of Sydney', async () => {
        const { emails } = runFeedbackProcessor({ ...await processedFeedback(), submittedOn: '2026-12-23T21:00:00Z' });

        expect(emails[0].Body).toContain('<strong>Submitted:</strong> December 24, 2026</p>');
    });
});

test.each([
    ['feedback_processor', feedbackProcessor],
    ['daily_analytics', dailyAnalytics]
])('the ARM template holds the same definition of %s', (name, definition) => {
    const workflow = armTemplate.resources.find((resource) => resource.type === 'Microsoft.Logic/workflows' && resource.name.includes(name));

    expect(workflow.properties.definition).toEqual(definition);
});

test('the daily report is scheduled in the time zone of GenerateReport and FetchFeedbackStats', () => {
    expect(dailyAnalytics.triggers.Recurrence.recurrence.timeZone).toBe(SYDNEY);
});
