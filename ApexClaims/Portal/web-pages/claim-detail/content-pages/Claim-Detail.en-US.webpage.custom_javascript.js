(function() {
    'use strict';

    var claimId = null;
    var claimData = null;

    var statusMap = {
        1: { label: 'Draft', class: 'status-draft' },
        2: { label: 'Denied', class: 'status-denied' },
        100000001: { label: 'Under Review', class: 'status-under-review' },
        100000002: { label: 'Fraud Review', class: 'status-fraud-review' },
        100000003: { label: 'Submitted', class: 'status-submitted' },
        100000004: { label: 'Approved', class: 'status-approved' },
        100000005: { label: 'Closed', class: 'status-closed' }
    };

    var typeMap = {
        100000000: 'Auto',
        100000001: 'Home',
        100000002: 'Commercial'
    };

    var coverageTypeMap = {
        100000000: 'Auto',
        100000001: 'Home',
        100000002: 'Commercial'
    };


    function init() {
        claimId = getClaimIdFromUrl();

        if (!claimId) {
            showError('No claim ID provided. Please select a claim from the dashboard.');
            return;
        }

        loadClaimDetails();
    }

    function getClaimIdFromUrl() {
        var urlParams = new URLSearchParams(window.location.search);
        return urlParams.get('id');
    }

    function getRequestVerificationToken() {
        // Try multiple methods to find the token

        // Method 1: Standard input
        var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
        if (tokenInput && tokenInput.value) {
            return tokenInput.value;
        }

        // Method 2: Try any form's token
        var formToken = document.querySelector('form input[name="__RequestVerificationToken"]');
        if (formToken && formToken.value) {
            return formToken.value;
        }

        // Method 3: Try meta tag
        var metaToken = document.querySelector('meta[name="csrf-token"]');
        if (metaToken && metaToken.content) {
            return metaToken.content;
        }

        // Method 4: Check window object
        if (window.__RequestVerificationToken) {
            return window.__RequestVerificationToken;
        }

        return '';
    }

    function showError(message) {
        document.getElementById('loading-container').style.display = 'none';
        document.getElementById('claim-content').style.display = 'none';
        document.getElementById('error-container').style.display = 'block';
        document.getElementById('error-message').textContent = message;
    }

    function showContent() {
        document.getElementById('loading-container').style.display = 'none';
        document.getElementById('error-container').style.display = 'none';
        document.getElementById('claim-content').style.display = 'block';
    }

    function loadClaimDetails() {
        var token = getRequestVerificationToken();

        // Fetch all claims and filter in JavaScript. The annotation of _new_customer_value holds the name of the customer.
        var apiUrl = '/_api/new_claims?$select=new_claimid,new_claimnumber,new_claimtype,statuscode,new_incidentdate,new_incidentlocation,new_description,new_estimatedamount,new_approvedamount,createdon,_new_policy_value,_new_customer_value&$orderby=createdon desc';

        fetch(apiUrl, {
            method: 'GET',
            credentials: 'same-origin',
            headers: {
                'Content-Type': 'application/json',
                '__RequestVerificationToken': token,
                'Prefer': 'odata.include-annotations="*"'
            }
        })
        .then(function(response) {
            if (!response.ok) {
                throw new Error('Failed to load claim details.');
            }
            return response.json();
        })
        .then(function(result) {
            // Find the claim with matching ID
            var claims = result.value || [];
            var data = null;
            for (var i = 0; i < claims.length; i++) {
                if (claims[i].new_claimid === claimId) {
                    data = claims[i];
                    break;
                }
            }

            if (!data) {
                throw new Error('Claim not found or you do not have permission to view it.');
            }

            claimData = data;

            // Load policy details if policy exists
            if (data._new_policy_value) {
                return loadPolicyDetails(data._new_policy_value, token);
            }
            return Promise.resolve();
        })
        .then(function() {
            renderClaimDetails();
            loadSignature();
            showContent();
        })
        .catch(function(error) {
            console.error('Error loading claim:', error);
            showError(error.message || 'Failed to load claim details. Please try again.');
        });
    }

    function loadPolicyDetails(policyId, token) {
        // Fetch all policies and filter in JS (must include $select)
        var apiUrl = '/_api/new_policies?$select=new_policyid,new_policynumber,new_coveragetype,new_coveragelimit,new_deductibleamount';

        return fetch(apiUrl, {
            method: 'GET',
            credentials: 'same-origin',
            headers: {
                'Content-Type': 'application/json',
                '__RequestVerificationToken': token
            }
        })
        .then(function(response) {
            if (!response.ok) {
                throw new Error('Failed to load policies.');
            }
            return response.json();
        })
        .then(function(result) {
            // Find matching policy
            var policies = result.value || [];
            for (var i = 0; i < policies.length; i++) {
                if (policies[i].new_policyid === policyId) {
                    claimData.policyData = policies[i];
                    return;
                }
            }
            document.getElementById('policy-not-available').style.display = 'block';
        })
        .catch(function(error) {
            // The rest of the claim can still be shown
            console.error('Error loading policy:', error);
            document.getElementById('policy-lookup-error').style.display = 'block';
        });
    }

    function renderClaimDetails() {
        // Header
        document.getElementById('claim-number').textContent = claimData.new_claimnumber || 'N/A';
        document.getElementById('created-date').textContent = 'Created ' + formatDate(claimData.createdon);

        // Policy Information
        if (claimData.policyData) {
            var policy = claimData.policyData;
            document.getElementById('policy-number').textContent = policy.new_policynumber || '-';
            document.getElementById('coverage-type').textContent = coverageTypeMap[policy.new_coveragetype] || '-';
            document.getElementById('coverage-limit').textContent = formatCurrency(policy.new_coveragelimit);
            document.getElementById('deductible').textContent = formatCurrency(policy.new_deductibleamount);
        }

        // Customer Information
        document.getElementById('customer-name').textContent = claimData['_new_customer_value@OData.Community.Display.V1.FormattedValue'] || '-';

        // Incident Details
        document.getElementById('incident-date').textContent = formatIncidentDate(claimData.new_incidentdate);
        document.getElementById('incident-location').textContent = claimData.new_incidentlocation || '-';
        document.getElementById('claim-type').textContent = typeMap[claimData.new_claimtype] || '-';
        document.getElementById('description').textContent = claimData.new_description || '-';

        // Financial Summary
        document.getElementById('estimated-amount').textContent = formatCurrency(claimData.new_estimatedamount);
        document.getElementById('approved-amount').textContent = formatCurrency(claimData.new_approvedamount);

        // Calculate deductible applied (if approved)
        if (claimData.statuscode === 100000004 && claimData.policyData) {
            document.getElementById('deductible-applied').textContent = formatCurrency(claimData.policyData.new_deductibleamount);
        } else {
            document.getElementById('deductible-applied').textContent = '-';
        }

        // Payment status based on claim status
        var paymentStatusMap = {
            1: 'Not Started',           // Draft
            2: 'Not Applicable',        // Denied
            100000001: 'Pending Review', // Under Review
            100000002: 'Under Investigation', // Fraud Review
            100000003: 'Pending Review', // Submitted
            100000004: 'Pending Payment', // Approved
            100000005: 'Paid'            // Closed
        };
        document.getElementById('payment-status').textContent = paymentStatusMap[claimData.statuscode] || '-';
    }

    function loadSignature() {
        var signatureUrl = '/_api/new_claims(' + claimId + ')/new_digitalsignature/$value';
        var token = getRequestVerificationToken();

        fetch(signatureUrl, {
            method: 'GET',
            credentials: 'same-origin',
            headers: {
                '__RequestVerificationToken': token
            }
        })
        .then(function(response) {
            if (!response.ok) {
                throw new Error('Failed to load signature.');
            }
            return response.blob();
        })
        .then(function(blob) {
            // The answer is empty when the claim has no signature
            if (blob.size === 0) return;

            document.getElementById('signature-image').src = URL.createObjectURL(blob);
            document.getElementById('signature-section').style.display = 'block';
        })
        .catch(function(error) {
            console.error('Error loading signature:', error);
            document.getElementById('signature-lookup-error').style.display = 'block';
        });
    }

    function formatDate(dateStr) {
        if (!dateStr) return '-';
        var date = new Date(dateStr);
        return date.toLocaleDateString('en-US', {
            month: 'short',
            day: 'numeric',
            year: 'numeric'
        });
    }

    // new_incidentdate has to be Time Zone Independent, so the date and time are shown as they are stored
    function formatIncidentDate(dateStr) {
        if (!dateStr) return '-';
        var date = new Date(dateStr);
        return date.toLocaleDateString('en-US', {
            month: 'short',
            day: 'numeric',
            year: 'numeric',
            timeZone: 'UTC'
        }) + ' at ' + date.toLocaleTimeString('en-US', {
            hour: 'numeric',
            minute: '2-digit',
            hour12: true,
            timeZone: 'UTC'
        });
    }

    function formatCurrency(value) {
        if (value === null || value === undefined) return '-';
        return '$' + parseFloat(value).toFixed(2).replace(/\d(?=(\d{3})+\.)/g, '$&,');
    }

    function escapeHtml(text) {
        if (!text) return '';
        var div = document.createElement('div');
        div.textContent = text;
        return div.innerHTML;
    }

    // Initialize when DOM is ready
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();
