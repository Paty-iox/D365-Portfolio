const fs = require("fs");
const path = require("path");
const { parse } = require("yaml");
const { PORTAL } = require("./portalPage");

const SCOPES = { 756150000: "Global", 756150001: "Contact", 756150003: "Parent", 756150004: "Self" };
const COLUMN_RIGHTS = { create: 746610000, read: 746610001, write: 746610002 };

// The lookup behind each relationship that a table permission can name
const LOOKUPS = {
    new_policy_CustomerId_contact: "_new_customerid_value",
    new_claim_Customer_contact: "_new_customer_value",
    new_claimdocument_Claim_new_claim: "_new_claim_value",
    new_claimtimeline_Claim_new_claim: "_new_claim_value"
};

const readFile = (...parts) => parse(fs.readFileSync(path.join(PORTAL, ...parts), "utf8"));
const readFolder = (folder) => fs.existsSync(path.join(PORTAL, folder))
    ? fs.readdirSync(path.join(PORTAL, folder), { recursive: true })
        .filter((file) => file.endsWith(".yml"))
        .map((file) => readFile(folder, file))
    : [];

// What the tracked settings let a customer do in the Web API, by the rules in Microsoft Learn:
// https://learn.microsoft.com/power-pages/configure/web-api-overview
// https://learn.microsoft.com/power-pages/security/table-permissions
// https://learn.microsoft.com/power-pages/security/column-permissions
function customerAccess(contactId) {
    const settings = Object.fromEntries(readFile("sitesetting.yml").map((setting) => [setting.adx_name, setting.adx_value]));
    const roles = readFile("webrole.yml")
        .filter((role) => ["Policyholder", "Authenticated Users"].includes(role.adx_name))
        .map((role) => role.adx_webroleid);
    const permissions = readFolder("table-permissions");
    const columnFiles = readFolder("column-permission-profiles");
    const profiles = columnFiles.filter((file) => !Array.isArray(file));
    const columnPermissions = columnFiles.filter(Array.isArray).flat();

    const isEnabled = (table) => settings[`Webapi/${table}/enabled`] === true;
    const isListed = (table, column) => String(settings[`Webapi/${table}/fields`]).split(",").includes(column);
    const parentOf = (permission) =>
        permissions.find((candidate) => candidate.adx_entitypermissionid === permission.adx_parententitypermission);
    const hasRole = ({ adx_entitypermission_webrole: webRoles = [] }) => webRoles.some((role) => roles.includes(role));
    const findRecord = (records, table, id) => records[table].find((record) => record[`${table}id`] === id);

    function isInScope(permission, record, records) {
        switch (SCOPES[permission.adx_scope]) {
            case "Global":
                return hasRole(permission);
            case "Contact":
                return hasRole(permission) && record[LOOKUPS[permission.adx_contactrelationship]] === contactId;
            case "Self":
                return hasRole(permission) && record.contactid === contactId;
            case "Parent": {
                const parent = parentOf(permission);
                const parentRecord = findRecord(records, parent.adx_entitylogicalname, record[LOOKUPS[permission.adx_parentrelationship]]);
                return parentRecord !== undefined && isInScope(parent, parentRecord, records);
            }
            default:
                throw new Error(`Unknown access type ${permission.adx_scope}`);
        }
    }

    // right: create, read, write, append or appendto
    const mayUse = (right, table, record, records) => record !== undefined && permissions.some((permission) =>
        permission.adx_entitylogicalname === table && permission[`adx_${right}`] && isInScope(permission, record, records));

    // A column without a rule of its own follows the rule for all columns
    function mayUseColumn(right, table, name) {
        const column = name.replace(/^_(.*)_value$/, "$1").toLowerCase();
        return profiles.filter((profile) => profile.adx_tablename === table).every((profile) => {
            const rule = columnPermissions.find((candidate) => candidate.adx_columnname === column &&
                candidate.adx_columnpermissionprofileid === profile.adx_columnpermissionprofileid);
            return (rule ? rule.adx_permissions : profile.adx_allcolumnpermissions).includes(COLUMN_RIGHTS[right]);
        });
    }

    // Why the portal refuses a request, or undefined when it allows it
    function refusal({ method, table, id, columns, record, binds, isFetchXml }, records) {
        const right = { GET: "read", POST: "create", PATCH: "write" }[method];

        if (!isEnabled(table)) return `The Web API is off for ${table}`;
        // A known issue: only FetchXML can query a table whose permission has a parent
        const hasParent = permissions.some((permission) => permission.adx_entitylogicalname === table && parentOf(permission));
        if (method === "GET" && !id && !isFetchXml && hasParent) return "CDS error occurred.";
        const unlisted = columns.find((column) => !isListed(table, column));
        if (unlisted) return `The Web API is off for ${table}.${unlisted}`;
        const closed = columns.find((column) => !mayUseColumn(right, table, column));
        if (closed) return `No column permission to ${right} ${table}.${closed}`;

        // A list leaves out the records that are out of reach instead of refusing the request
        if (method === "GET" && !id) return undefined;
        const target = id ? findRecord(records, table, id) : record;
        if (!mayUse(right, table, target, records)) return `No permission to ${right} this ${table}`;

        // The documents disagree on which of the two records needs Append and which one Append To, so both need both
        for (const bind of binds) {
            const other = findRecord(records, bind.table, bind.id);
            const mayConnect = isEnabled(bind.table) && ["append", "appendto"].every((appendRight) =>
                mayUse(appendRight, table, target, records) && mayUse(appendRight, bind.table, other, records));
            if (!mayConnect) return `No permission to connect ${table} with this ${bind.table}`;
        }
        return undefined;
    }

    return { mayUse, refusal };
}

module.exports = { customerAccess };
