using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BCCGULF.BatchJobs.Jobs
{
    /// <summary>
    /// Fills the previous leave fields (From, To, Days, Last Leave Type) on existing Leave Requests that are
    /// Pending Approval or Manager Approved, using the same rule as the OnCreateLeaveRequest plugin:
    ///   the most recently created HR Approved request of the same Bookable Resource, whatever its leave type.
    ///
    /// Only HR Approved requests created before the request being updated count, so a later leave is never
    /// shown as the "previous" one. As in the plugin, Compensatory Leave requests are skipped, and requests
    /// without a previous leave are left unchanged.
    /// Only records whose values change are updated, so the job can be re-run safely.
    /// </summary>
    public class PreviousLeaveBackfillJob
    {
        private const string CreatedOn = "createdon";
        private const int BatchSize = 50;

        private readonly IOrganizationService _service;
        private readonly bool _commit;
        private readonly bool _bypassPlugins;
        private readonly Guid? _recordId;
        private readonly string _outputFolder;

        public PreviousLeaveBackfillJob(IOrganizationService service, string[] args, bool commit)
        {
            _service = service;
            _commit = commit;
            _bypassPlugins = args.Contains("--bypass-plugins");

            // A --record without a valid id must stop the job, not fall back to every record
            if (args.Contains("--record"))
                _recordId = Guid.Parse(GetOption(args, "--record") ?? string.Empty);

            _outputFolder = GetOption(args, "--out") ?? Path.Combine(Environment.CurrentDirectory, "previous-leave-output");
        }

        public void Run()
        {
            Console.WriteLine("Previous leave backfill");
            Console.WriteLine("  Status  : Pending Approval, Manager Approved");
            Console.WriteLine("  Record  : {0}", _recordId.HasValue ? _recordId.Value.ToString() : "all");
            Console.WriteLine("  Plugins : {0}", _bypassPlugins ? "bypassed (--bypass-plugins)" : "run as normal");
            Console.WriteLine();

            List<Entity> requests = GetOpenRequests();
            Dictionary<Guid, List<Entity>> approvedByResource = GetApprovedRequestsByResource();

            var changes = new List<Change>();
            int compensatory = 0, noResource = 0, noPrevious = 0, alreadyCorrect = 0;

            foreach (Entity request in requests)
            {
                if (Common.Common.IsCompensatoryLeave(request.GetAttributeValue<EntityReference>(LeaveRequest.LeaveType)?.Name))
                {
                    compensatory++;
                    continue;
                }

                var resourceRef = request.GetAttributeValue<EntityReference>(LeaveRequest.BookableResource);
                if (resourceRef == null)
                {
                    noResource++;
                    continue;
                }

                // Newest first, so the first one created before this request is the previous leave
                DateTime createdOn = request.GetAttributeValue<DateTime>(CreatedOn);
                Entity previous = approvedByResource.TryGetValue(resourceRef.Id, out List<Entity> approved)
                    ? approved.FirstOrDefault(a => a.GetAttributeValue<DateTime>(CreatedOn) < createdOn)
                    : null;

                if (previous == null)
                {
                    noPrevious++;
                    continue;
                }

                var oldValues = new LeaveValues
                {
                    From = request.GetAttributeValue<DateTime?>(LeaveRequest.PreviousLeaveDateFrom),
                    To = request.GetAttributeValue<DateTime?>(LeaveRequest.PreviousLeaveDateTo),
                    Days = request.GetAttributeValue<decimal?>(LeaveRequest.PreviousLeaveDays),
                    LeaveType = request.GetAttributeValue<EntityReference>(LeaveRequest.LastLeaveType)
                };
                var newValues = new LeaveValues
                {
                    From = previous.GetAttributeValue<DateTime?>(LeaveRequest.StartTime),
                    To = previous.GetAttributeValue<DateTime?>(LeaveRequest.EndTime),
                    Days = previous.GetAttributeValue<decimal?>(LeaveRequest.LeaveDays) ?? 0m,
                    LeaveType = previous.GetAttributeValue<EntityReference>(LeaveRequest.LeaveType)
                };

                if (oldValues.SameAs(newValues))
                {
                    alreadyCorrect++;
                    continue;
                }

                changes.Add(new Change
                {
                    Id = request.Id,
                    Name = request.GetAttributeValue<string>(LeaveRequest.PrimaryName),
                    Resource = resourceRef.Name,
                    Status = ((LeaveRequest.StatusReason_OptionSet)request.GetAttributeValue<OptionSetValue>(LeaveRequest.StatusReason).Value).ToString(),
                    PreviousRequestId = previous.Id,
                    Old = oldValues,
                    New = newValues
                });
            }

            Console.WriteLine("Leave Requests found         : {0}", requests.Count);
            Console.WriteLine("  To update                  : {0}", changes.Count);
            Console.WriteLine("  Already correct            : {0}", alreadyCorrect);
            Console.WriteLine("  No previous approved leave : {0}", noPrevious);
            Console.WriteLine("  Compensatory Leave, skipped: {0}", compensatory);
            Console.WriteLine("  No Bookable Resource       : {0}", noResource);
            Console.WriteLine();

            Directory.CreateDirectory(_outputFolder);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string previewFile = Path.Combine(_outputFolder, "previous_leave_preview_" + stamp + ".csv");
            WriteCsv(previewFile, changes);
            Console.WriteLine("Preview saved to: {0}", previewFile);

            if (!_commit)
            {
                Console.WriteLine("DRY RUN: nothing was changed. Run again with --commit to apply.");
                return;
            }

            if (changes.Count == 0)
            {
                Console.WriteLine("Nothing to update.");
                return;
            }

            Console.WriteLine();
            Console.Write("Type UPDATE to update {0} Leave Request(s), anything else to cancel: ", changes.Count);
            if (!string.Equals(Console.ReadLine()?.Trim(), "UPDATE", StringComparison.Ordinal))
            {
                Console.WriteLine("Cancelled. Nothing was changed.");
                return;
            }

            ApplyChanges(changes);

            string resultFile = Path.Combine(_outputFolder, "previous_leave_result_" + stamp + ".csv");
            WriteCsv(resultFile, changes);
            int updated = changes.Count(c => c.Result == "Updated");
            Console.WriteLine("Done. Updated: {0}, failed: {1}", updated, changes.Count - updated);
            Console.WriteLine("Result saved to: {0}", resultFile);
        }

        private void ApplyChanges(List<Change> changes)
        {
            for (int start = 0; start < changes.Count; start += BatchSize)
            {
                List<Change> items = changes.Skip(start).Take(BatchSize).ToList();
                var request = new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = false },
                    Requests = new OrganizationRequestCollection()
                };

                foreach (Change change in items)
                {
                    // All four fields are always written, so they never describe two different leaves
                    var update = new UpdateRequest
                    {
                        Target = new Entity(LeaveRequest.EntityName, change.Id)
                        {
                            [LeaveRequest.PreviousLeaveDateFrom] = change.New.From,
                            [LeaveRequest.PreviousLeaveDateTo] = change.New.To,
                            [LeaveRequest.PreviousLeaveDays] = change.New.Days,
                            [LeaveRequest.LastLeaveType] = change.New.LeaveType == null
                                ? null
                                : new EntityReference(change.New.LeaveType.LogicalName, change.New.LeaveType.Id)
                        }
                    };
                    if (_bypassPlugins)
                        update.Parameters["BypassBusinessLogicExecution"] = "CustomSync,CustomAsync";
                    request.Requests.Add(update);
                }

                try
                {
                    var response = (ExecuteMultipleResponse)_service.Execute(request);

                    foreach (var fault in response.Responses.Where(r => r.Fault != null))
                        items[fault.RequestIndex].Result = "FAILED: " + fault.Fault.Message;
                    foreach (Change change in items.Where(c => c.Result == null))
                        change.Result = "Updated";
                }
                catch (Exception ex)
                {
                    // A timed-out batch may still finish on the server: run the job again to pick up whatever is left
                    foreach (Change change in items)
                        change.Result = "BATCH FAILED (re-run the job): " + ex.Message;
                }

                foreach (Change change in items.Where(c => c.Result != "Updated"))
                    Console.WriteLine("ERROR {0}: {1}", change.Name ?? change.Id.ToString(), change.Result);
                Console.WriteLine("Processed {0}/{1}", start + items.Count, changes.Count);
            }
        }

        private List<Entity> GetOpenRequests()
        {
            var query = new QueryExpression(LeaveRequest.EntityName)
            {
                ColumnSet = new ColumnSet(LeaveRequest.PrimaryName, LeaveRequest.BookableResource, LeaveRequest.LeaveType,
                    LeaveRequest.StatusReason, CreatedOn, LeaveRequest.PreviousLeaveDateFrom, LeaveRequest.PreviousLeaveDateTo,
                    LeaveRequest.PreviousLeaveDays, LeaveRequest.LastLeaveType)
            };
            query.Criteria.AddCondition(LeaveRequest.StatusReason, ConditionOperator.In,
                (int)LeaveRequest.StatusReason_OptionSet.PendingApproval,
                (int)LeaveRequest.StatusReason_OptionSet.ManagerApproved);
            if (_recordId.HasValue)
                query.Criteria.AddCondition(LeaveRequest.PrimaryKey, ConditionOperator.Equal, _recordId.Value);
            query.AddOrder(CreatedOn, OrderType.Ascending);
            query.AddOrder(LeaveRequest.PrimaryKey, OrderType.Ascending);

            return RetrieveAll(query);
        }

        /// <summary>HR Approved requests per Bookable Resource, most recently created first.</summary>
        private Dictionary<Guid, List<Entity>> GetApprovedRequestsByResource()
        {
            var query = new QueryExpression(LeaveRequest.EntityName)
            {
                ColumnSet = new ColumnSet(LeaveRequest.BookableResource, LeaveRequest.LeaveType, LeaveRequest.StartTime,
                    LeaveRequest.EndTime, LeaveRequest.LeaveDays, CreatedOn)
            };
            query.Criteria.AddCondition(LeaveRequest.StatusReason, ConditionOperator.Equal,
                (int)LeaveRequest.StatusReason_OptionSet.HRApproved);
            query.Criteria.AddCondition(LeaveRequest.BookableResource, ConditionOperator.NotNull);
            query.AddOrder(CreatedOn, OrderType.Descending);
            query.AddOrder(LeaveRequest.PrimaryKey, OrderType.Ascending);

            return RetrieveAll(query)
                .GroupBy(r => r.GetAttributeValue<EntityReference>(LeaveRequest.BookableResource).Id)
                .ToDictionary(g => g.Key, g => g.ToList());
        }

        private List<Entity> RetrieveAll(QueryExpression query)
        {
            var results = new List<Entity>();
            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };

            while (true)
            {
                EntityCollection page = _service.RetrieveMultiple(query);
                results.AddRange(page.Entities);

                if (!page.MoreRecords)
                    return results;

                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
        }

        private static void WriteCsv(string path, IEnumerable<Change> changes)
        {
            var sb = new StringBuilder();
            sb.AppendLine("LeaveRequestId,Name,Resource,Status,PreviousLeaveRequestId," +
                "OldFrom,OldTo,OldDays,OldLeaveType,NewFrom,NewTo,NewDays,NewLeaveType,Result");
            foreach (Change c in changes)
            {
                sb.AppendLine(string.Join(",", c.Id, Csv(c.Name), Csv(c.Resource), c.Status, c.PreviousRequestId,
                    c.Old.ToCsv(), c.New.ToCsv(), Csv(c.Result)));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        private static string GetOption(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private class LeaveValues
        {
            public DateTime? From { get; set; }
            public DateTime? To { get; set; }
            public decimal? Days { get; set; }
            public EntityReference LeaveType { get; set; }

            public bool SameAs(LeaveValues other)
            {
                return From == other.From && To == other.To && Days == other.Days && LeaveType?.Id == other.LeaveType?.Id;
            }

            public string ToCsv()
            {
                return string.Join(",", From?.ToString("yyyy-MM-dd HH:mm"), To?.ToString("yyyy-MM-dd HH:mm"),
                    Days?.ToString(System.Globalization.CultureInfo.InvariantCulture), Csv(LeaveType?.Name ?? LeaveType?.Id.ToString()));
            }
        }

        private class Change
        {
            public Guid Id { get; set; }
            public string Name { get; set; }
            public string Resource { get; set; }
            public string Status { get; set; }
            public Guid PreviousRequestId { get; set; }
            public LeaveValues Old { get; set; }
            public LeaveValues New { get; set; }
            public string Result { get; set; }
        }
    }
}
