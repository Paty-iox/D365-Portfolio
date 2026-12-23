var ApexInsurance = window.ApexInsurance || {};

/** @typedef {Window & { claimLocation?: object, showClaimLocation?: () => void }} MapWindow */

ApexInsurance.ClaimForm = (function () {
    "use strict";

    var FIELD_INCIDENT_LOCATION = "new_incidentlocation";
    var FIELD_INCIDENT_LATITUDE = "new_incidentlatitude";
    var FIELD_INCIDENT_LONGITUDE = "new_incidentlongitude";
    var WEB_RESOURCE_NAME = "WebResource_ClaimLocationMap";
    var MAP_NOTIFICATION = "claim_map";

    /**
     * The location of each open claim as the map shows it.
     * @type {Record<string, { latitude: any, longitude: any, address: any }>}
     */
    var shownLocations = {};

    /**
     * @param {Xrm.FormContext} formContext
     * @param {string} columnName
     */
    function getValue(formContext, columnName) {
        var attribute = formContext.getAttribute(columnName);
        return attribute ? attribute.getValue() : null;
    }

    /**
     * @param {Xrm.FormContext} formContext
     * @param {string} columnName
     */
    function isUnsaved(formContext, columnName) {
        var attribute = formContext.getAttribute(columnName);
        return !!attribute && attribute.getIsDirty();
    }

    /** @param {Xrm.FormContext} formContext */
    function getLocation(formContext) {
        var claimId = formContext.data.entity.getId();
        var shown = shownLocations[claimId];
        var location = {
            latitude: getValue(formContext, FIELD_INCIDENT_LATITUDE),
            longitude: getValue(formContext, FIELD_INCIDENT_LONGITUDE),
            address: getValue(formContext, FIELD_INCIDENT_LOCATION)
        };

        // After a change of address, the old coordinates stay on the form until the plugin has replaced them.
        // Coordinates that the user has just typed belong to the address that is on the form now.
        var areTyped = isUnsaved(formContext, FIELD_INCIDENT_LATITUDE) || isUnsaved(formContext, FIELD_INCIDENT_LONGITUDE);
        var hadPin = !!shown && shown.latitude !== null && shown.longitude !== null;
        if (hadPin && !areTyped && shown.latitude === location.latitude && shown.longitude === location.longitude) return shown;

        shownLocations[claimId] = location;
        return location;
    }

    /** @param {Xrm.Events.EventContext} executionContext */
    function showMap(executionContext) {
        var formContext = executionContext.getFormContext();
        // Read before the wait: the form context is only reliable during the event.
        var location = getLocation(formContext);
        /** @type {Xrm.Controls.IframeControl | null} */
        var mapControl = formContext.getControl(WEB_RESOURCE_NAME);

        // The form can remove the map while its tab is closed.
        if (!mapControl || mapControl.getParent().getParent().getDisplayState() !== "expanded") return;

        mapControl.getContentWindow().then(function (/** @type {MapWindow} */ mapWindow) {
            // The page picks this up when it starts, in case it is still loading.
            mapWindow.claimLocation = location;
            if (mapWindow.showClaimLocation) mapWindow.showClaimLocation();
            formContext.ui.clearFormNotification(MAP_NOTIFICATION);
        }).catch(function () {
            formContext.ui.setFormNotification("The map could not be shown. Refresh the page to try again.", "WARNING", MAP_NOTIFICATION);
        });
    }

    return {
        /** @param {Xrm.Events.EventContext} executionContext */
        onLoad: function (executionContext) {
            var formContext = executionContext.getFormContext();
            delete shownLocations[formContext.data.entity.getId()];
            showMap(executionContext);

            // The message on the map depends on the address too.
            var locationAttribute = formContext.getAttribute(FIELD_INCIDENT_LOCATION);
            if (locationAttribute) {
                locationAttribute.removeOnChange(showMap);
                locationAttribute.addOnChange(showMap);
            }

            var mapControl = formContext.getControl(WEB_RESOURCE_NAME);
            if (!mapControl) return;

            // The form can rebuild the map when the user comes back to its tab.
            var tab = mapControl.getParent().getParent();
            tab.removeTabStateChange(showMap);
            tab.addTabStateChange(showMap);
        },

        onCoordinatesChange: showMap
    };
})();
