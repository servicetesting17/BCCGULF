using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;

namespace BCCGULF.Plugins
{
    /// <summary>
    /// Attendance (new_biometric) — Create (Post-Operation).
    /// Finds an HR Approved Leave Request of the same Bookable Resource whose Start/End range
    /// covers the attendance date and sets it in the Leave Request lookup.
    /// </summary>
    public class OnCreateAttendanceSetLeaveRequest : IPlugin
    {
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
                tracingService.Trace("OnCreateAttendanceSetLeaveRequest: Plugin execution started.");

                if (target.GetAttributeValue<EntityReference>(Attendence.LeaveRequest) != null)
                {
                    tracingService.Trace("Leave Request is already set. Exiting.");
                    return;
                }

                // ── Step 1: Bookable Resource and Date from Attendance ──
                var bookableResourceRef = target.GetAttributeValue<EntityReference>(Attendence.Employee_ID);
                if (bookableResourceRef == null)
                {
                    tracingService.Trace("Employee_ID (BookableResource) is not set on Attendance. Exiting.");
                    return;
                }

                if (!target.Contains(Attendence.Date) || target[Attendence.Date] == null)
                {
                    tracingService.Trace("Date is not set on Attendance. Exiting.");
                    return;
                }

                // Date Only column — compare by calendar day
                DateTime attendanceDate = target.GetAttributeValue<DateTime>(Attendence.Date).Date;
                tracingService.Trace("BookableResource: {0}, Attendance Date: {1}",
                    bookableResourceRef.Id, attendanceDate.ToString("dd/MM/yyyy"));

                // ── Step 2: Approved Leave Request covering the date (Start <= day end, End >= day start) ──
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
                    tracingService.Trace("No approved Leave Request covers the attendance date. Exiting.");
                    return;
                }

                // ── Step 3: Set the Leave Request lookup ──
                var leaveRequest = leaveRequests.Entities[0];
                // Post-Operation: the record already exists, so update it
                var attendanceUpdate = new Entity(Attendence.EntityName, context.PrimaryEntityId);
                attendanceUpdate[Attendence.LeaveRequest] = new EntityReference(LeaveRequest.EntityName, leaveRequest.Id);
                service.Update(attendanceUpdate);

                tracingService.Trace("Leave Request set: {0} ({1})",
                    leaveRequest.GetAttributeValue<string>(LeaveRequest.PrimaryName), leaveRequest.Id);
                tracingService.Trace("OnCreateAttendanceSetLeaveRequest: Plugin execution completed successfully.");
            }
            catch (Exception ex)
            {
                tracingService.Trace("OnCreateAttendanceSetLeaveRequest: Error - {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "An error occurred in OnCreateAttendanceSetLeaveRequest plugin: " + ex.Message, ex);
            }
        }
    }
}
