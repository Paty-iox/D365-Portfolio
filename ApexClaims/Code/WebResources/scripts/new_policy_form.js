var ApexClaims = window.ApexClaims || {};
/** @type {Record<string, (executionContext: Xrm.Events.EventContext) => void>} */
ApexClaims.Policy = ApexClaims.Policy || {};

(function () {
    "use strict";

    /** @param {Xrm.Events.EventContext} executionContext */
    this.onLoad = function (executionContext) {
        var formContext = executionContext.getFormContext();

        var customerAttribute = formContext.getAttribute("new_customerid");
        var coverageTypeAttribute = formContext.getAttribute("new_coveragetype");

        if (customerAttribute) {
            customerAttribute.removeOnChange(ApexClaims.Policy.setPolicyName);
            customerAttribute.addOnChange(ApexClaims.Policy.setPolicyName);
        }

        if (coverageTypeAttribute) {
            coverageTypeAttribute.removeOnChange(ApexClaims.Policy.setPolicyName);
            coverageTypeAttribute.addOnChange(ApexClaims.Policy.setPolicyName);
        }

        // An existing policy keeps its name until the customer or coverage type changes.
        var policyNameAttribute = formContext.getAttribute("new_policyname");
        if (policyNameAttribute && !policyNameAttribute.getValue()) {
            ApexClaims.Policy.setPolicyName(executionContext);
        }
    };

    /** @param {Xrm.Events.EventContext} executionContext */
    this.setPolicyName = function (executionContext) {
        var formContext = executionContext.getFormContext();

        var policyNameAttribute = formContext.getAttribute("new_policyname");
        if (!policyNameAttribute) {
            return;
        }

        /** @type {Xrm.Attributes.LookupAttribute | null} */
        var customerAttribute = formContext.getAttribute("new_customerid");
        var customerName = null;

        if (customerAttribute) {
            var customerValue = customerAttribute.getValue();
            if (customerValue && customerValue.length > 0) {
                customerName = customerValue[0].name;
                if (customerName) {
                    customerName = customerName.trim();
                }
            }
        }

        if (!customerName) {
            policyNameAttribute.setValue(null);
            return;
        }

        /** @type {Xrm.Attributes.OptionSetAttribute | null} */
        var coverageTypeAttribute = formContext.getAttribute("new_coveragetype");
        var coverageTypeLabel = coverageTypeAttribute ? coverageTypeAttribute.getText() : null;

        var policyName;
        if (coverageTypeLabel) {
            policyName = customerName + " - " + coverageTypeLabel + " Policy";
        } else {
            policyName = customerName + " Policy";
        }

        policyNameAttribute.setValue(policyName);
    };

}).call(ApexClaims.Policy);

// The policy form's OnLoad handler is registered under this name.
var InsureClaimPro = window.InsureClaimPro || {};
InsureClaimPro.Policy = ApexClaims.Policy;
