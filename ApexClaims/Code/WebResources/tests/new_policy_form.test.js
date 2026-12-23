const { loadScript, createForm } = require("./fakeForm");

const AUTO = 100000000;
const contoso = [{ id: "{1}", name: " Contoso Ltd ", entityType: "account" }];

describe("ApexClaims.Policy", () => {
    let window;

    beforeEach(() => {
        window = loadScript("scripts/new_policy_form.js");
    });

    test("the form's registered handler name points to the same functions", () => {
        expect(window.InsureClaimPro.Policy).toBe(window.ApexClaims.Policy);
    });

    test("a new policy gets a name from its customer and coverage type", () => {
        const { executionContext, formContext } = createForm({ new_policyname: null, new_customerid: contoso, new_coveragetype: AUTO });
        const { onLoad } = window.InsureClaimPro.Policy;

        onLoad(executionContext);

        expect(formContext.attributes.new_policyname.value).toBe("Contoso Ltd - Auto Policy");
    });

    test("opening an existing policy leaves its name alone", () => {
        const { executionContext, formContext } = createForm({ new_policyname: "Imported name", new_customerid: contoso, new_coveragetype: AUTO });

        window.ApexClaims.Policy.onLoad(executionContext);

        expect(formContext.attributes.new_policyname.setValue).not.toHaveBeenCalled();
    });

    test.each(["new_customerid", "new_coveragetype"])("a change of %s sets the name again", (column) => {
        const { executionContext, formContext } = createForm({ new_policyname: "Old name", new_customerid: contoso, new_coveragetype: null });
        window.ApexClaims.Policy.onLoad(executionContext);

        formContext.attributes[column].onChange[0](executionContext);

        expect(formContext.attributes.new_policyname.value).toBe("Contoso Ltd Policy");
    });

    test("a second OnLoad, after the first save, does not register the handlers twice", () => {
        const { executionContext, formContext } = createForm({ new_policyname: null, new_customerid: contoso, new_coveragetype: AUTO });

        window.ApexClaims.Policy.onLoad(executionContext);
        window.ApexClaims.Policy.onLoad(executionContext);

        expect(formContext.attributes.new_customerid.onChange).toHaveLength(1);
        expect(formContext.attributes.new_coveragetype.onChange).toHaveLength(1);
    });

    test("the name is cleared with the customer", () => {
        const { executionContext, formContext } = createForm({ new_policyname: "Old name", new_customerid: null, new_coveragetype: AUTO });

        window.ApexClaims.Policy.setPolicyName(executionContext);

        expect(formContext.attributes.new_policyname.value).toBeNull();
    });

    test("a form without the columns does nothing", () => {
        const { executionContext } = createForm({});

        expect(() => window.ApexClaims.Policy.onLoad(executionContext)).not.toThrow();
    });
});
