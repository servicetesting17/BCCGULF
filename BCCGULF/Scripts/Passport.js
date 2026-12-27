// Used on both the Passport and the Passport Transactions forms

if (typeof (Passport) === "undefined") {
    var Passport = {};
}

if (typeof (PassportTransactions) === "undefined") {
    var PassportTransactions = {};
}

Passport.Common = {
    // These columns have the same logical name on Bookable Resource, Passport and Passport Transactions
    fields: [
        { name: "bcc_passportno" },
        { name: "bcc_userid" },
        { name: "bcc_nationality_" },
        { name: "bcc_dateofbirth", type: "date" },
        { name: "bcc_ppexpirydate", type: "date" },
        { name: "bcc_nationality", type: "lookup" },
        { name: "bcc_designation_id", type: "lookup" },
        { name: "new_project", type: "lookup" }
    ],

    /**
     * Copies the fields from the record selected in lookupField. Clears them when the lookup is empty.
     */
    populateFromLookup: function (formContext, lookupField, sourceEntity, fields) {
        var getSelectedId = function () {
            var attribute = formContext.getAttribute(lookupField);
            var value = attribute && attribute.getValue();
            return value && value.length > 0 ? value[0].id.replace(/[{}]/g, "") : null;
        };

        var sourceId = getSelectedId();
        if (!sourceId) {
            Passport.Common.setFields(formContext, fields, {});
            return;
        }

        var columns = fields.map(function (field) {
            return field.type === "lookup" ? "_" + field.name + "_value" : field.name;
        });

        Xrm.WebApi.retrieveRecord(sourceEntity, sourceId, "?$select=" + columns.join(",")).then(
            function (record) {
                // Ignore the result if the lookup was changed again in the meantime
                if (getSelectedId() === sourceId) {
                    Passport.Common.setFields(formContext, fields, record);
                }
            }
        ).catch(
            function (error) {
                console.error("Error populating details from " + sourceEntity + ": " + error.message);
                if (getSelectedId() === sourceId) {
                    // Do not leave the previous person's details next to the new selection
                    Passport.Common.setFields(formContext, fields, {});
                    Xrm.Navigation.openAlertDialog({ text: "Failed to load the details. Please select the record again." });
                }
            }
        );
    },

    setFields: function (formContext, fields, record) {
        fields.forEach(function (field) {
            var attribute = formContext.getAttribute(field.name);
            if (!attribute) { return; } // Field is not on the form

            attribute.setValue(Passport.Common.getFieldValue(field, record));
            attribute.setSubmitMode("always"); // Save the value even if the field is read-only
        });
    },

    getFieldValue: function (field, record) {
        if (field.type === "lookup") {
            var key = "_" + field.name + "_value";
            if (!record[key]) { return null; }
            return [{
                id: record[key],
                name: record[key + "@OData.Community.Display.V1.FormattedValue"],
                entityType: record[key + "@Microsoft.Dynamics.CRM.lookuplogicalname"]
            }];
        }

        var value = record[field.name];
        if (!value) { return null; }

        if (field.type === "date") {
            // Date only: build it from the date parts so the time zone cannot move it to another day
            var parts = value.substring(0, 10).split("-");
            return new Date(Number(parts[0]), Number(parts[1]) - 1, Number(parts[2]));
        }

        return value;
    }
};

Passport.Form = {
    /**
     * Passport form: OnChange of bcc_bookableresourceid
     */
    onBookableResourceChange: function (executionContext) {
        try {
            Passport.Common.populateFromLookup(executionContext.getFormContext(), "bcc_bookableresourceid", "bookableresource", Passport.Common.fields);
        } catch (error) {
            console.error("Error in Passport onBookableResourceChange: " + error.message);
        }
    }
};

Passport.Ribbon = {
    /**
     * Release Passport button: opens a new Passport Transaction for this Passport in a dialog.
     * createFromEntity fills the Passport lookup and the mapped columns of the relationship.
     */
    onClickReleasePassport: function (formContext) {
        // Save pending changes first, so the transaction gets the latest details
        var ready = formContext.data.entity.getIsDirty() ? formContext.data.save() : Promise.resolve();

        return ready.then(function () {
            return Xrm.Navigation.navigateTo(
                {
                    pageType: "entityrecord",
                    entityName: "bcc_passporttransactions",
                    createFromEntity: {
                        entityType: "bcc_passport",
                        id: formContext.data.entity.getId().replace(/[{}]/g, ""),
                        name: formContext.data.entity.getPrimaryAttributeValue()
                    }
                },
                { target: 2, position: 1, width: { value: 80, unit: "%" }, height: { value: 80, unit: "%" } }
            );
        }).catch(function (error) {
            console.error("Error in onClickReleasePassport: " + (error && error.message));
            Xrm.Navigation.openAlertDialog({ text: "The Passport Transaction form could not be opened. Please check the Passport details and try again." });
        });
    }
};

PassportTransactions.Form = {
    // Same details, plus the Bookable Resource of the Passport
    fields: Passport.Common.fields.concat([{ name: "bcc_bookableresourceid", type: "lookup" }]),

    /**
     * Passport Transactions form: OnLoad.
     * Only for a new record with the Passport already filled in, so saved values are never overwritten.
     */
    onFormLoad: function (executionContext) {
        try {
            var formContext = executionContext.getFormContext();
            var passport = formContext.getAttribute("bcc_passportid");

            if (formContext.ui.getFormType() === 1 && passport && passport.getValue()) {
                PassportTransactions.Form.onPassportChange(executionContext);
            }
        } catch (error) {
            console.error("Error in PassportTransactions onFormLoad: " + error.message);
        }
    },

    /**
     * Passport Transactions form: OnChange of bcc_passportid
     */
    onPassportChange: function (executionContext) {
        try {
            Passport.Common.populateFromLookup(executionContext.getFormContext(), "bcc_passportid", "bcc_passport", PassportTransactions.Form.fields);
        } catch (error) {
            console.error("Error in PassportTransactions onPassportChange: " + error.message);
        }
    }
};

PassportTransactions.Ribbon = {
    pendingApprovalStatus: 755700002, // statuscode: Pending Approval
    inactiveState: 1,                 // statecode that Pending Approval belongs to
    approverConfigType: 755700002,    // BCC Configuration type: Passport Release Approver

    /**
     * Send For Approval button: saves the form, then sets the status to Pending Approval.
     */
    onClickSendForApproval: function (formContext) {
        var ribbon = PassportTransactions.Ribbon;

        // The save also checks the required fields and creates the record if it is new
        return formContext.data.save().then(function () {
            return ribbon.updateStatus(formContext, { statuscode: ribbon.pendingApprovalStatus }, "Passport transaction sent for approval successfully.");
        }).catch(function (error) {
            ribbon.showError("onClickSendForApproval", error, "Failed to send for approval. Please check the form and try again.");
        });
    },

    onClickApprove: function (formContext) {
        return PassportTransactions.Ribbon.openDecisionDialog(formContext, "approve");
    },

    onClickReject: function (formContext) {
        return PassportTransactions.Ribbon.openDecisionDialog(formContext, "reject");
    },

    /**
     * Approve and Reject buttons: the dialog asks for the comments and saves the decision (PassportCommentDialog.html).
     */
    openDecisionDialog: function (formContext, action) {
        var ribbon = PassportTransactions.Ribbon;
        var data = JSON.stringify({ action: action, id: formContext.data.entity.getId().replace(/[{}]/g, "") });

        return Xrm.Navigation.navigateTo(
            { pageType: "webresource", webresourceName: "bcc_PassportCommentDialog", data: data },
            { target: 2, position: 1, width: { value: 480, unit: "px" }, height: { value: 340, unit: "px" } }
        ).then(function () {
            return ribbon.refreshForm(formContext);
        }).catch(function (error) {
            ribbon.showError("openDecisionDialog", error, "The dialog could not be opened. Please try again.");
        });
    },

    /**
     * Enable rule for Approve and Reject: only for the approver in BCC Configuration, the same one the flow uses.
     */
    isApprover: function () {
        var userId = Xrm.Utility.getGlobalContext().userSettings.userId.replace(/[{}]/g, "").toLowerCase();
        var query = "?$select=_bcc_userid_value&$filter=statecode eq 0 and bcc_type eq " + PassportTransactions.Ribbon.approverConfigType + "&$orderby=bcc_name asc&$top=1";

        return Xrm.WebApi.retrieveMultipleRecords("bcc_bccconfiguration", query).then(function (result) {
            return result.entities.length > 0 && (result.entities[0]["_bcc_userid_value"] || "").toLowerCase() === userId;
        }, function (error) {
            console.error("Error in isApprover: " + error.message);
            return false;
        });
    },

    updateStatus: function (formContext, data, successMessage) {
        var ribbon = PassportTransactions.Ribbon;
        data.statecode = ribbon.inactiveState;

        Xrm.Utility.showProgressIndicator("Please wait...");
        return Xrm.WebApi.updateRecord("bcc_passporttransactions", formContext.data.entity.getId().replace(/[{}]/g, ""), data).then(function () {
            Xrm.Utility.closeProgressIndicator();
            Xrm.Navigation.openAlertDialog({ text: successMessage });
            return ribbon.refreshForm(formContext);
        });
    },

    refreshForm: function (formContext) {
        return formContext.data.refresh(false).then(function () {
            formContext.ui.refreshRibbon();
        }, function (error) {
            console.error("Error refreshing the form: " + (error && error.message));
        });
    },

    showError: function (functionName, error, message) {
        Xrm.Utility.closeProgressIndicator();
        console.error("Error in " + functionName + ": " + (error && error.message));
        Xrm.Navigation.openAlertDialog({ text: message });
    }
};
