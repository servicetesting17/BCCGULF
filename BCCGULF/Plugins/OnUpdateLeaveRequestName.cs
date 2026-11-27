using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;

namespace BCCGULF.Plugins
{
    /// <summary>
    /// Leave Request — Update (Pre-Operation).
    /// Filtering attributes: bcc_bookableresourceid, bcc_leavetypeid, bcc_starttime, bcc_endtime, bcc_leavedays, bcc_attendance.
    /// Rebuilds bcc_name (ResourceName - LeaveTypeName - StartDate - EndDate - LeaveDays) from the new values,
    /// falling back to the Pre Image "PreImage" (or the record) for fields not in this update.
    /// Register with an Execution Order after OnUpdateLeaveRequestAttendance so Compensatory Leave days are already set.
    /// </summary>
    public class OnUpdateLeaveRequestName : IPlugin
    {
        private static readonly string[] NameFields =
        {
            LeaveRequest.BookableResource, LeaveRequest.LeaveType, LeaveRequest.StartTime, LeaveRequest.EndTime, LeaveRequest.LeaveDays
        };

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

            if (target.LogicalName != LeaveRequest.EntityName)
                return;

            try
            {
                tracingService.Trace("OnUpdateLeaveRequestName: Plugin execution started.");

                if (Array.TrueForAll(NameFields, field => !target.Contains(field)))
                {
                    tracingService.Trace("No name field in this update. Exiting.");
                    return;
                }

                // ── Step 1: Current values for fields not in this update ──
                Entity current = context.PreEntityImages.Contains("PreImage")
                    ? context.PreEntityImages["PreImage"]
                    : service.Retrieve(LeaveRequest.EntityName, target.Id, new ColumnSet(NameFields));

                // ── Step 2: Rebuild the name from the new values ──
                decimal? leaveDays = GetValue<decimal?>(target, current, LeaveRequest.LeaveDays);

                string name = Common.Common.BuildLeaveRequestName(service,
                    GetValue<EntityReference>(target, current, LeaveRequest.BookableResource),
                    GetValue<EntityReference>(target, current, LeaveRequest.LeaveType),
                    GetValue<DateTime?>(target, current, LeaveRequest.StartTime),
                    GetValue<DateTime?>(target, current, LeaveRequest.EndTime),
                    leaveDays ?? 0m);

                target[LeaveRequest.PrimaryName] = name;
                tracingService.Trace("bcc_name set to: {0}", name);
            }
            catch (Exception ex)
            {
                tracingService.Trace("OnUpdateLeaveRequestName: Error - {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "An error occurred in OnUpdateLeaveRequestName plugin: " + ex.Message, ex);
            }
        }

        // Value from this update when present (even if cleared), otherwise the current value
        private static T GetValue<T>(Entity target, Entity current, string attributeName)
        {
            return target.Contains(attributeName)
                ? target.GetAttributeValue<T>(attributeName)
                : current.GetAttributeValue<T>(attributeName);
        }
    }
}
