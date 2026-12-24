const { randomUUID } = require("crypto");
const { JSDOM } = require("jsdom");

const TABLES = {
    contacts: "contact",
    new_policies: "new_policy",
    new_claims: "new_claim",
    new_claimdocuments: "new_claimdocument",
    new_claimtimelines: "new_claimtimeline"
};

const errorResponse = (message, status = 403, code = "90040100") =>
    new Response(JSON.stringify({ error: { code, message } }), { status });

// How the site passes on that Dataverse has refused something, for example in a plugin. The reason is missing.
const dataverseError = () => errorResponse("Common Data Service error occurred.", 400, "9004010D");

// The conditions of a filter such as "new_claimtype ne 1 and new_policynumber eq 'POL-1'", or undefined when it has another form
function readFilter(filter) {
    // A quote inside a text has to be doubled
    const condition = "(\\w+) (eq|ne) ('(?:[^']|'')*'|[^\\s']+)";
    if (!new RegExp(`^${condition}(?: and ${condition})*$`).test(filter)) return undefined;
    return [...filter.matchAll(new RegExp(condition, "g"))].map(([, column, operator, value]) =>
        ({ column, operator, value: value.startsWith("'") ? value.slice(1, -1).replace(/''/g, "'") : value }));
}

// What a list asks for. "conditions" is undefined when the Web API could not read them.
function readQuery(parameters, table) {
    if (!parameters.has("fetchXml")) {
        return {
            selected: (parameters.get("$select") || "").split(",").filter(Boolean),
            conditions: parameters.has("$filter") ? readFilter(parameters.get("$filter")) : []
        };
    }

    const { document } = new JSDOM(parameters.get("fetchXml"), { contentType: "text/xml" }).window;
    const read = (selector, attribute) => [...document.querySelectorAll(selector)].map((element) => element.getAttribute(attribute));
    const operators = read("condition", "operator");
    const values = read("condition", "value");
    return {
        isFetchXml: true,
        selected: read("attribute", "name"),
        conditions: read("entity", "name")[0] === table
            ? read("condition", "attribute").map((column, index) => ({ column, operator: operators[index], value: values[index] }))
            : undefined
    };
}

function readRequest(url, { method = "GET", headers = {}, body } = {}) {
    const [, set, id, column, query] = /^\/_api\/(\w+)(?:\(([^)]*)\))?(?:\/(\w+))?(?:\/\$value)?(?:\?(.*))?$/.exec(url);
    const parameters = new URLSearchParams(query);
    const table = TABLES[set];
    const request = { method, url, headers, table, id, column, content: body, record: {}, binds: [], ...readQuery(parameters, table) };

    // The names that the list in Webapi/<table>/fields has to contain
    request.columns = column ? [column] : [...request.selected, ...(request.conditions || []).map((condition) => condition.column)];

    if (typeof body === "string") {
        request.values = JSON.parse(body);
        for (const [name, value] of Object.entries(request.values)) {
            const [property, isBind] = name.split("@");
            request.columns.push(property);
            if (isBind) {
                const [, targetSet, targetId] = /^\/(\w+)\((.*)\)$/.exec(value);
                request.binds.push({ table: TABLES[targetSet], id: targetId });
                request.record[`_${property.toLowerCase()}_value`] = targetId;
            } else {
                request.record[property] = value;
            }
        }
    }
    return request;
}

// Keeps records in memory and answers like the Web API of the portal. "access" adds the rules of the tracked settings.
function createWebApi({ access, ...tables } = {}) {
    const records = { contact: [], new_policy: [], new_claim: [], new_claimdocument: [], new_claimtimeline: [], ...tables };
    const api = {
        records,
        requests: [],
        idHeaders: ["entityid", "OData-EntityId"],
        // False once the records are too old for ClaimPortalRules to let a stored signature or file be replaced
        canReplace: true,
        // A test can replace these two to answer a request later or differently.
        // answerInstead gets the request and a function that does what the request asks for and returns the usual answer.
        answerInstead: () => undefined,
        waitFor: () => undefined,
        sent: (method, table) => api.requests.filter((request) => request.method === method && request.table === table)
    };

    // The site answers the same query from its cache until it has answered a change
    const cache = new Map();

    function list({ url, table, selected, conditions, headers }) {
        if (!conditions) return errorResponse("Syntax error in the query", 400);
        // FetchXML names a lookup without the "_..._value" around it
        const isMet = (record, { column, operator, value }) =>
            (String(record[column] ?? record[`_${column}_value`] ?? "") === value) === (operator === "eq");
        const withAnnotations = "Prefer" in headers;
        const value = records[table]
            .filter((record) => conditions.every((condition) => isMet(record, condition)))
            .filter((record) => !access || access.mayUse("read", table, record, records))
            .map((record) => Object.fromEntries(Object.entries(record).filter(([name]) => {
                const [column, annotation] = name.split("@");
                return selected.includes(column) && (!annotation || withAnnotations);
            })));
        if (!cache.has(url)) cache.set(url, JSON.stringify({ value }));
        return new Response(cache.get(url));
    }

    function create({ table, record }) {
        const id = randomUUID();
        records[table].push({ [`${table}id`]: id, ...record });
        const values = { "entityid": id, "OData-EntityId": `https://portal.example.com/_api/${table}s(${id})` };
        return new Response(null, { status: 204, headers: api.idHeaders.map((name) => [name, values[name]]) });
    }

    function answer(request) {
        // Every request needs the token of the page, also one that only reads
        if (!request.headers.__RequestVerificationToken) return errorResponse("The verification token is missing.", 401);
        const refusal = access && access.refusal(request, records);
        if (refusal) return errorResponse(refusal);

        if (request.method === "POST") return create(request);
        if (!request.id) return list(request);

        const record = records[request.table].find((candidate) => candidate[`${request.table}id`] === request.id);
        if (!record) return errorResponse(`${request.table} With Id = ${request.id} Does Not Exist`, 404);
        if (request.method === "GET") {
            const content = record[request.column];
            return new Response(content || null, { status: content ? 200 : 204 });
        }
        if (request.column && record[request.column] && !api.canReplace) return dataverseError();
        Object.assign(record, request.column ? { [request.column]: request.content } : request.record);
        return new Response(null, { status: 204 });
    }

    api.fetch = async (url, options) => {
        const request = readRequest(url, options);
        api.requests.push(request);
        await api.waitFor(request);
        const otherAnswer = api.answerInstead(request, () => answer(request));
        if (otherAnswer) return otherAnswer;
        if (request.method !== "GET") cache.clear();
        return answer(request);
    };

    return api;
}

module.exports = { createWebApi, dataverseError, errorResponse };
