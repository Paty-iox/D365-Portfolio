const https = require('https');
const crypto = require('crypto');

// Time limits for one request. A generated reply takes longer than the other answers.
const API_TIMEOUT_MS = 10000;
const OPENAI_TIMEOUT_MS = 60000;

// Current models also spend tokens on reasoning before they write. Microsoft advises starting with at least this many for both.
const OPENAI_MAX_TOKENS = 25000;

// The columns for the translation, the entities, the reply and the processing log hold 2000 characters.
// Dataverse refuses the whole update when one text is longer.
const COLUMN_LENGTH = 2000;

// The start of an error text is enough. The processing log can get several of them and has little room.
const ERROR_TEXT_LENGTH = 100;

// Translator and the analysis of a text have other codes for these languages than the language detection.
const TRANSLATOR_CODES = { zh_chs: 'zh-Hans', zh_cht: 'zh-Hant', no: 'nb', tl: 'fil', dgo: 'doi' };
const ANALYSIS_CODES = { zh_chs: 'zh-hans', zh_cht: 'zh-hant', tl: 'fil', kmr: 'ku' };

// Text Analytics refuses a text in any other language. The sentiment and the key phrases have a few more than the entities.
const ENTITY_LANGUAGES = [
    'af', 'am', 'ar', 'as', 'az', 'bg', 'bn', 'bs', 'ca', 'cs', 'cy', 'da', 'de', 'el', 'en', 'es', 'et', 'eu', 'fa', 'fi',
    'fr', 'ga', 'gl', 'gu', 'he', 'hi', 'hr', 'hu', 'hy', 'id', 'it', 'ja', 'ka', 'kk', 'km', 'kn', 'ko', 'ku', 'ky', 'lo',
    'lt', 'lv', 'mg', 'mk', 'ml', 'mn', 'mr', 'ms', 'my', 'ne', 'nl', 'no', 'or', 'pa', 'pl', 'ps', 'pt', 'ro', 'ru', 'sk',
    'sl', 'so', 'sq', 'sr', 'sv', 'sw', 'ta', 'te', 'th', 'tr', 'ug', 'uk', 'ur', 'uz', 'vi', 'zh-hans', 'zh-hant'
];
const SENTIMENT_LANGUAGES = [...ENTITY_LANGUAGES, 'be', 'eo', 'fil', 'ha', 'jv', 'la', 'sa', 'sd', 'si', 'su', 'xh', 'yi'];

// TODO: add dead letter queue handling for failed messages

module.exports = async function (context, mySbMsg) {
    context.log('Processing incoming feedback');

    const feedback = typeof mySbMsg === 'string' ? JSON.parse(mySbMsg) : mySbMsg;
    context.log('Feedback ID:', feedback.id || 'N/A');
    if (typeof feedback.feedbackText !== 'string') throw new Error('The message has no text in feedbackText');

    const processingLog = { startTime: new Date().toISOString(), stages: [] };
    const enrichedFeedback = { ...feedback };
    let textToAnalyze = feedback.feedbackText;

    try {
        const languageResult = await detectLanguage(feedback.feedbackText, context);
        enrichedFeedback.detectedLanguage = languageResult.language;
        enrichedFeedback.languageConfidence = languageResult.confidence;
        enrichedFeedback.languageName = languageResult.languageName;
        processingLog.stages.push({ stage: 1, name: 'Language Detection', status: 'Success', result: languageResult, timestamp: new Date().toISOString() });

        let textLanguage = languageResult.language;
        if (languageResult.language !== 'en' && languageResult.confidence > 0.5) {
            const translationResult = await translateText(feedback.feedbackText, languageResult.language, context);
            enrichedFeedback.originalText = feedback.feedbackText;
            if (translationResult.error) {
                // The analysis goes on with the original text.
                enrichedFeedback.translatedText = null;
                processingLog.stages.push({ stage: 2, name: 'Translation', status: 'Failed', error: translationResult.error, timestamp: new Date().toISOString() });
            } else {
                // The analysis uses all of a long translation, and the column gets the start.
                textToAnalyze = translationResult.translatedText;
                textLanguage = 'en';
                enrichedFeedback.translatedText = shorten(textToAnalyze, COLUMN_LENGTH);
                processingLog.stages.push({ stage: 2, name: 'Translation', status: 'Success', result: { from: languageResult.language, to: 'en', translated: true }, timestamp: new Date().toISOString() });
            }
        } else {
            enrichedFeedback.originalText = feedback.feedbackText;
            enrichedFeedback.translatedText = null;
            const reason = languageResult.language === 'en' ? 'Already in English' : 'Language not certain';
            processingLog.stages.push({ stage: 2, name: 'Translation', status: 'Skipped', result: { reason }, timestamp: new Date().toISOString() });
        }

        const sentimentResult = await analyzeSentiment(textToAnalyze, textLanguage, context);
        const categoryMap = {
            'positive': { label: 'Positive', value: 100000000 },
            'neutral': { label: 'Neutral', value: 100000001 },
            'negative': { label: 'Negative', value: 100000002 }
        };
        // Mixed feedback has good and bad sentences, but no score of its own. The larger one of positive and negative decides.
        const { positive, negative } = sentimentResult.confidenceScores;
        const isMixed = sentimentResult.sentiment === 'mixed';
        const largerSide = positive > negative ? 'positive' : 'negative';
        const sentiment = isMixed ? largerSide : sentimentResult.sentiment;
        const sentimentInfo = categoryMap[sentiment] || categoryMap['neutral'];
        const confidenceScore = sentimentResult.confidenceScores[sentiment] || 0.5;

        let priority = 'Medium';
        let priorityValue = 100000001;
        if (sentiment === 'negative' && confidenceScore > 0.7 && !isMixed) {
            priority = 'Critical';
            priorityValue = 100000003;
        } else if (sentiment === 'negative') {
            priority = 'High';
            priorityValue = 100000002;
        } else if (sentiment === 'positive' && confidenceScore > 0.8 && !isMixed) {
            priority = 'Low';
            priorityValue = 100000000;
        }

        enrichedFeedback.sentimentScore = parseFloat(confidenceScore.toFixed(2));
        enrichedFeedback.sentimentCategory = sentimentInfo.label;
        enrichedFeedback.sentimentCategoryValue = sentimentInfo.value;
        enrichedFeedback.priority = priority;
        enrichedFeedback.priorityValue = priorityValue;
        enrichedFeedback.aiConfidence = sentimentResult.confidenceScores;
        processingLog.stages.push({ stage: 3, name: 'Sentiment Analysis', status: 'Success', result: { sentiment: sentimentInfo.label, mixed: isMixed, confidence: confidenceScore, priority: priority }, timestamp: new Date().toISOString() });

        // The reply can be written without key phrases and entities, so the run goes on when one of them fails.
        try {
            const keyPhrases = await extractKeyPhrases(textToAnalyze, textLanguage, context);
            enrichedFeedback.keyPhrases = keyPhrases.join(', ');
            processingLog.stages.push({ stage: 4, name: 'Key Phrase Extraction', status: 'Success', result: { found: keyPhrases.length }, timestamp: new Date().toISOString() });
        } catch (error) {
            context.log.warn('Key phrase extraction failed:', error.message);
            processingLog.stages.push({ stage: 4, name: 'Key Phrase Extraction', status: 'Failed', error: error.message, timestamp: new Date().toISOString() });
        }

        let entities;
        try {
            const entityResult = await extractEntities(textToAnalyze, textLanguage, context);
            entities = entityResult.entities;
            enrichedFeedback.entities = JSON.stringify(entityResult.storedEntities);
            enrichedFeedback.entitySummary = entityResult.summary;
            processingLog.stages.push({ stage: 5, name: 'Entity Extraction', status: 'Success', result: { found: entityResult.totalCount, stored: entityResult.storedCount }, timestamp: new Date().toISOString() });
        } catch (error) {
            context.log.warn('Entity extraction failed:', error.message);
            processingLog.stages.push({ stage: 5, name: 'Entity Extraction', status: 'Failed', error: error.message, timestamp: new Date().toISOString() });
        }

        // Mixed feedback also has a complaint. When it counts as positive, it gets the neutral reply.
        const replySentiment = isMixed && sentiment === 'positive' ? 'Neutral' : sentimentInfo.label;
        const { reply, outcome } = await generateAutoResponse(feedback.customerName, textToAnalyze, replySentiment, entities, context);
        enrichedFeedback.autoResponse = reply;
        processingLog.stages.push({ stage: 6, name: 'Auto-Response Generation', ...outcome, timestamp: new Date().toISOString() });

    } catch (error) {
        context.log.error('Pipeline error:', error);
        processingLog.stages.push({ stage: 'Error', name: 'Pipeline Failure', status: 'Failed', error: error.message, timestamp: new Date().toISOString() });

        enrichedFeedback.pipelineError = error.message;

        // When a later step failed, the sentiment is already there and stays.
        if (!enrichedFeedback.sentimentCategory) {
            const fallbackResult = basicSentiment(textToAnalyze);
            enrichedFeedback.sentimentScore = fallbackResult.score;
            enrichedFeedback.sentimentCategory = fallbackResult.category;
            enrichedFeedback.sentimentCategoryValue = fallbackResult.value;
            enrichedFeedback.priority = 'Medium';
            enrichedFeedback.priorityValue = 100000001;
        }
    }

    processingLog.endTime = new Date().toISOString();
    processingLog.totalStages = 6;
    processingLog.successfulStages = processingLog.stages.filter(s => s.status === 'Success').length;
    enrichedFeedback.processingLog = JSON.stringify(processingLog);
    enrichedFeedback.processedAt = new Date().toISOString();

    // Outside the try block: when the send fails, the run fails, and Service Bus delivers the feedback again.
    await sendToServiceBusTopic(enrichedFeedback, context);
    context.log('Complete:', feedback.id || 'N/A', '|', enrichedFeedback.sentimentCategory, '|', enrichedFeedback.priority);
};

async function detectLanguage(text, context) {
    const endpoint = process.env.COGNITIVE_ENDPOINT;
    const apiKey = process.env.COGNITIVE_KEY;
    const url = `${endpoint}/text/analytics/v3.1/languages`;
    const requestBody = JSON.stringify({ documents: [{ id: '1', text: text }] });

    const doc = await makeCognitiveRequest(url, apiKey, requestBody, context);
    const primaryLanguage = doc.detectedLanguage;

    return {
        language: primaryLanguage.iso6391Name,
        languageName: primaryLanguage.name,
        confidence: primaryLanguage.confidenceScore
    };
}

async function translateText(text, fromLanguage, context) {
    const apiKey = process.env.TRANSLATOR_KEY || process.env.COGNITIVE_KEY;
    const region = process.env.TRANSLATOR_REGION || 'eastus';
    const url = `https://api.cognitive.microsofttranslator.com/translate?api-version=3.0&from=${TRANSLATOR_CODES[fromLanguage] || fromLanguage}&to=en`;
    const requestBody = JSON.stringify([{ text: text }]);

    try {
        const result = await makeTranslatorRequest(url, apiKey, requestBody, region, context);
        return { translatedText: result[0].translations[0].text, from: fromLanguage, to: 'en' };
    } catch (error) {
        context.log.warn('Translation failed:', error.message);
        return { translatedText: null, from: fromLanguage, to: 'en', error: error.message };
    }
}

// Returns the code for a text in the detected language. A language that is not supported is replaced by English.
function analysisCode(language, supportedLanguages) {
    const code = ANALYSIS_CODES[language] || language;
    return supportedLanguages.includes(code) ? code : 'en';
}

async function analyzeSentiment(text, language, context) {
    const endpoint = process.env.COGNITIVE_ENDPOINT;
    const apiKey = process.env.COGNITIVE_KEY;
    const requestBody = JSON.stringify({ documents: [{ id: '1', language: analysisCode(language, SENTIMENT_LANGUAGES), text: text }] });

    const doc = await makeCognitiveRequest(`${endpoint}/text/analytics/v3.1/sentiment`, apiKey, requestBody, context);
    return { sentiment: doc.sentiment, confidenceScores: doc.confidenceScores };
}

async function extractKeyPhrases(text, language, context) {
    const endpoint = process.env.COGNITIVE_ENDPOINT;
    const apiKey = process.env.COGNITIVE_KEY;
    const requestBody = JSON.stringify({ documents: [{ id: '1', language: analysisCode(language, SENTIMENT_LANGUAGES), text: text }] });

    const doc = await makeCognitiveRequest(`${endpoint}/text/analytics/v3.1/keyPhrases`, apiKey, requestBody, context);
    return doc.keyPhrases;
}

async function extractEntities(text, language, context) {
    const endpoint = process.env.COGNITIVE_ENDPOINT;
    const apiKey = process.env.COGNITIVE_KEY;
    const url = `${endpoint}/text/analytics/v3.1/entities/recognition/general`;
    const requestBody = JSON.stringify({ documents: [{ id: '1', language: analysisCode(language, ENTITY_LANGUAGES), text: text }] });

    const doc = await makeCognitiveRequest(url, apiKey, requestBody, context);

    const groupedEntities = groupByCategory(doc.entities);

    // The last entities are left out when the column cannot hold all of them.
    const stored = [...doc.entities];
    while (JSON.stringify(groupByCategory(stored)).length > COLUMN_LENGTH) stored.pop();

    const summaryParts = [];
    if (groupedEntities.Product) summaryParts.push(`Products: ${groupedEntities.Product.map(e => e.text).join(', ')}`);
    if (groupedEntities.Person) summaryParts.push(`People: ${groupedEntities.Person.map(e => e.text).join(', ')}`);
    if (groupedEntities.Location) summaryParts.push(`Locations: ${groupedEntities.Location.map(e => e.text).join(', ')}`);
    if (groupedEntities.Organization) summaryParts.push(`Organizations: ${groupedEntities.Organization.map(e => e.text).join(', ')}`);

    return {
        entities: groupedEntities,
        summary: summaryParts.join(' | ') || 'No entities detected',
        totalCount: doc.entities.length,
        storedEntities: groupByCategory(stored),
        storedCount: stored.length
    };
}

function groupByCategory(entities) {
    const groupedEntities = {};
    entities.forEach(entity => {
        const category = entity.category;
        if (!groupedEntities[category]) groupedEntities[category] = [];
        groupedEntities[category].push({ text: entity.text, confidence: entity.confidenceScore, subcategory: entity.subcategory || null });
    });
    return groupedEntities;
}

// Returns the start of a text that is too long, with "…" at its end. Leaves out half of a surrogate pair.
function shorten(text, length) {
    return text.length > length ? `${text.slice(0, length - 1).replace(/[\uD800-\uDBFF]$/, '')}…` : text;
}

// Returns the reply, and the outcome for the processing log. Without a reply from OpenAI, it is the one from the template.
async function generateAutoResponse(customerName, feedbackText, sentiment, entities, context) {
    const endpoint = process.env.OPENAI_ENDPOINT;
    const apiKey = process.env.OPENAI_KEY;
    const deployment = process.env.OPENAI_DEPLOYMENT || 'gpt-6-luna';

    if (!endpoint || !apiKey) {
        context.log.warn('OpenAI not configured');
        return { reply: generateTemplateResponse(customerName, sentiment), outcome: { status: 'Skipped', result: { reason: 'OpenAI not configured' } } };
    }

    const systemPrompt = `You are a helpful customer service representative. Generate a professional, empathetic response to customer feedback.

Guidelines:
- Be warm and professional
- Acknowledge their specific concerns
- If sentiment is negative, apologize and offer to help
- If sentiment is positive, thank them genuinely
- Keep response under 150 words
- Do not make promises you cannot keep
- Sign off as "Customer Support Team"`;

    const entitiesLine = entities ? `\nEntities Mentioned: ${JSON.stringify(entities)}` : '';
    const userPrompt = `Customer Name: ${customerName}\nSentiment: ${sentiment}\nTheir Feedback: "${feedbackText}"${entitiesLine}\n\nGenerate an appropriate response:`;

    const requestBody = JSON.stringify({
        model: deployment,
        messages: [{ role: 'system', content: systemPrompt }, { role: 'user', content: userPrompt }],
        max_completion_tokens: OPENAI_MAX_TOKENS
    });

    try {
        const url = new URL('/openai/v1/chat/completions', endpoint);
        const result = await makeOpenAIRequest(url, apiKey, requestBody, context);
        const { message, finish_reason: finishReason } = result.choices[0];
        const reply = message.content;
        // The content filter can hold the text back, and the token limit can cut it off
        if (finishReason !== 'stop' || !reply?.trim()) throw new Error(`OpenAI API returned no complete reply (${finishReason})`);
        if (reply.length > COLUMN_LENGTH) throw new Error('OpenAI API returned a reply that is too long');
        return { reply, outcome: { status: 'Success', result: { responseLength: reply.length } } };
    } catch (error) {
        context.log.warn('OpenAI failed:', error.message);
        return { reply: generateTemplateResponse(customerName, sentiment), outcome: { status: 'Failed', error: error.message } };
    }
}

function generateTemplateResponse(customerName, sentiment) {
    const templates = {
        'Positive': `Dear ${customerName},\n\nThank you so much for your wonderful feedback! We're thrilled to hear about your positive experience. Your kind words mean a lot to our team and motivate us to continue delivering excellent service.\n\nWe truly appreciate you taking the time to share your thoughts with us.\n\nBest regards,\nCustomer Support Team`,
        'Negative': `Dear ${customerName},\n\nThank you for bringing this to our attention. We sincerely apologize for the experience you've had, and we understand your frustration.\n\nYour feedback is invaluable in helping us improve. A member of our team will review your concerns and reach out to you within 24 hours to resolve this matter.\n\nWe appreciate your patience and the opportunity to make things right.\n\nBest regards,\nCustomer Support Team`,
        'Neutral': `Dear ${customerName},\n\nThank you for taking the time to share your feedback with us. We value your input as it helps us understand how we can better serve you.\n\nIf you have any additional comments or questions, please don't hesitate to reach out.\n\nBest regards,\nCustomer Support Team`
    };
    return templates[sentiment] || templates['Neutral'];
}

// Returns the result for the one document of a request. The status is 200 also when the document was refused.
async function makeCognitiveRequest(url, apiKey, body, context) {
    const { documents, errors } = JSON.parse(await post('Cognitive API', url, { 'Ocp-Apim-Subscription-Key': apiKey }, body));
    if (documents.length === 0) {
        const { error } = errors[0];
        // The inner error is more precise, but not always there.
        const { message } = error.innererror || error;
        throw new Error(`Cognitive API returned an error: ${shorten(message, ERROR_TEXT_LENGTH)}`);
    }
    return documents[0];
}

async function makeTranslatorRequest(url, apiKey, body, region, context) {
    return JSON.parse(await post('Translator API', url, { 'Ocp-Apim-Subscription-Key': apiKey, 'Ocp-Apim-Subscription-Region': region }, body));
}

async function makeOpenAIRequest(url, apiKey, body, context) {
    return JSON.parse(await post('OpenAI API', url, { 'api-key': apiKey }, body, OPENAI_TIMEOUT_MS));
}

// Resolves with the body of a 2xx answer. Any other answer, a broken connection and a timeout reject.
function post(service, url, headers, body, timeout = API_TIMEOUT_MS) {
    return new Promise((resolve, reject) => {
        const urlObj = new URL(url);
        const options = {
            hostname: urlObj.hostname,
            path: urlObj.pathname + urlObj.search,
            method: 'POST',
            headers: { 'Content-Type': 'application/json', ...headers }
        };

        const req = https.request(options, (res) => {
            let data = '';
            // A character can be split over two chunks.
            res.setEncoding('utf8');
            res.on('error', reject);
            res.on('data', (chunk) => { data += chunk; });
            res.on('end', () => {
                if (res.statusCode >= 200 && res.statusCode < 300) {
                    resolve(data);
                } else {
                    reject(new Error(`${service} returned ${res.statusCode}: ${shorten(data, ERROR_TEXT_LENGTH)}`));
                }
            });
        });

        // Covers the whole request. The timeout option of https.request starts again with every part of the answer.
        const timer = setTimeout(() => { req.destroy(); reject(new Error(`${service} did not answer in time`)); }, timeout);
        req.on('close', () => clearTimeout(timer));
        // When a host has several addresses and none can be reached, the error has only a code and no text
        req.on('error', (error) => reject(new Error(shorten(error.message || `${service} cannot be reached: ${error.code}`, ERROR_TEXT_LENGTH))));
        req.write(body);
        req.end();
    });
}

// Namespace/topic are demo defaults; set to your tenant before deploying
async function sendToServiceBusTopic(enrichedFeedback, context) {
    const namespace = 'sb-feedback-demo';
    const topicName = 'feedback-analyzed';
    const keyName = 'RootManageSharedAccessKey';
    const topicUrl = `https://${namespace}.servicebus.windows.net/${topicName}`;
    const messageBody = JSON.stringify(enrichedFeedback);

    await post('Service Bus', `${topicUrl}/messages`, {
        'Authorization': createSasToken(topicUrl, keyName, getServiceBusKey()),
        'Content-Length': Buffer.byteLength(messageBody),
        // The same id on every attempt, so that a topic with duplicate detection drops a repeated message
        'BrokerProperties': JSON.stringify({ 'MessageId': enrichedFeedback.id, 'Label': enrichedFeedback.sentimentCategory }),
        'sentimentCategory': enrichedFeedback.sentimentCategory,
        'priority': enrichedFeedback.priority
    }, messageBody);
    context.log('Sent to topic');
}

function getServiceBusKey() {
    const connectionString = process.env['sb-feedback-demo_RootManageSharedAccessKey_SERVICEBUS'];
    const keyMatch = connectionString.match(/SharedAccessKey=([^;]+)/);
    return keyMatch ? keyMatch[1] : '';
}

function createSasToken(uri, keyName, key) {
    const encoded = encodeURIComponent(uri);
    const ttl = Math.round(Date.now() / 1000) + 3600;
    const signature = encoded + '\n' + ttl;
    const signatureBytes = crypto.createHmac('sha256', key).update(signature).digest('base64');
    return `SharedAccessSignature sr=${encoded}&sig=${encodeURIComponent(signatureBytes)}&se=${ttl}&skn=${keyName}`;
}

function basicSentiment(text) {
    // A word counts with every ending, such as "greatest" and "hated". Some entries say more than the start of a word,
    // because "supervisor", "badge" and "your superior" say nothing, and "greatly disappointed" is not great.
    const positiveWords = ['great(?!ly disappoint)', 'excellent', 'amazing', 'love', 'fantastic', 'wonderful', 'awesome', 'super\\b', 'superb', 'superfast', 'superior (?:product|quality|service)', 'useful', 'helpful'];
    const negativeWords = ['bad\\b', 'badly', 'terribl', 'awful', 'hate', 'worst', 'poor', 'disappoint(?:ed|ing|ment)', 'frustrat', 'angry', 'useless', 'unhelpful'];

    // "couldn't love it more", "should not be so frustrating" and "never been so disappointed" are not negations.
    const not = "(?<!ould ?)(?:\\b(?:not|never(?! +(?:been +)?(?:as|so|that)\\b))|n['’]t)(?: +(?:an?|all|always|as|at|awfully|be|been|particularly|really|so|super|terribly|that|the|too|very))* +";
    // "not very helpful" counts as "unhelpful". "not that bad" and "no frustration" do not count, but "Oh no awful service" does.
    const notPositive = new RegExp(`(?:\\bno(?: +longer)? +|${not})(?:${positiveWords.join('|')})`, 'g');
    const notNegative = new RegExp(`(?:\\bno +(?=disappointment|frustration)|${not})(?:${negativeWords.join('|')})`, 'g');
    const lowerText = text.toLowerCase().replace(notPositive, ' unhelpful ').replace(notNegative, ' ');
    const isInText = (word) => new RegExp(`\\b${word}`).test(lowerText);

    let positiveCount = positiveWords.filter(isInText).length;
    let negativeCount = negativeWords.filter(isInText).length;

    if (positiveCount > negativeCount) return { category: 'Positive', value: 100000000, score: 0.75 };
    if (negativeCount > positiveCount) return { category: 'Negative', value: 100000002, score: 0.25 };
    return { category: 'Neutral', value: 100000001, score: 0.50 };
}
