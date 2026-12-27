if (typeof (LeaveRequest) === "undefined") {
    var LeaveRequest = {};
}

if (typeof (LeaveRequest.Form) === "undefined") {
    LeaveRequest.Form = {};
}

if (typeof (LeaveRequest.Ribbon) === "undefined") {
    LeaveRequest.Ribbon = {};
}

// ✅ Leave Request Form Operations
LeaveRequest.Form = {
    config: {
        resourceLogicalName: "bookableresource",
        leaveTypeLogicalName: "bcc_leavetype",
        leaveBalanceLogicalName: "bcc_leavebalance",
        holidayLogicalName: "bcc_holidays",
        resourceField: "bcc_bookableresourceid",
        leaveTypeField: "bcc_leavetypeid",
        leaveBalanceField: "bcc_leavebalance",
        startTimeField: "bcc_starttime",
        endTimeField: "bcc_endtime",
        numberOfDaysField: "bcc_leavedays",
        leaveBalanceValueField: "bcc_leavebalanceid",
        leaveBalanceNameField: "bcc_name",
        leaveRequestReplaceMentField: "bcc_replacementstaffid",
        holidayStartDateField: "bcc_holidaydate",
        holidayEndDateField: "bcc_holidayenddate",
        attachmentRequiredField: "bcc_attachmentrequired",
        attachmentField: "bcc_attachment",
        submittedOnField: "bcc_submittedon",             // set to the current date on Send for Approval
        projectLeavesField: "bcc_projectedleaves",       // Leave Request field showing projected Annual Leave days
        projectedLeavesLogicalName: "bcc_projectedleaves",
        projectedLeavesResourceField: "_bcc_bookableresourceid_value",
        projectedLeavesMonthField: "bcc_month",
        projectedLeavesYearField: "bcc_year",
        projectedLeavesDaysField: "bcc_days",
        leaveRestrictionDaysField: "bcc_leaverestrictiondays", // Leave Type: days between today and Start Date must be greater than this
        draftStatus: 755700002,          // Leave Request statuscode: Draft
        pendingApprovalStatus: 1,        // Leave Request statuscode: Pending Approval
        hrApprovedStatus: 2,             // Leave Request statuscode: HR Approved
        sickLeaveCertificateDays: 2,     // Sick Leave of this many days or more always needs the DHA approved certificate
        staffResourceTypeValue: 100000001  // option-set value of "Staff" in the new_type field — update if different
    },

    /**
     * Form Load Handler
     */
    onFormLoad: function (executionContext) {
        try {
            debugger;
            var formContext = executionContext.getFormContext ? executionContext.getFormContext() : executionContext;

            // Add change event handler to Bookable Resource field
            var resourceField = formContext.getAttribute(LeaveRequest.Form.config.resourceField);
            if (resourceField) {
                resourceField.addOnChange(LeaveRequest.Form.onResourceFieldChange);

                // Check if resource is already selected on form load
                var resourceLookup = resourceField.getValue();
                if (resourceLookup && resourceLookup.length > 0) {
                    var resourceId = resourceLookup[0].id;
                    LeaveRequest.Form.fetchResourceById(resourceId, formContext);
                }
            }

            // Add change event handlers to Start Time and End Time fields
            var startTimeField = formContext.getAttribute(LeaveRequest.Form.config.startTimeField);
            if (startTimeField) {
                startTimeField.addOnChange(LeaveRequest.Form.onDateFieldChange);
            }

            var endTimeField = formContext.getAttribute(LeaveRequest.Form.config.endTimeField);
            if (endTimeField) {
                endTimeField.addOnChange(LeaveRequest.Form.onDateFieldChange);
            }

            var leaveTypeField = formContext.getAttribute(LeaveRequest.Form.config.leaveTypeField);
            if (leaveTypeField) {
                leaveTypeField.addOnChange(LeaveRequest.Form.onLeaveTypeFieldChange);
            }

            if (!LeaveRequest.Form.__onSaveHandlerAdded) {
                formContext.data.entity.addOnSave(LeaveRequest.Form.onSave);
                // A new record becomes an existing one after its first save, so the attachment rule is applied again
                if (formContext.data.entity.addOnPostSave) {
                    formContext.data.entity.addOnPostSave(function (postSaveContext) {
                        LeaveRequest.Form.refreshAttachmentRule(postSaveContext.getFormContext());
                    });
                }
                LeaveRequest.Form.__onSaveHandlerAdded = true;
            }
            LeaveRequest.Form.loadLeaveRestrictionDays(formContext).catch(function (error) {
                console.error("Error loading leave restriction days: " + error.message);
            });

            LeaveRequest.Form.loadLeaveBalance(formContext);

            // Show the Attachment field, and make it mandatory when the Sick Leave rule needs it
            LeaveRequest.Form.refreshAttachmentRule(formContext);

            // If Create form, clear the replacement staff field
            if (formContext.ui.getFormType() === 1) {
                var replacementAttr = formContext.getAttribute(LeaveRequest.Form.config.leaveRequestReplaceMentField);
                if (replacementAttr) {
                    replacementAttr.setValue(null);
                }
            }

            // Check form type and disable fields if not in Create mode
            LeaveRequest.Form.checkFormTypeAndDisableFields(formContext);

            console.log("LeaveRequest Form loaded successfully");
        } catch (error) {
            console.error("Error on Form Load: " + error.message);
        }
    },

    /**
     * Load and cache the selected Leave Type's bcc_leaverestrictiondays, so onSave can validate synchronously.
     */
    loadLeaveRestrictionDays: function (formContext) {
        var config = LeaveRequest.Form.config;
        var leaveTypeAttr = formContext.getAttribute(config.leaveTypeField);
        var leaveTypeLookup = leaveTypeAttr ? leaveTypeAttr.getValue() : null;

        LeaveRequest.Form.leaveRestriction = null;
        if (!leaveTypeLookup || leaveTypeLookup.length === 0) {
            return Promise.resolve(null);
        }

        var leaveTypeId = LeaveRequest.Form.normalizeGuid(leaveTypeLookup[0].id);

        return Xrm.WebApi.retrieveRecord(config.leaveTypeLogicalName, leaveTypeId, "?$select=" + config.leaveRestrictionDaysField)
            .then(function (leaveType) {
                var restrictionDays = leaveType[config.leaveRestrictionDaysField];
                LeaveRequest.Form.leaveRestriction = {
                    leaveTypeId: leaveTypeId.toLowerCase(),
                    days: restrictionDays === undefined ? null : restrictionDays
                };
                return LeaveRequest.Form.leaveRestriction;
            });
    },

    /**
     * Leave Restriction Days is a notice period: the gap in calendar days between today and the
     * leave Start Date must be greater than it. Returns the error message when it isn't, else null.
     */
    getLeaveRestrictionError: function (formContext, restrictionDays) {
        if (restrictionDays === null || restrictionDays === undefined) {
            return null;
        }

        var config = LeaveRequest.Form.config;
        var startAttr = formContext.getAttribute(config.startTimeField);
        var startValue = startAttr ? startAttr.getValue() : null;
        if (!startValue) {
            return null; // nothing to compare yet
        }

        var today = new Date();
        today.setHours(0, 0, 0, 0);
        var startDate = new Date(startValue);
        startDate.setHours(0, 0, 0, 0);

        // Whole calendar days between today and the start date (Math.round absorbs DST hour shifts)
        var gapDays = Math.round((startDate - today) / (24 * 60 * 60 * 1000));

        if (gapDays > restrictionDays) {
            return null;
        }

        var leaveTypeLookup = formContext.getAttribute(config.leaveTypeField).getValue();
        var leaveTypeName = leaveTypeLookup && leaveTypeLookup[0].name ? leaveTypeLookup[0].name : "this leave type";
        return leaveTypeName + " must be applied more than " + restrictionDays +
            " day(s) in advance. The selected start date is " + gapDays + " day(s) from today.";
    },

    /**
     * Form Save Handler — Leave Restriction Days.
     * If the Leave Type has bcc_leaverestrictiondays, the gap between today and the Start Date must be greater than it,
     * otherwise an error dialog is shown and the save is cancelled.
     * Uses the value cached on load / leave type change; if it isn't loaded yet, the save is
     * held, the Leave Type is read, then the save is re-issued.
     */
    onSave: function (executionContext) {
        try {
            var formContext = executionContext.getFormContext();
            var config = LeaveRequest.Form.config;

            // Re-issued save after a passed validation
            if (LeaveRequest.Form.__leaveRestrictionValidated) {
                LeaveRequest.Form.__leaveRestrictionValidated = false;
                return;
            }

            var eventArgs = executionContext.getEventArgs();
            var saveMode = eventArgs.getSaveMode();

            // Only regular saves: Save (1), Save & Close (2), Save & New (59), Auto Save (70)
            if ([1, 2, 59, 70].indexOf(saveMode) === -1) {
                return;
            }

            var leaveTypeAttr = formContext.getAttribute(config.leaveTypeField);
            var leaveTypeLookup = leaveTypeAttr ? leaveTypeAttr.getValue() : null;
            if (!leaveTypeLookup || leaveTypeLookup.length === 0) {
                return;
            }

            var leaveTypeId = LeaveRequest.Form.normalizeGuid(leaveTypeLookup[0].id).toLowerCase();
            var cached = LeaveRequest.Form.leaveRestriction;

            // Cached value for the current Leave Type — validate synchronously
            if (cached && cached.leaveTypeId === leaveTypeId) {
                var error = LeaveRequest.Form.getLeaveRestrictionError(formContext, cached.days);
                if (error) {
                    eventArgs.preventDefault();
                    Xrm.Navigation.openErrorDialog({ message: error });
                }
                return;
            }

            // Not loaded yet — hold the save, load, validate, then re-issue
            eventArgs.preventDefault();

            LeaveRequest.Form.loadLeaveRestrictionDays(formContext)
                .then(function (restriction) {
                    var error = LeaveRequest.Form.getLeaveRestrictionError(formContext, restriction ? restriction.days : null);
                    if (error) {
                        Xrm.Navigation.openErrorDialog({ message: error });
                        return;
                    }

                    LeaveRequest.Form.__leaveRestrictionValidated = true;
                    if (saveMode === 2) {
                        formContext.data.entity.save("saveandclose");
                    } else if (saveMode === 59) {
                        formContext.data.entity.save("saveandnew");
                    } else {
                        formContext.data.entity.save();
                    }
                })
                .catch(function (error) {
                    LeaveRequest.Form.__leaveRestrictionValidated = false;
                    Xrm.Navigation.openErrorDialog({
                        message: "Could not validate Leave Restriction Days: " + error.message
                    });
                });
        } catch (error) {
            console.error("Error in onSave: " + error.message);
        }
    },

    /**
     * Check Form Type and Disable Fields if Not in Create Mode
     * Form Type: 1 = Create, 2 = Update, 3 = Read-only, 4 = Disabled, 6 = Bulk Edit
     */
    checkFormTypeAndDisableFields: function (formContext) {
        try {
        var statusCode = formContext.getAttribute("statuscode").getValue();

            if (statusCode !== 755700002) {
                console.log("Form is not in Create mode. Disabling all fields.");

                // Iterate through all controls and disable them
                formContext.ui.controls.forEach(function (control) {
                    try {
                        if (control.setDisabled) {
                            control.setDisabled(true);
                        }
                    } catch (error) {
                        console.warn("Could not disable control: " + control.getName());
                    }
                });

                console.log("All fields have been disabled.");
            } else {
                console.log("Form is in Create mode. Fields remain editable.");
            }
        } catch (error) {
            console.error("Error in checkFormTypeAndDisableFields: " + error.message);
        }
    },

    /**
     * Start/End Date Field Change Event Handler
     */
    onDateFieldChange: function (executionContext) {
        try {
            var formContext = executionContext.getFormContext();
            LeaveRequest.Form.calculateNumberOfDays(formContext);
            LeaveRequest.Form.calculateProjectedLeaves(formContext);
            LeaveRequest.Form.refreshAttachmentRule(formContext);
        } catch (error) {
            console.error("Error on Date Field Change: " + error.message);
        }
    },

    /**
     * Show the projected Annual Leave days from the month after today up to the leave end month.
     * Sums Days on the resource's active Projected Leaves records (same rule as OnCreateLeaveRequest plugin).
     */
    calculateProjectedLeaves: function (formContext) {
        try {
            var config = LeaveRequest.Form.config;
            var projectLeavesAttr = formContext.getAttribute(config.projectLeavesField);
            if (!projectLeavesAttr) return;

            var resourceAttr = formContext.getAttribute(config.resourceField);
            var leaveTypeAttr = formContext.getAttribute(config.leaveTypeField);
            var endAttr = formContext.getAttribute(config.endTimeField);

            var resourceLookup = resourceAttr ? resourceAttr.getValue() : null;
            var leaveTypeLookup = leaveTypeAttr ? leaveTypeAttr.getValue() : null;
            var endValue = endAttr ? endAttr.getValue() : null;
            var leaveTypeName = leaveTypeLookup && leaveTypeLookup.length > 0 ? (leaveTypeLookup[0].name || "") : "";

            // Projected Leaves only apply to Annual Leave
            if (!resourceLookup || resourceLookup.length === 0 || !endValue ||
                leaveTypeName.toLowerCase().indexOf("annual leave") === -1) {
                projectLeavesAttr.setValue(null);
                return;
            }

            var resourceId = LeaveRequest.Form.normalizeGuid(resourceLookup[0].id);
            var today = new Date();
            var endDate = new Date(endValue);
            var currentYear = today.getFullYear();
            var currentMonth = today.getMonth() + 1;
            var endYear = endDate.getFullYear();
            var endMonth = endDate.getMonth() + 1;

            // Months after the current month and up to (including) the leave end month
            var filter = [
                config.projectedLeavesResourceField + " eq " + resourceId,
                "statecode eq 0",
                "(" + config.projectedLeavesYearField + " gt " + currentYear +
                " or (" + config.projectedLeavesYearField + " eq " + currentYear + " and " + config.projectedLeavesMonthField + " gt " + currentMonth + "))",
                "(" + config.projectedLeavesYearField + " lt " + endYear +
                " or (" + config.projectedLeavesYearField + " eq " + endYear + " and " + config.projectedLeavesMonthField + " le " + endMonth + "))"
            ].join(" and ");

            var options = "?$select=" + config.projectedLeavesDaysField + "&$filter=" + filter;

            Xrm.WebApi.retrieveMultipleRecords(config.projectedLeavesLogicalName, options)
                .then(function (result) {
                    var projectedDays = 0;
                    result.entities.forEach(function (projectedLeave) {
                        projectedDays += projectedLeave[config.projectedLeavesDaysField] || 0;
                    });

                    projectLeavesAttr.setValue(Math.round(projectedDays * 100) / 100);
                    console.log("Projected leaves up to " + endYear + "-" + endMonth + ": " + projectedDays);
                })
                .catch(function (error) {
                    console.error("Error fetching projected leaves: " + error.message);
                    projectLeavesAttr.setValue(null);
                });
        } catch (error) {
            console.error("Error in calculateProjectedLeaves: " + error.message);
        }
    },

    /**
     * Calculate Number of Days between Start Time and End Time.
     * A day ending at or before 1 PM (13:00) counts as a half day (0.5),
     * otherwise it counts as a full day (1.0).
     * The start time uses the same rule for the first day.
     */
    calculateNumberOfDays: function (formContext) {
        try {
            var startAttr = formContext.getAttribute(LeaveRequest.Form.config.startTimeField);
            var endAttr = formContext.getAttribute(LeaveRequest.Form.config.endTimeField);
            var daysAttr = formContext.getAttribute(LeaveRequest.Form.config.numberOfDaysField);

            if (!startAttr || !endAttr || !daysAttr) return;

            var startValue = startAttr.getValue();
            var endValue = endAttr.getValue();

            if (!startValue || !endValue) {
                daysAttr.setValue(null);
                return;
            }

            var startDate = new Date(startValue);
            var endDate = new Date(endValue);

            if (endDate < startDate) {
                daysAttr.setValue(null);
                console.warn("End Time is before Start Time");
                return;
            }

            var leaveTypeAttr = formContext.getAttribute(LeaveRequest.Form.config.leaveTypeField);
            var leaveTypeValue = leaveTypeAttr ? leaveTypeAttr.getValue() : null;
            var leaveTypeName = leaveTypeValue && leaveTypeValue.length > 0
                ? (leaveTypeValue[0].name || "")
                : "";
            var isEmergencyLeave = leaveTypeName.toLowerCase().indexOf("emergency") !== -1;
            var isSickLeave = leaveTypeName.toLowerCase().indexOf("sick") !== -1;
            var isStaff = (LeaveRequest.Form.currentResourceTypeValue === LeaveRequest.Form.config.staffResourceTypeValue);

            // Emergency and Sick Leave count every calendar day (weekends and holidays included)
            if (isEmergencyLeave || isSickLeave) {
                var allDays = LeaveRequest.Form.calculateLeaveDaysExcludingNonWorkingDays(
                    startDate,
                    endDate,
                    {},
                    false
                );
                daysAttr.setValue(allDays);
                console.log((isSickLeave ? "Sick" : "Emergency") + " leave days calculated including weekends and holidays: " + allDays);
                return;
            }

            LeaveRequest.Form.fetchHolidayDates(startDate, endDate)
                .then(function (holidayDates) {
                    var totalDays = LeaveRequest.Form.calculateLeaveDaysExcludingNonWorkingDays(
                        startDate,
                        endDate,
                        holidayDates,
                        isStaff
                    );
                    daysAttr.setValue(totalDays);
                    console.log("Number of days calculated: " + totalDays + " (excludeWeekends=" + isStaff + ")");
                })
                .catch(function (error) {
                    console.error("Error fetching holidays: " + error.message);
                    daysAttr.setValue(null);
                });
        } catch (error) {
            console.error("Error in calculateNumberOfDays: " + error.message);
        }
    },

    /**
     * Calculate leave days excluding holidays, and weekends only for Staff resource type.
     * @param {boolean} excludeWeekends - true when the bookable resource type is Staff
     */
    calculateLeaveDaysExcludingNonWorkingDays: function (startDate, endDate, holidayDates, excludeWeekends) {
        var HALF_DAY_HOUR = 13; // 1 PM
        var totalDays = 0;
        var current = new Date(startDate);
        current.setHours(0, 0, 0, 0);

        var endDay = new Date(endDate);
        endDay.setHours(0, 0, 0, 0);

        while (current <= endDay) {
            var currentDateKey = LeaveRequest.Form.getDateKey(current);
            var dayOfWeek = current.getDay();
            var isWeekend = excludeWeekends && (dayOfWeek === 0 || dayOfWeek === 6);
            var isHoliday = holidayDates[currentDateKey] === true && excludeWeekends;

            if (isWeekend || isHoliday) {
                current.setDate(current.getDate() + 1);
                continue;
            }

            var isFirstDay = (current.toDateString() === startDate.toDateString());
            var isLastDay = (current.toDateString() === endDate.toDateString());

            if (isFirstDay && isLastDay) {
                totalDays += (endDate.getHours() < HALF_DAY_HOUR ||
                    (endDate.getHours() === HALF_DAY_HOUR && endDate.getMinutes() === 0))
                    ? 0.5 : 1;
            } else if (isFirstDay) {
                totalDays += (startDate.getHours() >= HALF_DAY_HOUR) ? 0.5 : 1;
            } else if (isLastDay) {
                totalDays += (endDate.getHours() < HALF_DAY_HOUR ||
                    (endDate.getHours() === HALF_DAY_HOUR && endDate.getMinutes() === 0))
                    ? 0.5 : 1;
            } else {
                totalDays += 1;
            }

            current.setDate(current.getDate() + 1);
        }

        return totalDays;
    },

    /**
     * Fetch holiday dates overlapping the selected leave range
     */
    fetchHolidayDates: function (startDate, endDate) {
        try {
            var config = LeaveRequest.Form.config;
            var holidayDates = {};
            var startDateValue = LeaveRequest.Form.toFetchXmlDate(startDate);
            var endDateValue = LeaveRequest.Form.toFetchXmlDate(endDate);
            var fetchXml = [
                "<fetch>",
                "  <entity name='" + config.holidayLogicalName + "'>",
                "    <attribute name='" + config.holidayStartDateField + "' />",
                "    <attribute name='" + config.holidayEndDateField + "' />",
                "    <filter type='and'>",
                "      <condition attribute='" + config.holidayStartDateField + "' operator='on-or-before' value='" + endDateValue + "' />",
                "      <condition attribute='" + config.holidayEndDateField + "' operator='on-or-after' value='" + startDateValue + "' />",
                "    </filter>",
                "  </entity>",
                "</fetch>"
            ].join("");

            return Xrm.WebApi.retrieveMultipleRecords(config.holidayLogicalName, "?fetchXml=" + encodeURIComponent(fetchXml))
                .then(function (result) {
                    result.entities.forEach(function (holiday) {
                        var holidayStart = holiday[config.holidayStartDateField];
                        var holidayEnd = holiday[config.holidayEndDateField] || holidayStart;

                        if (!holidayStart) {
                            return;
                        }

                        var currentHolidayDate = new Date(holidayStart);
                        currentHolidayDate.setHours(0, 0, 0, 0);

                        var holidayEndDate = new Date(holidayEnd);
                        holidayEndDate.setHours(0, 0, 0, 0);

                        while (currentHolidayDate <= holidayEndDate) {
                            holidayDates[LeaveRequest.Form.getDateKey(currentHolidayDate)] = true;
                            currentHolidayDate.setDate(currentHolidayDate.getDate() + 1);
                        }
                    });

                    return holidayDates;
                });
        } catch (error) {
            return Promise.reject(error);
        }
    },

    /**
     * Get normalized date key for comparison
     */
    getDateKey: function (value) {
        var normalizedDate = new Date(value);
        normalizedDate.setHours(0, 0, 0, 0);
        return normalizedDate.getFullYear() + "-" +
            String(normalizedDate.getMonth() + 1).padStart(2, "0") + "-" +
            String(normalizedDate.getDate()).padStart(2, "0");
    },

    /**
     * Convert a date value to FetchXML date format
     */
    toFetchXmlDate: function (value) {
        var normalizedDate = new Date(value);
        normalizedDate.setHours(0, 0, 0, 0);
        return normalizedDate.toISOString();
    },

    /**
     * Bookable Resource Field Change Event Handler
     */
    onResourceFieldChange: function (executionContext) {
        try {
            debugger;
            var formContext = executionContext.getFormContext();
            var resourceLookup = formContext.getAttribute(LeaveRequest.Form.config.resourceField).getValue();

            if (!resourceLookup || resourceLookup.length === 0) {
                LeaveRequest.Form.clearLeaveTypeFilter(formContext);
                LeaveRequest.Form.clearLeaveBalance(formContext);
                LeaveRequest.Form.calculateProjectedLeaves(formContext);
                LeaveRequest.Form.refreshAttachmentRule(formContext);
                return;
            }

            var resourceId = resourceLookup[0].id;

            // Clear existing leave type value only when user changes resource
            formContext.getAttribute(LeaveRequest.Form.config.leaveTypeField).setValue(null);
            LeaveRequest.Form.clearLeaveBalance(formContext);
            LeaveRequest.Form.calculateProjectedLeaves(formContext);
            LeaveRequest.Form.refreshAttachmentRule(formContext);

            LeaveRequest.Form.fetchResourceById(resourceId, formContext);
        } catch (error) {
            console.error("Error on Resource Field Change: " + error.message);
        }
    },

    /**
     * Leave Type Field Change Event Handler
     */
    onLeaveTypeFieldChange: function (executionContext) {
        try {
            var formContext = executionContext.getFormContext();
            LeaveRequest.Form.loadLeaveBalance(formContext);
            LeaveRequest.Form.calculateProjectedLeaves(formContext);
            LeaveRequest.Form.loadLeaveRestrictionDays(formContext).catch(function (error) {
                console.error("Error loading leave restriction days: " + error.message);
            });

            LeaveRequest.Form.refreshAttachmentRule(formContext);
        } catch (error) {
            console.error("Error on Leave Type Field Change: " + error.message);
        }
    },

    /**
     * Load Leave Balance based on Resource and Leave Type
     */
    loadLeaveBalance: function (formContext) {
        try {
            var resourceAttr = formContext.getAttribute(LeaveRequest.Form.config.resourceField);
            var leaveTypeAttr = formContext.getAttribute(LeaveRequest.Form.config.leaveTypeField);

            if (!resourceAttr || !leaveTypeAttr) {
                return;
            }

            var resourceLookup = resourceAttr.getValue();
            var leaveTypeLookup = leaveTypeAttr.getValue();

            if (!resourceLookup || resourceLookup.length === 0 || !leaveTypeLookup || leaveTypeLookup.length === 0) {
                LeaveRequest.Form.clearLeaveBalance(formContext);
                return;
            }

            var resourceId = LeaveRequest.Form.normalizeGuid(resourceLookup[0].id);
            var leaveTypeId = LeaveRequest.Form.normalizeGuid(leaveTypeLookup[0].id);

            LeaveRequest.Form.fetchLeaveBalance(resourceId, leaveTypeId, formContext);
        } catch (error) {
            console.error("Error in loadLeaveBalance: " + error.message);
        }
    },

    /**
     * Fetch Leave Balance record by Resource and Leave Type
     */
    fetchLeaveBalance: function (resourceId, leaveTypeId, formContext) {
        try {
            var config = LeaveRequest.Form.config;
            var fetchXml = [
                "<fetch top='1'>",
                "  <entity name='" + config.leaveBalanceLogicalName + "'>",
                "    <attribute name='" + config.leaveBalanceValueField + "' />",
                "    <attribute name='" + config.leaveBalanceNameField + "' />",
                "    <filter type='and'>",
                "      <condition attribute='" + config.resourceField + "' operator='eq' value='" + resourceId + "' />",
                "      <condition attribute='" + config.leaveTypeField + "' operator='eq' value='" + leaveTypeId + "' />",
                "    </filter>",
                "  </entity>",
                "</fetch>"
            ].join("");

            Xrm.WebApi.retrieveMultipleRecords(config.leaveBalanceLogicalName, "?fetchXml=" + encodeURIComponent(fetchXml))
                .then(function (result) {
                    var lookupValue = null;

                    if (result.entities.length > 0) {
                        var record = result.entities[0];
                        var recordId = LeaveRequest.Form.normalizeGuid(record[config.leaveBalanceValueField]);
                        var recordName = record[config.leaveBalanceNameField] || "";
                        lookupValue = [{ id: recordId, name: recordName, entityType: config.leaveBalanceLogicalName }];
                    }

                    LeaveRequest.Form.setLeaveBalance(formContext, lookupValue);
                })
                .catch(function (error) {
                    console.error("Error fetching leave balance: " + error.message);
                    if (formContext.ui.getFormType() === 1) {
                        LeaveRequest.Form.clearLeaveBalance(formContext);
                    }
                });
        } catch (error) {
            console.error("Error in fetchLeaveBalance: " + error.message);
        }
    },

    /**
     * Set Leave Balance on the form
     */
    setLeaveBalance: function (formContext, lookupValue) {
        try {
            var balanceAttr = formContext.getAttribute(LeaveRequest.Form.config.leaveBalanceValueField);

            if (!balanceAttr) {
                console.warn("Leave Balance field not found on form");
                return;
            }
            if (formContext.ui.getFormType() === 1) {
                balanceAttr.setValue(lookupValue || null);
            }
            console.log("Leave Balance set to: " + (lookupValue ? lookupValue[0].id : null));
        } catch (error) {
            console.error("Error setting leave balance: " + error.message);
        }
    },

    /**
     * Clear Leave Balance field value
     */
    clearLeaveBalance: function (formContext) {
        try {
            LeaveRequest.Form.setLeaveBalance(formContext, null);
        } catch (error) {
            console.error("Error clearing leave balance: " + error.message);
        }
    },

    /**
     * Normalize GUID value by removing braces
     */
    normalizeGuid: function (value) {
        return value ? value.replace(/[{}]/g, "") : value;
    },

    /**
     * Fetch Resource Record by ID and get Gender option set value
     */
    fetchResourceById: function (resourceId, formContext) {
        try {
            debugger;
            var fetchXml = [
                "<fetch>",
                "  <entity name='" + LeaveRequest.Form.config.resourceLogicalName + "'>",
                "    <attribute name='bookableresourceid' />",
                "    <attribute name='name' />",
                "    <attribute name='bcc_gender' />",
                "    <attribute name='new_type' />",
                "    <filter type='and'>",
                "      <condition attribute='bookableresourceid' operator='eq' value='" + resourceId + "' />",
                "    </filter>",
                "  </entity>",
                "</fetch>"
            ].join("");

            Xrm.WebApi.retrieveMultipleRecords(LeaveRequest.Form.config.resourceLogicalName, "?fetchXml=" + encodeURIComponent(fetchXml))
                .then(function (result) {
                    if (result.entities.length > 0) {
                        debugger;
                        var resource = result.entities[0];
                        var genderValue = resource["bcc_gender"];
                        var resourceTypeValue = resource["new_type"];
                        if (genderValue !== null && genderValue !== undefined) {
                            LeaveRequest.Form.filterLeaveTypeByGender(formContext, genderValue, resourceTypeValue);
                        }
                    }
                })
                .catch(function (error) {
                    console.error("Error fetching resource record: " + error.message);
                });
        } catch (error) {
            console.error("Error in fetchResourceById: " + error.message);
        }
    },

    /**
     * Filter Leave Type based on Gender option set value
     */
    filterLeaveTypeByGender: function (formContext, genderValue, resourceTypeValue) {
        try {
            debugger;
            var leaveTypeControl = formContext.getControl(LeaveRequest.Form.config.leaveTypeField);

            if (!leaveTypeControl) {
                console.warn("Leave Type control not found");
                return;
            }

            // Store gender and resource type values for use in filterApplied
            LeaveRequest.Form.currentGenderValue = genderValue;
            LeaveRequest.Form.currentResourceTypeValue = resourceTypeValue;

            // Add filter to the lookup control
            if (leaveTypeControl.addPreSearch) {
                if (LeaveRequest.Form.leaveTypePreSearchHandler) {
                    leaveTypeControl.removePreSearch(LeaveRequest.Form.leaveTypePreSearchHandler);
                }

                LeaveRequest.Form.leaveTypePreSearchHandler = function () {
                    LeaveRequest.Form.filterApplied(formContext, genderValue, resourceTypeValue);
                };

                leaveTypeControl.addPreSearch(LeaveRequest.Form.leaveTypePreSearchHandler);
            }

            console.log("Leave Type filter applied for gender value: " + genderValue + ", resource type value: " + resourceTypeValue);
        } catch (error) {
            console.error("Error in filterLeaveTypeByGender: " + error.message);
        }
    },

    /**
     * Apply PreSearch Filter to Leave Type Lookup using Gender option set value
     */
    filterApplied: function (formContext, genderValue, resourceTypeValue) {
        try {
            debugger;
            // Base filter for multi-select global option set (gender)
            var filterConditions = [
                "  <condition attribute='bcc_genderapplicableto' operator='contain-values'>",
                "    <value>" + genderValue + "</value>",
                "  </condition>"
            ];

            // Add resource type condition if available
            if (resourceTypeValue !== null && resourceTypeValue !== undefined) {
                filterConditions.push("  <condition attribute='bcc_resourcetype' operator='eq' value='" + resourceTypeValue + "' />");
            }

            var filterXml = ["<filter type='and'>"].concat(filterConditions).concat(["</filter>"]).join("");

            var leaveTypeControl = formContext.getControl(LeaveRequest.Form.config.leaveTypeField);
            if (leaveTypeControl) {
                leaveTypeControl.addCustomFilter(filterXml, LeaveRequest.Form.config.leaveTypeLogicalName);
            }
        } catch (error) {
            console.error("Error applying filter: " + error.message);
        }
    },

    /**
     * Clear Leave Type Filter
     */
    clearLeaveTypeFilter: function (formContext) {
        try {
            debugger;
            var leaveTypeControl = formContext.getControl(LeaveRequest.Form.config.leaveTypeField);

            if (leaveTypeControl && leaveTypeControl.removePreSearch) {
                if (LeaveRequest.Form.leaveTypePreSearchHandler) {
                    leaveTypeControl.removePreSearch(LeaveRequest.Form.leaveTypePreSearchHandler);
                    LeaveRequest.Form.leaveTypePreSearchHandler = null;
                }
            }

            formContext.getAttribute(LeaveRequest.Form.config.leaveTypeField).setValue(null);
            console.log("Leave Type filter cleared");
        } catch (error) {
            console.error("Error clearing filter: " + error.message);
        }
    },

    /**
     * Show Success Alerta
     */
    showSuccessAlert: function (message) {
        try {
            let alertStrings = { confirmButtonLabel: 'Close', text: message };
            let alertOptions = { height: 120, width: 260 };

            Xrm.Navigation.openAlertDialog(alertStrings, alertOptions).then(
                function success() {
                    // Alert closed
                },
                function (error) {
                    console.log(error.message);
                }
            );
        } catch (error) {
            console.error("Error showing success alert: " + error.message);
        }
    },

    /**
     * Show Progress Indicator
     */
    showProgress: function (message) {
        try {
            Xrm.Utility.showProgressIndicator(message || "Please wait...");
        } catch (error) {
            console.error("Error showing progress: " + error.message);
        }
    },

    /**
     * Hide Progress Indicator
     */
    hideProgress: function () {
        try {
            Xrm.Utility.closeProgressIndicator();
        } catch (error) {
            console.error("Error hiding progress: " + error.message);
        }
    },

    /**
     * Show Error Alert
     */
    showErrorAlert: function (errorMessage) {
        try {
            let alertStrings = { confirmButtonLabel: 'Close', text: "Error: " + errorMessage };
            let alertOptions = { height: 120, width: 260 };

            Xrm.Navigation.openAlertDialog(alertStrings, alertOptions).then(
                function success() {
                    // Alert closed
                },
                function (error) {
                    console.log(error.message);
                }
            );
        } catch (error) {
            console.error("Error showing error alert: " + error.message);
        }
    },

    /**
     * Apply the attachment rule to the form (load, save, and Employee / Leave Type / date change).
     * Sick Leave: field always visible; mandatory on an existing Draft when getSickLeaveAttachmentReason says so.
     * It is not mandatory on a new record, because a file can only be added after the first save.
     * Other leave types: visibility from the Leave Type's bcc_attachmentrequired, never mandatory.
     */
    refreshAttachmentRule: function (formContext) {
        try {
            var form = LeaveRequest.Form;
            // Only the latest check may change the form; answers from older ones are ignored
            var checkId = form.__attachmentCheckId = (form.__attachmentCheckId || 0) + 1;
            form.setAttachmentMandatory(formContext, null);

            var leaveType = form.getLookup(formContext, form.config.leaveTypeField);
            if (!leaveType) {
                form.setAttachmentFieldVisibility(formContext, false);
                return;
            }

            if (!form.isSickLeaveType(leaveType)) {
                form.checkLeaveTypeAttachmentRequired(form.normalizeGuid(leaveType.id), formContext);
                return;
            }

            form.setAttachmentFieldVisibility(formContext, true);

            // Submitted requests are locked, so a mandatory empty field would only block the approvers
            if (formContext.getAttribute("statuscode").getValue() !== form.config.draftStatus) {
                return;
            }

            form.getSickLeaveAttachmentReason(formContext)
                .then(function (reason) {
                    if (checkId !== form.__attachmentCheckId) return;
                    form.setAttachmentMandatory(formContext, reason);
                })
                .catch(function (error) {
                    // Send for Approval repeats the check and stops if it fails again
                    console.error("Error checking the Sick Leave attachment rule: " + error.message);
                });
        } catch (error) {
            console.error("Error in refreshAttachmentRule: " + error.message);
        }
    },

    getLookup: function (formContext, fieldName) {
        var attr = formContext.getAttribute(fieldName);
        var value = attr ? attr.getValue() : null;
        return value && value.length > 0 ? value[0] : null;
    },

    isSickLeaveType: function (leaveType) {
        return !!leaveType && (leaveType.name || "").toLowerCase().indexOf("sick") !== -1;
    },

    /**
     * Why this Sick Leave needs an attachment, or null when it doesn't (Promise).
     * - 2 days or more: always.
     * - Less than 2 days: when the employee already has an HR Approved Sick Leave starting in the same calendar quarter.
     */
    getSickLeaveAttachmentReason: function (formContext) {
        var form = LeaveRequest.Form;
        var config = form.config;

        if (!form.isSickLeaveType(form.getLookup(formContext, config.leaveTypeField))) {
            return Promise.resolve(null);
        }

        var startValue = formContext.getAttribute(config.startTimeField).getValue();
        var endValue = formContext.getAttribute(config.endTimeField).getValue();

        // Counted from the dates: Number of Days isn't recalculated when only the Leave Type changes
        var days = startValue && endValue
            ? form.calculateLeaveDaysExcludingNonWorkingDays(new Date(startValue), new Date(endValue), {}, false)
            : (formContext.getAttribute(config.numberOfDaysField).getValue() || 0);

        if (days >= config.sickLeaveCertificateDays) {
            return Promise.resolve("A DHA approved certificate must be attached for Sick Leave of " +
                config.sickLeaveCertificateDays + " days or more.");
        }

        var resource = form.getLookup(formContext, config.resourceField);
        if (!resource || !startValue) {
            return Promise.resolve(null);
        }

        return form.hasApprovedSickLeaveInQuarter(resource.id, new Date(startValue), formContext.data.entity.getId())
            .then(function (found) {
                return found
                    ? "Only one Sick Leave per quarter is allowed without a medical report. This employee already has an approved Sick Leave in this quarter, so an attachment is required."
                    : null;
            });
    },

    /**
     * Does the employee have another HR Approved Sick Leave whose Start Date is in the same calendar quarter?
     */
    hasApprovedSickLeaveInQuarter: function (resourceId, startDate, currentRecordId) {
        var form = LeaveRequest.Form;
        var config = form.config;
        var quarterMonth = Math.floor(startDate.getMonth() / 3) * 3;
        var quarterStart = form.getDateKey(new Date(startDate.getFullYear(), quarterMonth, 1));
        var quarterEnd = form.getDateKey(new Date(startDate.getFullYear(), quarterMonth + 3, 0));

        var fetchXml = [
            "<fetch top='1'>",
            "  <entity name='bcc_leaverequest'>",
            "    <attribute name='bcc_leaverequestid' />",
            "    <filter type='and'>",
            "      <condition attribute='" + config.resourceField + "' operator='eq' value='" + form.normalizeGuid(resourceId) + "' />",
            "      <condition attribute='statuscode' operator='eq' value='" + config.hrApprovedStatus + "' />",
            "      <condition attribute='" + config.startTimeField + "' operator='on-or-after' value='" + quarterStart + "' />",
            "      <condition attribute='" + config.startTimeField + "' operator='on-or-before' value='" + quarterEnd + "' />",
            currentRecordId
                ? "      <condition attribute='bcc_leaverequestid' operator='ne' value='" + form.normalizeGuid(currentRecordId) + "' />"
                : "",
            "    </filter>",
            "    <link-entity name='" + config.leaveTypeLogicalName + "' from='bcc_leavetypeid' to='" + config.leaveTypeField + "' link-type='inner'>",
            "      <filter>",
            "        <condition attribute='bcc_name' operator='like' value='%sick%' />",
            "      </filter>",
            "    </link-entity>",
            "  </entity>",
            "</fetch>"
        ].join("");

        return Xrm.WebApi.retrieveMultipleRecords("bcc_leaverequest", "?fetchXml=" + encodeURIComponent(fetchXml))
            .then(function (result) {
                return result.entities.length > 0;
            });
    },

    /**
     * Is a file attached? Uses the form value, then the saved record (Promise).
     */
    hasAttachment: function (formContext) {
        var field = LeaveRequest.Form.config.attachmentField;
        var attr = formContext.getAttribute(field);
        var value = attr ? attr.getValue() : null;

        if (value && value.length !== 0) {
            return Promise.resolve(true);
        }

        var recordId = LeaveRequest.Form.normalizeGuid(formContext.data.entity.getId());
        // Not saved yet, or the file was just removed on the form
        if (!recordId || (attr && attr.getIsDirty())) {
            return Promise.resolve(false);
        }

        return Xrm.WebApi.retrieveRecord("bcc_leaverequest", recordId, "?$select=" + field)
            .then(function (record) {
                return !!record[field];
            });
    },

    /**
     * Make the Attachment mandatory and show why; reason = null removes both.
     */
    setAttachmentMandatory: function (formContext, reason) {
        var notificationId = "sickLeaveAttachment";
        var attr = formContext.getAttribute(LeaveRequest.Form.config.attachmentField);
        var isExistingRecord = formContext.ui.getFormType() !== 1;

        if (attr) {
            attr.setRequiredLevel(reason && isExistingRecord ? "required" : "none");
        }

        if (reason) {
            formContext.ui.setFormNotification(
                reason + (isExistingRecord ? "" : " Save the request first, then add the file."), "WARNING", notificationId);
        } else {
            formContext.ui.clearFormNotification(notificationId);
        }
    },

    /**
     * Fetch Leave Type record and check if attachment is required
     */
    checkLeaveTypeAttachmentRequired: function (leaveTypeId, formContext) {
        try {
            var checkId = LeaveRequest.Form.__attachmentCheckId;
            var config = LeaveRequest.Form.config;
            var fetchXml = [
                "<fetch top='1'>",
                "  <entity name='" + config.leaveTypeLogicalName + "'>",
                "    <attribute name='" + config.attachmentRequiredField + "' />",
                "    <filter type='and'>",
                "      <condition attribute='bcc_leavetypeid' operator='eq' value='" + leaveTypeId + "' />",
                "    </filter>",
                "  </entity>",
                "</fetch>"
            ].join("");

            Xrm.WebApi.retrieveMultipleRecords(config.leaveTypeLogicalName, "?fetchXml=" + encodeURIComponent(fetchXml))
                .then(function (result) {
                    if (checkId !== LeaveRequest.Form.__attachmentCheckId) return; // form changed meanwhile

                    var attachmentRequired = false;

                    if (result.entities.length > 0) {
                        var leaveType = result.entities[0];
                        var attachmentField = leaveType[config.attachmentRequiredField];

                        // Check if attachment required is true (handle both boolean and integer values)
                        attachmentRequired = attachmentField === true || attachmentField === 1 || attachmentField === "true";
                    }

                    LeaveRequest.Form.setAttachmentFieldVisibility(formContext, attachmentRequired);
                    console.log("Attachment requirement checked: " + (attachmentRequired ? "Required" : "Not Required"));
                })
                .catch(function (error) {
                    console.error("Error fetching leave type record: " + error.message);
                    if (checkId !== LeaveRequest.Form.__attachmentCheckId) return;
                    LeaveRequest.Form.setAttachmentFieldVisibility(formContext, false);
                });
        } catch (error) {
            console.error("Error in checkLeaveTypeAttachmentRequired: " + error.message);
        }
    },

    /**
     * Set Attachment Field Visibility based on requirement
     */
    setAttachmentFieldVisibility: function (formContext, isVisible) {
        try {
            var attachmentControl = formContext.getControl(LeaveRequest.Form.config.attachmentField);

            if (attachmentControl) {
                attachmentControl.setVisible(isVisible);
                // if (isVisible)
                //     formContext.getAttribute(LeaveRequest.Form.config.attachmentField).setRequiredLevel("required");
                // else {
                //     formContext.getAttribute(LeaveRequest.Form.config.attachmentField).setRequiredLevel("none");
                // }
                console.log("Attachment field visibility set to: " + (isVisible ? "Visible" : "Hidden"));
            } else {
                console.warn("Attachment control not found on form");
            }
        } catch (error) {
            console.error("Error setting attachment field visibility: " + error.message);
        }
    }
};

LeaveRequest.Ribbon = {

    /**
     * Send for Approval: checks the Sick Leave attachment rule, then sets the status to Pending Approval
     * and Submitted On to the current date, and saves.
     * The request stays in Draft when the attachment is missing or the save fails.
     */
    onClickSendForApproval: function (formContext) {
        var form = LeaveRequest.Form;
        var statusAttr = formContext.getAttribute("statuscode");
        var previousStatus = statusAttr.getValue();
        var submittedOnAttr = formContext.getAttribute(form.config.submittedOnField);
        var previousSubmittedOn = submittedOnAttr ? submittedOnAttr.getValue() : null;

        form.showProgress("Checking leave request...");

        return form.getSickLeaveAttachmentReason(formContext)
            .then(function (reason) {
                if (!reason) return null;
                return form.hasAttachment(formContext).then(function (attached) {
                    return attached ? null : reason;
                });
            })
            .then(function (missingReason) {
                if (missingReason) {
                    form.hideProgress();
                    form.setAttachmentFieldVisibility(formContext, true);
                    form.setAttachmentMandatory(formContext, missingReason);
                    Xrm.Navigation.openErrorDialog({ message: missingReason });
                    return;
                }

                // Loaded first so onSave validates in one go instead of holding this save and starting another
                return form.loadLeaveRestrictionDays(formContext)
                    .then(function () {
                        statusAttr.setValue(form.config.pendingApprovalStatus);
                        if (submittedOnAttr) {
                            submittedOnAttr.setValue(new Date());
                            submittedOnAttr.setSubmitMode("always"); // saved even when the field is read-only
                        } else {
                            console.warn(form.config.submittedOnField + " is not on the form, so it was not updated.");
                        }
                        return formContext.data.entity.save();
                    })
                    .then(function () {
                        form.hideProgress();
                        form.showSuccessAlert("Leave request sent for approval successfully.");
                    });
            })
            .catch(function (error) {
                statusAttr.setValue(previousStatus);
                if (submittedOnAttr) {
                    submittedOnAttr.setValue(previousSubmittedOn);
                }
                form.hideProgress();
                console.error("Error in onClickSendForApproval: " + (error && error.message));
                form.showErrorAlert("Failed to send leave request for approval. Please try again.");
            });
    }
};
