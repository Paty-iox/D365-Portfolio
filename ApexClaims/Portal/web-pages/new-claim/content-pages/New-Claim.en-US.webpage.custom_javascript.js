(function() {
    'use strict';

    var config = {
        currentStep: 1,
        totalSteps: 5,
        claim: { id: null, sentAt: 0 },
        olderClaimIds: [],
        isSubmitting: false,
        policyData: null,
        policyCheck: 0,
        isCheckingPolicy: false,
        autoSaveInterval: 60000,
        autoSaveTimer: null,
        isDirty: false,
        photos: [],
        docs: [],
        removedFiles: { photo: [], doc: [] },
        hasSignature: false,
        isSignatureUploaded: false,
        keptUploads: {}
    };

    var maxFiles = 10;
    var maxFileSizeMB = 25;

    // The site has 4 minutes to answer a request, and Dataverse 2 minutes to save a record. An older request no longer saves anything.
    var maxSavingMinutes = 6;

    // The plugin ClaimPortalRules no longer lets a stored signature or file be replaced once its record is 30 minutes old.
    // The page counts from the answer to the request for the record, and the record can be some minutes older.
    var replaceableMinutes = 30 - maxSavingMinutes;

    // The site gives every error of Dataverse this code and the same general text
    var dataverseErrorCode = '9004010D';

    var policyStatusMap = {
        1: { label: 'Active', class: 'active' },
        2: { label: 'Expired', class: 'expired', warning: 'This policy has expired.' },
        100000001: { label: 'Pending', class: 'pending', warning: 'This policy is not active yet.' },
        100000002: { label: 'Cancelled', class: 'cancelled', warning: 'This policy is cancelled.' }
    };

    var damagePhotoType = 100000000;
    var otherDocumentType = 100000004;

    // Damage photos have their own upload zone, so that type is not offered here
    var documentTypes = [
        { value: 100000003, label: 'Police Report' },
        { value: 100000002, label: 'Receipt' },
        { value: 100000001, label: 'ID Document' },
        { value: otherDocumentType, label: 'Other' }
    ];

    var elements = {};

    function init() {
        cacheElements();
        bindEvents();
        initSignaturePad();
        initFileUpload();
    }

    function cacheElements() {
        elements.wizard = document.getElementById('claim-wizard');
        elements.stepPanels = document.querySelectorAll('.step-panel');
        elements.progressSteps = document.querySelectorAll('.progress-step');
        elements.progressLines = document.querySelectorAll('.progress-line');
        elements.btnPrevious = document.getElementById('btn-previous');
        elements.btnNext = document.getElementById('btn-next');
        elements.btnSubmit = document.getElementById('btn-submit');

        elements.policyNumber = document.getElementById('policy-number');
        elements.policySpinner = document.getElementById('policy-spinner');
        elements.policyStatus = document.getElementById('policy-status');
        elements.policyCard = document.getElementById('policy-card');
        elements.policyWarning = document.getElementById('policy-warning');
        elements.incidentDate = document.getElementById('incident-date');
        elements.incidentTime = document.getElementById('incident-time');
        elements.claimType = document.getElementById('claim-type');
        elements.incidentLocation = document.getElementById('incident-location');
        elements.description = document.getElementById('description');
        elements.estimatedAmount = document.getElementById('estimated-amount');
        elements.consentCheckbox = document.getElementById('consent-checkbox');
        elements.signaturePad = document.getElementById('signature-pad');
    }

    function bindEvents() {
        elements.btnPrevious.addEventListener('click', goToPreviousStep);
        elements.btnNext.addEventListener('click', goToNextStep);
        elements.btnSubmit.addEventListener('click', submitClaim);

        document.querySelectorAll('.btn-edit').forEach(function(btn) {
            btn.addEventListener('click', function() {
                var step = parseInt(this.getAttribute('data-goto-step'));
                goToStep(step);
            });
        });

        if (elements.policyNumber) {
            var debounceTimer;
            elements.policyNumber.addEventListener('input', function() {
                clearTimeout(debounceTimer);
                resetPolicy();
                if (!this.value.trim()) return;

                setCheckingPolicy(true);
                debounceTimer = setTimeout(function() {
                    validatePolicy();
                }, 500);
            });
        }

        if (elements.description) {
            elements.description.addEventListener('input', function() {
                document.getElementById('description-count').textContent = this.value.length;
            });
        }

        document.getElementById('clear-signature').addEventListener('click', clearSignature);
    }

    function goToStep(step) {
        // What is being sent must not change on the way
        if (step < 1 || step > config.totalSteps || config.isSubmitting) return;

        config.currentStep = step;

        elements.stepPanels.forEach(function(panel) {
            panel.classList.remove('active');
            if (parseInt(panel.getAttribute('data-step')) === step) {
                panel.classList.add('active');
            }
        });

        updateProgressIndicator();
        updateNavigationButtons();

        if (step === 5) {
            populateReviewStep();
        }

        elements.wizard.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }

    function goToPreviousStep() {
        if (config.currentStep > 1) {
            goToStep(config.currentStep - 1);
        }
    }

    function goToNextStep() {
        if (!validateStep(config.currentStep)) {
            return;
        }

        if (config.currentStep < config.totalSteps) {
            goToStep(config.currentStep + 1);
        }
    }

    function updateProgressIndicator() {
        elements.progressSteps.forEach(function(stepEl, index) {
            var stepNum = index + 1;
            stepEl.classList.remove('active', 'completed');

            if (stepNum === config.currentStep) {
                stepEl.classList.add('active');
            } else if (stepNum < config.currentStep) {
                stepEl.classList.add('completed');
                stepEl.querySelector('.step-circle').innerHTML = '✓';
            } else {
                stepEl.querySelector('.step-circle').innerHTML = stepNum;
            }
        });

        elements.progressLines.forEach(function(line, index) {
            if (index < config.currentStep - 1) {
                line.classList.add('completed');
            } else {
                line.classList.remove('completed');
            }
        });
    }

    function updateNavigationButtons() {
        elements.btnPrevious.disabled = config.currentStep === 1;
        elements.btnNext.disabled = config.currentStep === 1 && config.isCheckingPolicy;

        if (config.currentStep === config.totalSteps) {
            elements.btnNext.style.display = 'none';
            elements.btnSubmit.style.display = 'inline-flex';
        } else {
            elements.btnNext.style.display = 'inline-flex';
            elements.btnSubmit.style.display = 'none';
        }
    }

    function validateStep(step) {
        clearAllErrors();
        var isValid = true;

        switch(step) {
            case 1:
                if (!config.policyData) {
                    showError('policy-error', 'Please enter and validate your policy number');
                    isValid = false;
                }
                break;
            case 2:
                if (!elements.incidentDate.value) {
                    showError('incident-date-error', 'Incident date is required');
                    isValid = false;
                }
                if (!elements.incidentTime.value) {
                    showError('incident-time-error', 'Incident time is required');
                    isValid = false;
                }
                if (!elements.claimType.value) {
                    showError('claim-type-error', 'Please select a claim type');
                    isValid = false;
                }
                if (!elements.incidentLocation.value.trim()) {
                    showError('incident-location-error', 'Incident location is required');
                    isValid = false;
                }
                break;
            case 3:
                if (!elements.description.value.trim()) {
                    showError('description-error', 'Description is required');
                    isValid = false;
                } else if (elements.description.value.trim().length < 50) {
                    showError('description-error', 'Please provide at least 50 characters');
                    isValid = false;
                }
                if (!elements.estimatedAmount.value) {
                    showError('estimated-amount-error', 'Estimated amount is required');
                    isValid = false;
                } else if (parseFloat(elements.estimatedAmount.value) < 0) {
                    showError('estimated-amount-error', 'Estimated amount cannot be negative');
                    isValid = false;
                }
                break;
            case 4:
                if (config.photos.length === 0) {
                    showError('photo-error', 'At least one damage photo is required');
                    isValid = false;
                }
                break;
            case 5:
                if (!config.hasSignature) {
                    showError('signature-error', 'Please provide your signature');
                    isValid = false;
                }
                if (!elements.consentCheckbox.checked) {
                    showError('consent-error', 'You must agree to the certification statement');
                    isValid = false;
                }
                break;
        }

        return isValid;
    }

    function showError(elementId, message) {
        var errorEl = document.getElementById(elementId);
        if (errorEl) {
            errorEl.textContent = message;
            errorEl.classList.add('show');
        }
    }

    function clearError(elementId) {
        var errorEl = document.getElementById(elementId);
        errorEl.textContent = '';
        errorEl.classList.remove('show');
    }

    function clearAllErrors() {
        document.querySelectorAll('.field-error').forEach(function(el) {
            el.textContent = '';
            el.classList.remove('show');
        });
    }

    // A policy belongs to the number in the box. When the number changes, the policy goes, and so do answers that are still on their way.
    function resetPolicy() {
        config.policyData = null;
        config.policyCheck++;
        setCheckingPolicy(false);
        elements.policyCard.style.display = 'none';
        elements.policyWarning.style.display = 'none';
        elements.policyStatus.innerHTML = '';
        elements.policyNumber.classList.remove('valid', 'error');
        clearError('policy-error');
    }

    function setCheckingPolicy(isChecking) {
        config.isCheckingPolicy = isChecking;
        elements.policySpinner.style.display = isChecking ? 'inline' : 'none';
        updateNavigationButtons();
    }

    function validatePolicy() {
        var policyNumber = elements.policyNumber.value.trim();
        var check = config.policyCheck;
        var token = getRequestVerificationToken();
        // Query policy with primary key and _new_customerid_value for lookup (returns formatted name via OData annotation)
        var apiUrl = '/_api/new_policies?$select=new_policyid,new_policynumber,statuscode,new_coveragetype,new_coveragelimit,new_deductibleamount,new_effectivestartdate,new_effectiveenddate,_new_customerid_value&$filter=new_policynumber eq \'' + encodeURIComponent(policyNumber.replace(/'/g, "''")) + '\'';

        fetch(apiUrl, {
            method: 'GET',
            headers: {
                'Content-Type': 'application/json',
                '__RequestVerificationToken': token,
                'Prefer': 'odata.include-annotations="*"'
            }
        })
        .then(function(response) {
            if (!response.ok) throw new Error('API request failed');
            return response.json();
        })
        .then(function(result) {
            if (check !== config.policyCheck) return;
            setCheckingPolicy(false);

            if (result.value && result.value.length > 0) {
                var policy = result.value[0];
                config.policyData = policy;
                displayPolicyCard(policy);
                elements.policyStatus.innerHTML = '✓';
                elements.policyStatus.className = 'input-status valid';
                elements.policyNumber.classList.add('valid');

                if (policy.new_coveragetype) {
                    elements.claimType.value = policy.new_coveragetype;
                }
            } else {
                elements.policyStatus.innerHTML = '✕';
                elements.policyStatus.className = 'input-status invalid';
                elements.policyNumber.classList.add('error');
                showError('policy-error', 'Policy not found');
            }
        })
        .catch(function(error) {
            if (check !== config.policyCheck) return;
            console.error('Policy validation error:', error);
            setCheckingPolicy(false);
            showError('policy-error', 'Unable to validate policy');
        });
    }

    function displayPolicyCard(policy) {
        var coverageTypes = { 100000000: 'Auto', 100000001: 'Home', 100000002: 'Commercial' };

        // Get customer name from OData annotation
        var customerName = policy['_new_customerid_value@OData.Community.Display.V1.FormattedValue'] || 'Policy Holder';
        document.getElementById('policy-customer-name').textContent = customerName;
        document.getElementById('policy-coverage-type').textContent = coverageTypes[policy.new_coveragetype] || '-';
        document.getElementById('policy-coverage-limit').textContent = '$' + formatCurrency(policy.new_coveragelimit || 0);
        document.getElementById('policy-deductible').textContent = '$' + formatCurrency(policy.new_deductibleamount || 0);
        document.getElementById('policy-effective-period').textContent = formatDate(policy.new_effectivestartdate) + ' - ' + formatDate(policy.new_effectiveenddate);

        var status = policyStatusMap[policy.statuscode] || { label: 'Unknown', class: '' };
        var statusEl = document.getElementById('policy-card-status');
        statusEl.textContent = status.label;
        statusEl.className = 'policy-card-status ' + status.class;
        document.getElementById('policy-warning-reason').textContent = status.warning || '';
        elements.policyWarning.style.display = status.warning ? 'flex' : 'none';

        elements.policyCard.style.display = 'block';
    }

    function initFileUpload() {
        var photoZone = document.getElementById('photo-upload-zone');
        var photoInput = document.getElementById('photo-input');
        var docZone = document.getElementById('doc-upload-zone');
        var docInput = document.getElementById('doc-input');

        photoZone.addEventListener('click', function() { photoInput.click(); });
        docZone.addEventListener('click', function() { docInput.click(); });

        photoZone.addEventListener('dragover', function(e) { e.preventDefault(); this.classList.add('drag-over'); });
        photoZone.addEventListener('dragleave', function() { this.classList.remove('drag-over'); });
        photoZone.addEventListener('drop', function(e) { e.preventDefault(); this.classList.remove('drag-over'); handleFiles(e.dataTransfer.files, 'photo'); });

        docZone.addEventListener('dragover', function(e) { e.preventDefault(); this.classList.add('drag-over'); });
        docZone.addEventListener('dragleave', function() { this.classList.remove('drag-over'); });
        docZone.addEventListener('drop', function(e) { e.preventDefault(); this.classList.remove('drag-over'); handleFiles(e.dataTransfer.files, 'doc'); });

        photoInput.addEventListener('change', function() { handleFiles(this.files, 'photo'); this.value = ''; });
        docInput.addEventListener('change', function() { handleFiles(this.files, 'doc'); this.value = ''; });
    }

    function handleFiles(files, type) {
        var preview = document.getElementById(type + '-preview');
        var fileArray = type === 'photo' ? config.photos : config.docs;
        var tooLarge = [];
        var tooMany = [];

        for (var i = 0; i < files.length; i++) {
            var file = files[i];
            if (file.size > maxFileSizeMB * 1024 * 1024) {
                tooLarge.push(file.name);
                continue;
            }
            if (fileArray.length >= maxFiles) {
                tooMany.push(file.name);
                continue;
            }

            var fileObj = takeBackFile(file, type) || {
                id: 'file_' + Date.now() + '_' + i,
                file: file,
                name: file.name,
                type: type === 'photo' ? damagePhotoType : otherDocumentType,
                record: { id: null, sentAt: 0 },
                isUploaded: false
            };
            fileArray.push(fileObj);

            var entry = document.createElement('div');
            entry.className = 'upload-entry';
            entry.id = 'upload-' + fileObj.id;

            var item = document.createElement('div');
            item.className = 'upload-item';
            entry.appendChild(item);

            if (file.type.startsWith('image/')) {
                var img = document.createElement('img');
                var reader = new FileReader();
                reader.onload = (function(imgEl) {
                    return function(e) { imgEl.src = e.target.result; };
                })(img);
                reader.readAsDataURL(file);
                item.appendChild(img);
            } else {
                var icon = document.createElement('div');
                icon.className = 'file-icon';
                icon.textContent = '📄';
                item.appendChild(icon);
            }

            var name = document.createElement('span');
            name.className = 'file-name';
            name.textContent = file.name.length > 15 ? file.name.substring(0, 12) + '...' : file.name;
            item.appendChild(name);

            var removeBtn = document.createElement('button');
            removeBtn.className = 'remove-btn';
            removeBtn.innerHTML = '×';
            removeBtn.onclick = (function(fid, ftype) {
                return function(e) {
                    e.stopPropagation();
                    removeFile(fid, ftype);
                };
            })(fileObj.id, type);
            item.appendChild(removeBtn);

            if (type === 'doc') {
                entry.appendChild(createTypeSelect(fileObj));
            }

            preview.appendChild(entry);
        }

        showSkippedFiles(type + '-error', tooLarge, tooMany);
    }

    function createTypeSelect(fileObj) {
        var select = document.createElement('select');
        select.className = 'document-type';
        select.setAttribute('aria-label', 'Type of ' + fileObj.name);
        documentTypes.forEach(function(documentType) {
            var option = document.createElement('option');
            option.value = documentType.value;
            option.textContent = documentType.label;
            select.appendChild(option);
        });
        select.value = fileObj.type;
        select.disabled = fileObj.record.sentAt > 0;
        select.addEventListener('change', function() {
            fileObj.type = parseInt(this.value);
        });
        return select;
    }

    function showSkippedFiles(elementId, tooLarge, tooMany) {
        var messages = [];
        if (tooLarge.length > 0) {
            messages.push('Files can have up to ' + maxFileSizeMB + 'MB. Not added: ' + tooLarge.join(', ') + '.');
        }
        if (tooMany.length > 0) {
            messages.push('You can upload up to ' + maxFiles + ' files. Not added: ' + tooMany.join(', ') + '.');
        }

        if (messages.length > 0) {
            showError(elementId, messages.join(' '));
        } else {
            clearError(elementId);
        }
    }

    function removeFile(fileId, type) {
        var fileArray = type === 'photo' ? config.photos : config.docs;
        var index = fileArray.findIndex(function(f) { return f.id === fileId; });
        if (index > -1) config.removedFiles[type].push(fileArray.splice(index, 1)[0]);

        var item = document.getElementById('upload-' + fileId);
        if (item) item.remove();
    }

    // A file that is removed and added again goes on with its record
    function takeBackFile(file, type) {
        var removedFiles = config.removedFiles[type];
        var index = removedFiles.findIndex(function(removed) {
            return removed.name === file.name && removed.file.size === file.size;
        });
        if (index === -1) return null;

        var fileObj = removedFiles.splice(index, 1)[0];
        fileObj.file = file;
        return fileObj;
    }

    function initSignaturePad() {
        var canvas = elements.signaturePad;
        if (!canvas) return;

        var ctx = canvas.getContext('2d');
        var isDrawing = false;
        var lastX = 0, lastY = 0;

        ctx.strokeStyle = '#000000';
        ctx.lineWidth = 2;
        ctx.lineCap = 'round';
        ctx.fillStyle = '#ffffff';
        ctx.fillRect(0, 0, canvas.width, canvas.height);

        function getPos(e) {
            var rect = canvas.getBoundingClientRect();
            var clientX = e.clientX || (e.touches && e.touches[0].clientX);
            var clientY = e.clientY || (e.touches && e.touches[0].clientY);
            return {
                x: (clientX - rect.left) * (canvas.width / rect.width),
                y: (clientY - rect.top) * (canvas.height / rect.height)
            };
        }

        canvas.addEventListener('mousedown', function(e) {
            isDrawing = true;
            var pos = getPos(e);
            lastX = pos.x;
            lastY = pos.y;
        });

        canvas.addEventListener('mousemove', function(e) {
            if (!isDrawing || config.isSubmitting) return;
            var pos = getPos(e);
            ctx.beginPath();
            ctx.moveTo(lastX, lastY);
            ctx.lineTo(pos.x, pos.y);
            ctx.stroke();
            lastX = pos.x;
            lastY = pos.y;
            config.hasSignature = true;
            config.isSignatureUploaded = false;
        });

        canvas.addEventListener('mouseup', function() { isDrawing = false; });
        canvas.addEventListener('mouseout', function() { isDrawing = false; });

        canvas.addEventListener('touchstart', function(e) {
            e.preventDefault();
            isDrawing = true;
            var pos = getPos(e);
            lastX = pos.x;
            lastY = pos.y;
        });

        canvas.addEventListener('touchmove', function(e) {
            e.preventDefault();
            if (!isDrawing || config.isSubmitting) return;
            var pos = getPos(e);
            ctx.beginPath();
            ctx.moveTo(lastX, lastY);
            ctx.lineTo(pos.x, pos.y);
            ctx.stroke();
            lastX = pos.x;
            lastY = pos.y;
            config.hasSignature = true;
            config.isSignatureUploaded = false;
        });

        canvas.addEventListener('touchend', function() { isDrawing = false; });
    }

    function clearSignature() {
        if (config.isSubmitting) return;

        var canvas = elements.signaturePad;
        var ctx = canvas.getContext('2d');
        ctx.fillStyle = '#ffffff';
        ctx.fillRect(0, 0, canvas.width, canvas.height);
        config.hasSignature = false;
    }

    function populateReviewStep() {
        var coverageTypes = { 100000000: 'Auto', 100000001: 'Home', 100000002: 'Commercial' };

        var reviewPolicy = document.getElementById('review-policy');
        if (config.policyData) {
            reviewPolicy.innerHTML =
                '<div class="review-row"><span class="review-label">Policy Number:</span><span class="review-value">' + (escapeHtml(config.policyData.new_policynumber) || '-') + '</span></div>' +
                '<div class="review-row"><span class="review-label">Customer:</span><span class="review-value">' + (escapeHtml(config.policyData['_new_customerid_value@OData.Community.Display.V1.FormattedValue']) || 'Policy Holder') + '</span></div>' +
                '<div class="review-row"><span class="review-label">Coverage Type:</span><span class="review-value">' + (coverageTypes[config.policyData.new_coveragetype] || '-') + '</span></div>';
        }

        var reviewIncident = document.getElementById('review-incident');
        reviewIncident.innerHTML =
            '<div class="review-row"><span class="review-label">Date & Time:</span><span class="review-value">' + formatDate(elements.incidentDate.value) + ' at ' + elements.incidentTime.value + '</span></div>' +
            '<div class="review-row"><span class="review-label">Claim Type:</span><span class="review-value">' + (coverageTypes[elements.claimType.value] || '-') + '</span></div>' +
            '<div class="review-row"><span class="review-label">Location:</span><span class="review-value">' + escapeHtml(elements.incidentLocation.value) + '</span></div>';

        var reviewDescription = document.getElementById('review-description');
        reviewDescription.innerHTML =
            '<div class="review-row"><span class="review-label">Description:</span><span class="review-value">' + escapeHtml(elements.description.value) + '</span></div>' +
            '<div class="review-row"><span class="review-label">Estimated Amount:</span><span class="review-value">$' + formatCurrency(elements.estimatedAmount.value) + '</span></div>';

        var reviewDocuments = document.getElementById('review-documents');
        reviewDocuments.innerHTML =
            '<div class="review-row"><span class="review-label">Damage Photos:</span><span class="review-value">' + config.photos.length + ' file(s)</span></div>' +
            '<div class="review-row"><span class="review-label">Other Documents:</span><span class="review-value">' + config.docs.length + ' file(s)</span></div>';
    }

    function submitClaim() {
        if (!validateStep(5)) return;

        config.isSubmitting = true;
        elements.btnSubmit.disabled = true;
        elements.btnSubmit.innerHTML = '⟳ Submitting...';

        var token = getRequestVerificationToken();

        // Each step skips what an earlier click has finished, so a click after a failed upload goes on with the same claim
        createClaim(token)
        .then(function() {
            elements.btnSubmit.innerHTML = '⟳ Uploading signature...';
            return uploadSignature(token);
        })
        .then(function() {
            elements.btnSubmit.innerHTML = '⟳ Uploading files...';
            return uploadAllFiles(token);
        })
        .then(function() {
            var message = 'Your claim has been submitted successfully!';
            var keptNames = Object.values(config.keptUploads);
            if (keptNames.length > 0) {
                message += '\n\nAlready stored earlier, so not replaced: ' + keptNames.join(', ') +
                    '. Contact your claims adjuster if this has to change.';
            }
            alert(message);
            window.location.href = '/';
        })
        .catch(function(error) {
            console.error('Claim submission error:', error);
            config.isSubmitting = false;
            elements.btnSubmit.innerHTML = '✈ Submit Claim';
            elements.btnSubmit.disabled = false;

            if (config.claim.id) {
                alert('Your claim is saved, but the upload is not complete.\n\n' + error.message +
                    '\n\nClick Submit Claim to send only what is missing. To go on without a file that keeps failing, remove it in the Documents step. The claim may still list its name.');
            } else if (config.claim.sentAt) {
                alert('Your claim may be saved already.\n\n' + error.message +
                    '\n\nClick Submit Claim to go on. A claim that is saved is not sent a second time. If this message keeps coming back, check your claims dashboard before you start again.');
            } else {
                alert('Error submitting claim: ' + error.message);
            }
        });
    }

    function createClaim(token) {
        // The lookups are set here, so that the table permissions check the customer and the policy
        var claimData = {
            'new_incidentdate': getIncidentDateTime(),
            'new_claimtype': parseInt(elements.claimType.value),
            'new_incidentlocation': elements.incidentLocation.value.trim(),
            'new_description': elements.description.value.trim(),
            'new_estimatedamount': parseFloat(elements.estimatedAmount.value),
            'new_Customer@odata.bind': '/contacts(' + config.policyData._new_customerid_value + ')',
            'new_Policy@odata.bind': '/new_policies(' + config.policyData.new_policyid + ')',
            'statuscode': 100000003  // Submitted
        };

        return rememberOlderClaims(claimData, token)
        .then(function() {
            return saveRecord(config.claim, '/_api/new_claims', claimData, token, function() {
                return findClaim(claimData, token);
            });
        })
        .finally(lockClaimFields);
    }

    // A claim that is there before the first request is not the one that is sent, even when it has the same values
    function rememberOlderClaims(claimData, token) {
        if (config.claim.sentAt) return Promise.resolve();

        return getSimilarClaims(claimData, token)
        .then(function(claims) {
            config.olderClaimIds = claims.map(function(claim) { return claim.new_claimid; });
        });
    }

    function findClaim(claimData, token) {
        return getSimilarClaims(claimData, token)
        .then(function(claims) {
            var saved = claims.find(function(claim) {
                return claim.new_description === claimData.new_description && config.olderClaimIds.indexOf(claim.new_claimid) === -1;
            });
            return saved && saved.new_claimid;
        });
    }

    // The customer's claims for the same policy and incident time. The table permission leaves out the claims of others.
    function getSimilarClaims(claimData, token) {
        var filter = '_new_policy_value eq ' + config.policyData.new_policyid + ' and new_incidentdate eq ' + claimData.new_incidentdate +
            ' and new_claimid ne ' + getUnusedId();

        return getRecords('/_api/new_claims?$select=new_claimid,new_description&$filter=' + encodeURIComponent(filter), token);
    }

    // The site can answer the same query from its cache for up to 15 minutes. Leaving out an id that no record has makes each query a new one.
    function getUnusedId() {
        return '00000000-0000-0000-0000-' + String(Date.now()).slice(-12);
    }

    // new_incidentdate has to be Time Zone Independent. Dataverse then keeps the date and time as the customer enters them, whatever the Z says.
    function getIncidentDateTime() {
        return elements.incidentDate.value + 'T' + elements.incidentTime.value + ':00Z';
    }

    // A claim that may be saved is not sent with other values, so a change in steps 1 to 3 would be lost without notice
    function lockClaimFields() {
        elements.stepPanels.forEach(function(panel) {
            if (parseInt(panel.getAttribute('data-step')) > 3) return;
            panel.querySelectorAll('input, select, textarea').forEach(function(field) {
                field.disabled = config.claim.sentAt > 0;
            });
        });
    }

    // Saves a record once. When an answer gets lost, the site may have saved the record or may still be saving it.
    // So the next try looks for the record, and sends it again only when the last request can no longer save it.
    function saveRecord(record, url, data, token, findSavedId) {
        if (record.id) return Promise.resolve();

        var mayStillBeSaving = Date.now() - record.sentAt < maxSavingMinutes * 60000;

        return (record.sentAt ? findSavedId() : Promise.resolve())
        .then(function(savedId) {
            if (savedId) return savedId;
            if (mayStillBeSaving) throw new Error('The site may still be saving it. Please try again in a few minutes.');
            return sendRecord(record, url, data, token);
        })
        .then(function(id) {
            record.id = id;
        });
    }

    function sendRecord(record, url, data, token) {
        record.sentAt = Date.now();

        return request(url, {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                '__RequestVerificationToken': token
            },
            body: JSON.stringify(data)
        })
        .then(function(response) {
            if (response.ok) return getCreatedId(response);

            // A refused record is not saved. After a server error that is not certain.
            if (response.status < 500) record.sentAt = 0;
            return throwApiError(response);
        })
        .finally(function() {
            // The request can reach the site as long as the page waits for the answer
            if (record.sentAt) record.sentAt = Date.now();
        });
    }

    function getRecords(url, token) {
        return request(url, {
            headers: {
                'Accept': 'application/json',
                '__RequestVerificationToken': token
            }
        })
        .then(function(response) {
            if (!response.ok) return throwApiError(response);
            return response.json().catch(function() {
                throw new Error('The site answered with an error.');
            });
        })
        .then(function(result) {
            return result.value;
        });
    }

    // Browsers describe a lost connection in words that do not help a customer
    function request(url, options) {
        return fetch(url, options).catch(function() {
            throw new Error('The site did not answer.');
        });
    }

    // Power Pages returns the id of a new record in the header entityid, Dataverse its address in OData-EntityId
    function getCreatedId(response) {
        var header = response.headers.get('entityid') || response.headers.get('OData-EntityId') || '';
        var id = /[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}/i.exec(header);
        if (!id) throw new Error('The site did not return the ID of the new record.');
        return id[0];
    }

    // The Web API describes an error as { error: { code, message } }. Other answers, such as an HTML page, are not for the customer.
    function throwApiError(response) {
        return response.text().then(function(text) {
            var message;
            try {
                var error = JSON.parse(text).error;
                message = error.code === dataverseErrorCode
                    ? 'The claims system could not process this. If it keeps happening, contact your claims adjuster.'
                    : error.message;
            } catch (e) {
                message = null;
            }
            throw new Error(message || 'The site answered with an error.');
        });
    }

    // An upload whose answer got lost may be stored already. When it is too old to be replaced, every further upload fails,
    // so the claim keeps the stored one, and the customer reads its name at the end.
    function checkUpload(response, record, name, isStored) {
        // A signature that was kept can be sent again, because the customer can sign again
        delete config.keptUploads[record.id];
        if (response.ok) return Promise.resolve();

        var isReplaceable = Date.now() - record.sentAt < replaceableMinutes * 60000;

        return (isReplaceable ? Promise.resolve(false) : isStored())
        .catch(function() {
            // The error of the upload is the one to show
            return false;
        })
        .then(function(isKept) {
            if (!isKept) return throwApiError(response);
            // By record, because files can have the same name
            config.keptUploads[record.id] = name;
        });
    }

    function uploadSignature(token) {
        if (config.isSignatureUploaded) return Promise.resolve();

        var canvas = elements.signaturePad;

        // Convert canvas to blob
        return new Promise(function(resolve, reject) {
            canvas.toBlob(function(blob) {
                if (blob) {
                    resolve(blob);
                } else {
                    reject(new Error('Failed to capture signature'));
                }
            }, 'image/png');
        })
        .then(function(blob) {
            // Upload signature to claim's image column
            return request('/_api/new_claims(' + config.claim.id + ')/new_digitalsignature', {
                method: 'PATCH',
                headers: {
                    'Content-Type': 'application/octet-stream',
                    '__RequestVerificationToken': token,
                    'x-ms-file-name': 'signature.png'
                },
                body: blob
            });
        })
        .then(function(response) {
            return checkUpload(response, config.claim, 'Signature', function() { return isSignatureStored(token); });
        })
        .then(function() {
            config.isSignatureUploaded = true;
        })
        .catch(function(error) {
            throw new Error('Signature: ' + error.message);
        });
    }

    function isSignatureStored(token) {
        return request('/_api/new_claims(' + config.claim.id + ')/new_digitalsignature/$value', {
            headers: { '__RequestVerificationToken': token }
        })
        .then(function(response) {
            return response.ok ? response.blob() : new Blob();
        })
        .then(function(blob) {
            // Without a signature the answer is empty. A page, such as the one for signing in, is no signature either.
            return blob.size > 0 && blob.type.indexOf('text/html') !== 0;
        });
    }

    function uploadAllFiles(token) {
        var missingFiles = config.photos.concat(config.docs).filter(function(fileObj) {
            return !fileObj.isUploaded;
        });

        // Upload files sequentially
        return missingFiles.reduce(function(promise, fileObj) {
            return promise.then(function() {
                return uploadSingleFile(fileObj, token).catch(function(error) {
                    throw new Error(fileObj.name + ': ' + error.message);
                });
            });
        }, Promise.resolve());
    }

    function uploadSingleFile(fileObj, token) {
        // Step 1: Create document record
        return createDocument(fileObj, token)
        .then(function() {
            // Step 2: Upload file content
            return readFileAsBase64(fileObj.file);
        })
        .then(function(base64Content) {
            // Upload file to the file column
            return request('/_api/new_claimdocuments(' + fileObj.record.id + ')/new_file', {
                method: 'PATCH',
                headers: {
                    'Content-Type': 'application/octet-stream',
                    '__RequestVerificationToken': token,
                    'x-ms-file-name': encodeURIComponent(fileObj.name)
                },
                body: base64ToBlob(base64Content, fileObj.file.type)
            });
        })
        .then(function(response) {
            return checkUpload(response, fileObj.record, fileObj.name, function() { return isFileStored(fileObj, token); });
        })
        .then(function() {
            fileObj.isUploaded = true;
            document.querySelector('#upload-' + fileObj.id + ' .remove-btn').remove();
        });
    }

    function isFileStored(fileObj, token) {
        return getDocuments(token)
        .then(function(records) {
            return records.some(function(record) {
                return record.new_claimdocumentid === fileObj.record.id && record.new_file;
            });
        });
    }

    function createDocument(fileObj, token) {
        var docData = {
            'new_documentname': fileObj.name,
            'new_documenttype': fileObj.type,
            'new_Claim@odata.bind': '/new_claims(' + config.claim.id + ')',
            'new_filesize': fileObj.file.size,  // File size in bytes
            'new_mimetype': fileObj.file.type   // MIME type (e.g., "image/jpeg")
        };

        return saveRecord(fileObj.record, '/_api/new_claimdocuments', docData, token, function() {
            return findDocument(fileObj, token);
        })
        .finally(function() {
            // The type is saved with the record
            var typeSelect = document.querySelector('#upload-' + fileObj.id + ' .document-type');
            if (typeSelect) typeSelect.disabled = fileObj.record.sentAt > 0;
        });
    }

    // Power Pages has a known issue with OData queries on a table whose permission has a parent, so this is FetchXML
    function getDocuments(token) {
        var fetchXml = '<fetch><entity name="new_claimdocument">' +
            '<attribute name="new_claimdocumentid" /><attribute name="new_documentname" />' +
            '<attribute name="new_documenttype" /><attribute name="new_filesize" /><attribute name="new_file" />' +
            '<filter><condition attribute="new_claim" operator="eq" value="' + config.claim.id + '" />' +
            '<condition attribute="new_claimdocumentid" operator="ne" value="' + getUnusedId() + '" /></filter>' +
            '</entity></fetch>';

        return getRecords('/_api/new_claimdocuments?fetchXml=' + encodeURIComponent(fetchXml), token);
    }

    function findDocument(fileObj, token) {
        // Files can have the same name, so the records of the others are left out, also those of removed files
        var otherFiles = config.photos.concat(config.docs, config.removedFiles.photo, config.removedFiles.doc);
        var otherIds = otherFiles.map(function(other) { return other.record.id; });

        return getDocuments(token)
        .then(function(records) {
            var saved = records.find(function(record) {
                return record.new_documentname === fileObj.name && record.new_documenttype === fileObj.type &&
                    record.new_filesize === fileObj.file.size && otherIds.indexOf(record.new_claimdocumentid) === -1;
            });
            return saved && saved.new_claimdocumentid;
        });
    }

    function readFileAsBase64(file) {
        return new Promise(function(resolve, reject) {
            var reader = new FileReader();
            reader.onload = function() {
                // Remove data URL prefix to get just base64
                var base64 = reader.result.split(',')[1];
                resolve(base64);
            };
            reader.onerror = function() {
                reject(new Error('Failed to read file'));
            };
            reader.readAsDataURL(file);
        });
    }

    function base64ToBlob(base64, mimeType) {
        var byteCharacters = atob(base64);
        var byteNumbers = new Array(byteCharacters.length);
        for (var i = 0; i < byteCharacters.length; i++) {
            byteNumbers[i] = byteCharacters.charCodeAt(i);
        }
        var byteArray = new Uint8Array(byteNumbers);
        return new Blob([byteArray], { type: mimeType });
    }

    function getRequestVerificationToken() {
        // Try multiple methods to get the token
        var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
        if (tokenInput && tokenInput.value) {
            return tokenInput.value;
        }
        // Try getting from cookie
        var cookies = document.cookie.split(';');
        for (var i = 0; i < cookies.length; i++) {
            var cookie = cookies[i].trim();
            if (cookie.startsWith('__RequestVerificationToken=')) {
                return cookie.substring('__RequestVerificationToken='.length);
            }
        }
        // Try shell object (Power Pages specific)
        if (typeof shell !== 'undefined' && shell.getTokenDeferred) {
            return shell.getTokenDeferred();
        }
        return '';
    }

    function formatCurrency(value) {
        var num = parseFloat(value);
        if (isNaN(num)) return '0.00';
        return num.toFixed(2).replace(/\d(?=(\d{3})+\.)/g, '$&,');
    }

    function formatDate(dateStr) {
        if (!dateStr) return '-';
        // new Date() takes a date without a time as midnight in UTC, which is still the day before west of Greenwich
        var day = /^(\d{4})-(\d{2})-(\d{2})$/.exec(dateStr);
        var date = day ? new Date(day[1], day[2] - 1, day[3]) : new Date(dateStr);
        return date.toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' });
    }

    function escapeHtml(text) {
        if (!text) return '';
        var div = document.createElement('div');
        div.textContent = text;
        return div.innerHTML;
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }

})();
