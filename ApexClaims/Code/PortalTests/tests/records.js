const NAME = "@OData.Community.Display.V1.FormattedValue";

const CUSTOMER_ID = "aaaaaaaa-0000-4000-8000-000000000001";
const OTHER_CUSTOMER_ID = "aaaaaaaa-0000-4000-8000-000000000002";

const policy = (values) => ({
    new_policyid: "bbbbbbbb-0000-4000-8000-000000000001",
    new_policynumber: "POL-000001",
    statuscode: 1,
    new_coveragetype: 100000000,
    new_coveragelimit: 50000,
    new_deductibleamount: 500,
    new_effectivestartdate: "2026-01-01T05:00:00Z",
    new_effectiveenddate: "2027-01-01T05:00:00Z",
    _new_customerid_value: CUSTOMER_ID,
    [`_new_customerid_value${NAME}`]: "Alex Sample",
    ...values
});

const claim = (values) => ({
    new_claimid: "cccccccc-0000-4000-8000-000000000001",
    new_claimnumber: "CLM-0001",
    new_claimtype: 100000000,
    statuscode: 100000003,
    new_incidentdate: "2026-12-22T02:00:00Z",
    new_incidentlocation: "1 Main St, New York",
    new_description: "A tree fell on the parked car during the storm last night.",
    new_estimatedamount: 1500,
    new_approvedamount: null,
    createdon: "2026-12-23T15:00:00Z",
    _new_policy_value: "bbbbbbbb-0000-4000-8000-000000000001",
    _new_customer_value: CUSTOMER_ID,
    [`_new_customer_value${NAME}`]: "Alex Sample",
    ...values
});

module.exports = { NAME, CUSTOMER_ID, OTHER_CUSTOMER_ID, policy, claim };
