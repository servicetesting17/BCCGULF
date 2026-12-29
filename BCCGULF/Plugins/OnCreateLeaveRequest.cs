using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;

namespace BCCGULF.Plugins
{
    public class OnCreateLeaveRequest : IPlugin
    {
        private const int ProbationDays = 180;
        private static readonly string[] ProbationAllowedLeaveTypes = { "Unpaid Leave", "Unpaid Sick Leave", "Emergency Leave- Staff", "Emergency Leave- Worker" };

        public void Execute(IServiceProvider serviceProvider)
        {
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(context.UserId);

            if (context.InputParameters == null || !context.InputParameters.Contains("Target") || !(context.InputParameters["Target"] is Entity))
            {
                return;
            }

            var target = (Entity)context.InputParameters["Target"];

            if (target.LogicalName != LeaveRequest.EntityName)
                return;

            try
            {
                tracingService.Trace("OnCreateLeaveRequest: Plugin execution started.");
                // ── Step 1: Get BookableResource and LeaveType from target ──
                if (!target.Contains(LeaveRequest.BookableResource) || target[LeaveRequest.BookableResource] == null)
                {
                    tracingService.Trace("BookableResource is not set on the Leave Request. Exiting.");
                    return;
                }

                if (!target.Contains(LeaveRequest.LeaveType) || target[LeaveRequest.LeaveType] == null)
                {
                    tracingService.Trace("LeaveType is not set on the Leave Request. Exiting.");
                    return;
                }

                var bookableResourceRef = target.GetAttributeValue<EntityReference>(LeaveRequest.BookableResource);
                var leaveTypeRef = target.GetAttributeValue<EntityReference>(LeaveRequest.LeaveType);

                tracingService.Trace("BookableResource: {0}, LeaveType: {1}", bookableResourceRef.Id, leaveTypeRef.Id);

                // ── Step 2: Get LeaveDays from target (null → 0) ──
                decimal leaveDays = target.Contains(LeaveRequest.LeaveDays) && target[LeaveRequest.LeaveDays] != null
                    ? target.GetAttributeValue<decimal>(LeaveRequest.LeaveDays)
                    : 0m;

                tracingService.Trace("LeaveDays requested: {0}", leaveDays);

                // ── Step 2b: Compensatory Leave — Number of Days = count of selected attendance records ──
                if (Common.Common.IsCompensatoryLeave(Common.Common.GetLeaveTypeName(service, leaveTypeRef)))
                {
                    leaveDays = Common.Common.CountAttendanceRecords(target.GetAttributeValue<string>(LeaveRequest.Attendance));
                    target[LeaveRequest.LeaveDays] = leaveDays;
                    tracingService.Trace("Compensatory Leave: LeaveDays set from attendance count: {0}", leaveDays);

                    target[LeaveRequest.PrimaryName] = Common.Common.BuildLeaveRequestName(service, bookableResourceRef, leaveTypeRef,
                        target.GetAttributeValue<DateTime?>(LeaveRequest.StartTime), target.GetAttributeValue<DateTime?>(LeaveRequest.EndTime), leaveDays);
                    tracingService.Trace("bcc_name set to: {0}", target[LeaveRequest.PrimaryName]);
                    return;
                }

                // ── Step 2a: Within 180 days of joining only Unpaid Leave / Unpaid Sick Leave / Emergency Leave are allowed ──
                ValidateProbationLeaveType(service, target, bookableResourceRef, leaveTypeRef, tracingService);

                // ── Step 3: Query Leave Balance matching BookableResource AND LeaveType ──
                string fetchXml = string.Format(@"
                    <fetch version='1.0' output-format='xml-platform' mapping='logical' distinct='false' top='1'>
                      <entity name='{0}'>
                        <attribute name='{1}' />
                        <attribute name='{2}' />
                        <filter type='and'>
                          <condition attribute='statecode' operator='eq' value='0' />
                          <condition attribute='{3}' operator='eq' value='{5}' />
                          <condition attribute='{4}' operator='eq' value='{6}' />
                        </filter>
                      </entity>
                    </fetch>",
                    LeaveBalance.EntityName,        // {0} bcc_leavebalance
                    LeaveBalance.PrimaryKey,         // {1} bcc_leavebalanceid
                    LeaveBalance.AvailableLeaves,    // {2} bcc_availableleaves
                    LeaveBalance.BookableResource,   // {3} bcc_bookableresourceid
                    LeaveBalance.LeaveType,          // {4} bcc_leavetypeid
                    bookableResourceRef.Id,          // {5} bookable resource id
                    leaveTypeRef.Id);                // {6} leave type id

                var leaveBalances = service.RetrieveMultiple(new FetchExpression(fetchXml));
                tracingService.Trace("Leave Balance records found: {0}", leaveBalances.Entities.Count);

                if (leaveBalances.Entities.Count == 0)
                {
                    tracingService.Trace("No matching Leave Balance found for this resource and leave type.");
                    throw new InvalidPluginExecutionException("No Leave Balance record found for this resource and leave type.");
                }

                var leaveBalance = leaveBalances.Entities[0];
                tracingService.Trace("Leave Balance record found: {0}", leaveBalance.Id);

                // ── Step 4: Get Available Balance (null → 0) ──
                decimal availableBalance = leaveBalance.Contains(LeaveBalance.AvailableLeaves) && leaveBalance[LeaveBalance.AvailableLeaves] != null
                    ? leaveBalance.GetAttributeValue<decimal>(LeaveBalance.AvailableLeaves)
                    : 0m;

                tracingService.Trace("Available Balance: {0}, Requested Days: {1}", availableBalance, leaveDays);

                // ── Step 5: Validate — if requested days exceed available balance, throw error ──
                // For Annual Leave, months still to be credited from Projected Leaves count towards the balance
                if (leaveDays > availableBalance)
                {
                    DateTime? leaveEndTime = target.GetAttributeValue<DateTime?>(LeaveRequest.EndTime);
                    decimal projectedBalance = leaveEndTime.HasValue
                        ? GetProjectedAnnualLeaveBalance(service, bookableResourceRef, leaveTypeRef, leaveEndTime.Value, tracingService)
                        : 0m;
                    if (projectedBalance > 0)
                    {
                        availableBalance += projectedBalance;
                        tracingService.Trace("Projected Annual Leave balance added: {0}. Available incl. projected: {1}", projectedBalance, availableBalance);
                    }
                }

                if (leaveDays > availableBalance)
                {
                    tracingService.Trace("Insufficient balance. Available: {0}, Requested: {1}", availableBalance, leaveDays);
                    throw new InvalidPluginExecutionException(
                        string.Format("Insufficient leave balance. Available balance is {0} day(s), but you requested {1} day(s).", availableBalance, leaveDays));
                }

                // ── Step 6: Validate — overlapping Leave Requests are not allowed ──
                DateTime? newStartTime = target.Contains(LeaveRequest.StartTime) && target[LeaveRequest.StartTime] != null
                    ? target.GetAttributeValue<DateTime?>(LeaveRequest.StartTime)
                    : null;

                DateTime? newEndTime = target.Contains(LeaveRequest.EndTime) && target[LeaveRequest.EndTime] != null
                    ? target.GetAttributeValue<DateTime?>(LeaveRequest.EndTime)
                    : null;

                if (newStartTime.HasValue && newEndTime.HasValue)
                {
                    tracingService.Trace("Checking for overlapping leave requests. Start: {0}, End: {1}",
                        newStartTime.Value.ToString("dd/MM/yyyy"), newEndTime.Value.ToString("dd/MM/yyyy"));

                    // Overlap condition: ExistingStart < NewEnd AND ExistingEnd > NewStart
                    // Only check Active (1) and Approved (2) status — ignore Rejected
                    string overlapFetchXml = string.Format(@"
                        <fetch version='1.0' output-format='xml-platform' mapping='logical' distinct='false' top='1'>
                          <entity name='{0}'>
                            <attribute name='{1}' />
                            <filter type='and'>
                              <condition attribute='{2}' operator='eq' value='{6}' />
                              <condition attribute='{3}' operator='eq' value='{7}' />
                              <condition attribute='{4}' operator='lt' value='{8}' />
                              <condition attribute='{5}' operator='gt' value='{9}' />
                              <condition attribute='statuscode' operator='in'>
                                <value>{10}</value>
                                <value>{11}</value>
                              </condition>
                            </filter>
                          </entity>
                        </fetch>",
                        LeaveRequest.EntityName,        // {0}
                        LeaveRequest.PrimaryKey,        // {1}
                        LeaveRequest.BookableResource,  // {2}
                        LeaveRequest.LeaveType,         // {3}
                        LeaveRequest.StartTime,         // {4} ExistingStart < NewEnd
                        LeaveRequest.EndTime,           // {5} ExistingEnd > NewStart
                        bookableResourceRef.Id,         // {6}
                        leaveTypeRef.Id,                // {7}
                        newEndTime.Value.ToString("yyyy-MM-ddTHH:mm:ssZ"),   // {8}
                        newStartTime.Value.ToString("yyyy-MM-ddTHH:mm:ssZ"), // {9}
                        (int)LeaveRequest.StatusReason_OptionSet.PendingApproval,     // {10}
                        (int)LeaveRequest.StatusReason_OptionSet.HRApproved);  // {11}

                    var overlappingRequests = service.RetrieveMultiple(new FetchExpression(overlapFetchXml));
                    tracingService.Trace("Overlapping Leave Requests found: {0}", overlappingRequests.Entities.Count);

                    if (overlappingRequests.Entities.Count > 0)
                    {
                        tracingService.Trace("Overlapping leave request detected. Blocking creation.");
                        throw new InvalidPluginExecutionException(
                            string.Format("An overlapping leave request already exists for this resource and leave type between {0} and {1}.",
                                newStartTime.Value.ToString("dd/MM/yyyy"), newEndTime.Value.ToString("dd/MM/yyyy")));
                    }

                    tracingService.Trace("No overlapping leave requests found.");
                }

                // ── Step 7: Set bcc_name = ResourceName - LeaveTypeName - StartDate - EndDate - LeaveDays ──
                string name = Common.Common.BuildLeaveRequestName(service, bookableResourceRef, leaveTypeRef,
                    target.GetAttributeValue<DateTime?>(LeaveRequest.StartTime), target.GetAttributeValue<DateTime?>(LeaveRequest.EndTime), leaveDays);
                target[LeaveRequest.PrimaryName] = name;
                // ———— Step 8: Fetch previous HR-approved leave request for this booker (any leave type) ————
                string previousLeaveFetchXml = string.Format(@"
                    <fetch version='1.0' output-format='xml-platform' mapping='logical' distinct='false' top='1'>
                      <entity name='{0}'>
                        <attribute name='{1}' />
                        <attribute name='{2}' />
                        <attribute name='{3}' />
                        <attribute name='{7}' />
                        <filter type='and'>
                          <condition attribute='{4}' operator='eq' value='{5}' />
                          <condition attribute='{6}' operator='eq' value='2' />
                        </filter>
                        <order attribute='createdon' descending='true' />
                      </entity>
                    </fetch>",
                    LeaveRequest.EntityName,           // {0} bcc_leaverequest
                    LeaveRequest.StartTime,            // {1} bcc_starttime
                    LeaveRequest.EndTime,              // {2} bcc_endtime
                    LeaveRequest.LeaveDays,            // {3} bcc_leavedays
                    LeaveRequest.BookableResource,     // {4} bcc_bookableresourceid
                    bookableResourceRef.Id,            // {5} booker id
                    LeaveRequest.StatusReason,          // {6} statuscode (2 = HRApproved),
                    LeaveRequest.LeaveType);           // {7} bcc_leavetypeid

                var previousLeaveRequests = service.RetrieveMultiple(new FetchExpression(previousLeaveFetchXml));
                tracingService.Trace("Previous HR-approved leave requests found: {0}", previousLeaveRequests.Entities.Count);

                if (previousLeaveRequests.Entities.Count > 0)
                {
                    var previousLeaveRequest = previousLeaveRequests.Entities[0];
                    tracingService.Trace("Previous leave request found: {0}", previousLeaveRequest.Id);

                    // Extract dates and days from previous request
                    DateTime? previousStartTime = previousLeaveRequest.Contains(LeaveRequest.StartTime) && previousLeaveRequest[LeaveRequest.StartTime] != null
                        ? previousLeaveRequest.GetAttributeValue<DateTime>(LeaveRequest.StartTime)
                        : (DateTime?)null;

                    DateTime? previousEndTime = previousLeaveRequest.Contains(LeaveRequest.EndTime) && previousLeaveRequest[LeaveRequest.EndTime] != null
                        ? previousLeaveRequest.GetAttributeValue<DateTime>(LeaveRequest.EndTime)
                        : (DateTime?)null;

                    decimal previousLeaveDays = previousLeaveRequest.Contains(LeaveRequest.LeaveDays) && previousLeaveRequest[LeaveRequest.LeaveDays] != null
                        ? previousLeaveRequest.GetAttributeValue<decimal>(LeaveRequest.LeaveDays)
                        : 0m;

                    tracingService.Trace("Previous leave data - StartTime: {0}, EndTime: {1}, LeaveDays: {2}",
                        previousStartTime ?? DateTime.MinValue, previousEndTime ?? DateTime.MinValue, previousLeaveDays);

                    //// Update current leave request with previous leave information
                    //var leaveRequestUpdateEntity = new Entity(LeaveRequest.EntityName, postImage.Id);

                    if (previousStartTime.HasValue)
                        target[LeaveRequest.PreviousLeaveDateFrom] = previousStartTime.Value;

                    if (previousEndTime.HasValue)
                        target[LeaveRequest.PreviousLeaveDateTo] = previousEndTime.Value;

                    target[LeaveRequest.PreviousLeaveDays] = previousLeaveDays;

                    var previousLeaveTypeRef = previousLeaveRequest.GetAttributeValue<EntityReference>(LeaveRequest.LeaveType);
                    if (previousLeaveTypeRef != null)
                        target[LeaveRequest.LastLeaveType] = new EntityReference(previousLeaveTypeRef.LogicalName, previousLeaveTypeRef.Id);

                    tracingService.Trace("Current leave request updated with previous leave information.");
                }
                else
                {
                    tracingService.Trace("No previous HR-approved leave request found for this booker. Skipping previous leave data update.");
                }

                tracingService.Trace("bcc_name set to: {0}", name);

                tracingService.Trace("Balance check passed. Available: {0}, Requested: {1}", availableBalance, leaveDays);
                tracingService.Trace("OnCreateLeaveRequest: Plugin execution completed successfully.");
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                tracingService.Trace("OnCreateLeaveRequest: Error - {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "An error occurred in OnCreateLeaveRequest plugin: " + ex.Message, ex);
            }
        }

        /// <summary>
        /// Blocks every leave type except Unpaid Leave, Unpaid Sick Leave and Emergency Leave when the leave starts
        /// within 180 days of the resource's joining date. Uses today when the leave has no start time.
        /// </summary>
        private static void ValidateProbationLeaveType(IOrganizationService service, Entity target,
            EntityReference bookableResourceRef, EntityReference leaveTypeRef, ITracingService tracingService)
        {
            var resource = service.Retrieve(BookableResource.EntityName, bookableResourceRef.Id,
                new ColumnSet(BookableResource.JoiningDate, BookableResource.DateofJoining));

            // Same joining date fields and timezone adjustment as GenerateLeaveBalance
            DateTime? joiningDate = resource.GetAttributeValue<DateTime?>(BookableResource.JoiningDate)
                ?? resource.GetAttributeValue<DateTime?>(BookableResource.DateofJoining);

            if (!joiningDate.HasValue)
            {
                tracingService.Trace("Joining Date is not set. Skipping probation leave type validation.");
                return;
            }

            DateTime joined = joiningDate.Value.AddHours(6).Date;
            DateTime leaveStart = (target.GetAttributeValue<DateTime?>(LeaveRequest.StartTime) ?? DateTime.UtcNow).AddHours(6).Date;
            int daysSinceJoining = (leaveStart - joined).Days;

            tracingService.Trace("Joining Date: {0:yyyy-MM-dd}, Leave Start: {1:yyyy-MM-dd}, Days since joining: {2}",
                joined, leaveStart, daysSinceJoining);

            if (daysSinceJoining >= ProbationDays)
                return;

            string leaveTypeName = Common.Common.GetLeaveTypeName(service, leaveTypeRef) ?? string.Empty;

            // Ignore case, spaces and punctuation, and allow suffixes such as "- STAFF":
            // "UNPAID SICK LEAVE- STAFF" matches "Unpaid Sick Leave", "Emergency Leave - worker" matches "Emergency Leave- Worker"
            string normalizedName = NormalizeLeaveTypeName(leaveTypeName);
            foreach (string allowed in ProbationAllowedLeaveTypes)
            {
                if (normalizedName.StartsWith(NormalizeLeaveTypeName(allowed), StringComparison.Ordinal))
                {
                    tracingService.Trace("Leave type '{0}' is allowed within {1} days of joining (matches '{2}').",
                        leaveTypeName, ProbationDays, allowed);
                    return;
                }
            }

            tracingService.Trace("Leave type '{0}' is not allowed within {1} days of joining.", leaveTypeName, ProbationDays);
            throw new InvalidPluginExecutionException(string.Format(
                "Within the first {0} days of joining (joined {1:dd/MM/yyyy}) only {2} can be applied. Eligible for {3} from {4:dd/MM/yyyy}.",
                ProbationDays, joined, FormatLeaveTypeList(ProbationAllowedLeaveTypes), leaveTypeName, joined.AddDays(ProbationDays)));
        }

        /// <summary>Lower-case letters and digits only, e.g. "UNPAID SICK LEAVE- STAFF" → "unpaidsickleavestaff".</summary>
        private static string NormalizeLeaveTypeName(string name)
        {
            var chars = new System.Text.StringBuilder();
            foreach (char c in name ?? string.Empty)
            {
                if (char.IsLetterOrDigit(c))
                    chars.Append(char.ToLowerInvariant(c));
            }
            return chars.ToString();
        }

        /// <summary>Formats names as "A, B or C".</summary>
        private static string FormatLeaveTypeList(string[] names)
        {
            if (names.Length < 2)
                return string.Join(string.Empty, names);

            return string.Join(", ", names, 0, names.Length - 1) + " or " + names[names.Length - 1];
        }

        /// <summary>
        /// Returns the Annual Leave days still to be credited from the resource's Projected Leaves,
        /// i.e. the sum of Days on active projected months after the current month and up to the leave end month.
        /// Returns 0 when the leave type is not Annual Leave.
        /// </summary>
        private static decimal GetProjectedAnnualLeaveBalance(IOrganizationService service, EntityReference bookableResourceRef,
            EntityReference leaveTypeRef, DateTime leaveEndTime, ITracingService tracingService)
        {
            string leaveTypeName = Common.Common.GetLeaveTypeName(service, leaveTypeRef);

            if (leaveTypeName.IndexOf("Annual Leave", StringComparison.OrdinalIgnoreCase) < 0)
                return 0m;

            var query = new QueryExpression(ProjectedLeaves.EntityName)
            {
                ColumnSet = new ColumnSet(ProjectedLeaves.Month, ProjectedLeaves.Year, ProjectedLeaves.Days)
            };
            query.Criteria.AddCondition(ProjectedLeaves.Status, ConditionOperator.Equal, (int)ProjectedLeaves.Status_OptionSet.Active);
            query.Criteria.AddCondition(ProjectedLeaves.BookableResource, ConditionOperator.Equal, bookableResourceRef.Id);

            var projectedLeaves = service.RetrieveMultiple(query);

            var today = DateTime.UtcNow;
            int currentPeriod = today.Year * 12 + today.Month;
            int endPeriod = leaveEndTime.Year * 12 + leaveEndTime.Month;
            int futureMonths = 0;
            decimal projectedBalance = 0m;

            foreach (var projectedLeave in projectedLeaves.Entities)
            {
                int month = projectedLeave.GetAttributeValue<int?>(ProjectedLeaves.Month) ?? 0;
                int year = projectedLeave.GetAttributeValue<int?>(ProjectedLeaves.Year) ?? 0;
                if (month == 0 || year == 0)
                    continue;

                int period = year * 12 + month;
                if (period > currentPeriod && period <= endPeriod)
                {
                    futureMonths++;
                    projectedBalance += projectedLeave.GetAttributeValue<decimal?>(ProjectedLeaves.Days) ?? 0m;
                }
            }

            tracingService.Trace("Projected Leaves - Future months up to {0}: {1}, Projected balance: {2}",
                leaveEndTime.ToString("yyyy-MM"), futureMonths, projectedBalance);

            return projectedBalance;
        }
    }
}
