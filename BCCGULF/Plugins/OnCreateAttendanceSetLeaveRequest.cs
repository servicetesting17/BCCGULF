using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;

namespace BCCGULF.Plugins
{
    /// <summary>
    /// Attendance (new_biometric) — Create and Update (Post-Operation).
    /// Update step: filtering attributes new_date, bcc_intime, bcc_outtime only (so the plugin's own
    /// update of bcc_compoffeligibility does not trigger it again).
    /// 1. Create only: finds an HR Approved Leave Request of the same Bookable Resource whose Start/End
    ///    range covers the attendance date and sets it in the Leave Request lookup.
    /// 2. Create and Update: sets Comp Off Eligibility to Yes when the attendance date is a Saturday,
    ///    Sunday or an active Holiday (bcc_holidays) and both Check In and Check Out times have data;
    ///    on Update it is set back to No when that is no longer true.
    /// The values are written in one update.
    /// </summary>
    public class OnCreateAttendanceSetLeaveRequest : IPlugin
    {
        private const string HolidayEntityName = "bcc_holidays";
        private const string HolidayStartDate = "bcc_holidaydate";
        private const string HolidayEndDate = "bcc_holidayenddate";

        public void Execute(IServiceProvider serviceProvider)
        {
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);

            if (context.InputParameters == null
                || !context.InputParameters.Contains("Target")
                || !(context.InputParameters["Target"] is Entity))
            {
                return;
            }

            var target = (Entity)context.InputParameters["Target"];

            if (target.LogicalName != Attendence.EntityName)
                return;

            try
            {
                tracingService.Trace("OnCreateAttendanceSetLeaveRequest: {0} started.", context.MessageName);

                bool isUpdate = string.Equals(context.MessageName, "Update", StringComparison.OrdinalIgnoreCase);

                // On Update the Target only holds the changed fields, so read the saved record
                // (Post-Operation: it already has the new values)
                Entity attendance = isUpdate
                    ? service.Retrieve(Attendence.EntityName, context.PrimaryEntityId,
                        new ColumnSet(Attendence.Date, Attendence.InTime, Attendence.OutTime, Attendence.CompOffEligibility))
                    : target;

                if (!attendance.Contains(Attendence.Date) || attendance[Attendence.Date] == null)
                {
                    tracingService.Trace("Date is not set on Attendance. Exiting.");
                    return;
                }

                // Date Only column — compare by calendar day
                DateTime attendanceDate = attendance.GetAttributeValue<DateTime>(Attendence.Date).Date;
                tracingService.Trace("Attendance Date: {0} ({1})", attendanceDate.ToString("dd/MM/yyyy"), attendanceDate.DayOfWeek);

                // Post-Operation: the record already exists, so collect the changes and update it once
                var attendanceUpdate = new Entity(Attendence.EntityName, context.PrimaryEntityId);

                bool eligible = IsCompOffEligible(service, tracingService, attendance, attendanceDate);
                if (isUpdate)
                {
                    // Only write when the value changes (also covers Date/Time edits that make it No again)
                    if (attendance.GetAttributeValue<bool>(Attendence.CompOffEligibility) != eligible)
                        attendanceUpdate[Attendence.CompOffEligibility] = eligible;
                }
                else
                {
                    if (eligible)
                        attendanceUpdate[Attendence.CompOffEligibility] = true;

                    // Leave Request lookup is set on Create only, as before
                    SetLeaveRequest(service, tracingService, target, attendanceDate, attendanceUpdate);
                }

                if (attendanceUpdate.Attributes.Count > 0)
                {
                    service.Update(attendanceUpdate);
                    tracingService.Trace("Attendance updated ({0} field(s)).", attendanceUpdate.Attributes.Count);
                }

                tracingService.Trace("OnCreateAttendanceSetLeaveRequest: Plugin execution completed successfully.");
            }
            catch (Exception ex)
            {
                tracingService.Trace("OnCreateAttendanceSetLeaveRequest: Error - {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "An error occurred in OnCreateAttendanceSetLeaveRequest plugin: " + ex.Message, ex);
            }
        }

        // ── Comp Off Eligibility: Saturday / Sunday / Holiday with both Check In and Check Out ──
        private static bool IsCompOffEligible(IOrganizationService service, ITracingService tracingService,
            Entity attendance, DateTime attendanceDate)
        {
            bool hasCheckIn = !string.IsNullOrWhiteSpace(attendance.GetAttributeValue<string>(Attendence.InTime));
            bool hasCheckOut = !string.IsNullOrWhiteSpace(attendance.GetAttributeValue<string>(Attendence.OutTime));

            if (!hasCheckIn || !hasCheckOut)
            {
                tracingService.Trace("Comp Off: Check In ({0}) / Check Out ({1}) missing. Not eligible.", hasCheckIn, hasCheckOut);
                return false;
            }

            bool isWeekend = attendanceDate.DayOfWeek == DayOfWeek.Saturday || attendanceDate.DayOfWeek == DayOfWeek.Sunday;
            bool isHoliday = !isWeekend && IsHoliday(service, attendanceDate);

            if (!isWeekend && !isHoliday)
            {
                tracingService.Trace("Comp Off: {0} is a working day. Not eligible.", attendanceDate.ToString("dd/MM/yyyy"));
                return false;
            }

            tracingService.Trace("Comp Off: eligible ({0}).", isWeekend ? "weekend" : "holiday");
            return true;
        }

        private static bool IsHoliday(IOrganizationService service, DateTime attendanceDate)
        {
            var query = new QueryExpression(HolidayEntityName)
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1
            };
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
            query.Criteria.AddCondition(HolidayStartDate, ConditionOperator.OnOrBefore, attendanceDate);

            // Holiday End Date on or after the day, or no End Date and a single-day holiday on the day
            var endFilter = new FilterExpression(LogicalOperator.Or);
            endFilter.AddCondition(HolidayEndDate, ConditionOperator.OnOrAfter, attendanceDate);

            var singleDay = new FilterExpression(LogicalOperator.And);
            singleDay.AddCondition(HolidayEndDate, ConditionOperator.Null);
            singleDay.AddCondition(HolidayStartDate, ConditionOperator.On, attendanceDate);
            endFilter.AddFilter(singleDay);

            query.Criteria.AddFilter(endFilter);

            return service.RetrieveMultiple(query).Entities.Count > 0;
        }

        // ── Leave Request: HR Approved Leave Request covering the date ──
        private static void SetLeaveRequest(IOrganizationService service, ITracingService tracingService,
            Entity target, DateTime attendanceDate, Entity attendanceUpdate)
        {
            if (target.GetAttributeValue<EntityReference>(Attendence.LeaveRequest) != null)
            {
                tracingService.Trace("Leave Request is already set.");
                return;
            }

            var bookableResourceRef = target.GetAttributeValue<EntityReference>(Attendence.Employee_ID);
            if (bookableResourceRef == null)
            {
                tracingService.Trace("Employee_ID (BookableResource) is not set on Attendance. Leave Request not set.");
                return;
            }

            // Approved Leave Request covering the date (Start <= day end, End >= day start)
            var query = new QueryExpression(LeaveRequest.EntityName)
            {
                ColumnSet = new ColumnSet(LeaveRequest.PrimaryName, LeaveRequest.StartTime, LeaveRequest.EndTime),
                TopCount = 1
            };
            query.Criteria.AddCondition(LeaveRequest.BookableResource, ConditionOperator.Equal, bookableResourceRef.Id);
            query.Criteria.AddCondition(LeaveRequest.StatusReason, ConditionOperator.Equal, (int)LeaveRequest.StatusReason_OptionSet.HRApproved);
            query.Criteria.AddCondition(LeaveRequest.StartTime, ConditionOperator.LessThan, attendanceDate.AddDays(1));
            query.Criteria.AddCondition(LeaveRequest.EndTime, ConditionOperator.GreaterEqual, attendanceDate);
            query.AddOrder(LeaveRequest.StartTime, OrderType.Descending);

            var leaveRequests = service.RetrieveMultiple(query);
            if (leaveRequests.Entities.Count == 0)
            {
                tracingService.Trace("No approved Leave Request covers the attendance date.");
                return;
            }

            var leaveRequest = leaveRequests.Entities[0];
            attendanceUpdate[Attendence.LeaveRequest] = new EntityReference(LeaveRequest.EntityName, leaveRequest.Id);

            tracingService.Trace("Leave Request set: {0} ({1})",
                leaveRequest.GetAttributeValue<string>(LeaveRequest.PrimaryName), leaveRequest.Id);
        }
    }
}
