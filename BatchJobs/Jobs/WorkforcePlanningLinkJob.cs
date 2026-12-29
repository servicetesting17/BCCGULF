using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BCCGULF.BatchJobs.Jobs
{
    /// <summary>
    /// Sets the Workforce Planning lookup on Bookable Resources from the active Workforce Planning records.
    /// A resource matches when all three are the same:
    ///   Workforce Planning Project  = Bookable Resource Project (new_project)
    ///   Workforce Planning Type     = Bookable Resource Type (new_type), compared by option label
    ///   Workforce Planning Position = Bookable Resource Designation ID (bcc_designation_id)
    ///
    /// Plans with an empty Project, Type or Position are not used. When several active plans have the same
    /// Project, Type and Position there is no single right answer, so their resources are reported and not changed.
    /// Resources without a match keep whatever they have; the lookup is never cleared.
    /// Only records whose value changes are updated, so the job can be re-run safely.
    /// </summary>
    public class WorkforcePlanningLinkJob
    {
        private const int BatchSize = 50;
        private const string StateCode = "statecode";

        private readonly IOrganizationService _service;
        private readonly bool _commit;
        private readonly bool _bypassPlugins;
        private readonly bool _includeInactive;
        private readonly Guid? _recordId;
        private readonly string _typeFieldOption;
        private readonly string _outputFolder;

        public WorkforcePlanningLinkJob(IOrganizationService service, string[] args, bool commit)
        {
            _service = service;
            _commit = commit;
            _bypassPlugins = args.Contains("--bypass-plugins");
            _includeInactive = args.Contains("--include-inactive");

            // A --record without a valid id must stop the job, not fall back to every record
            if (args.Contains("--record"))
                _recordId = Guid.Parse(GetOption(args, "--record") ?? string.Empty);

            _typeFieldOption = GetOption(args, "--type-field");
            _outputFolder = GetOption(args, "--out") ?? Path.Combine(Environment.CurrentDirectory, "workforce-planning-output");
        }

        public void Run()
        {
            EntityMetadata planMetadata = GetMetadata(WorkforcePlanning.EntityName);
            EntityMetadata resourceMetadata = GetMetadata(BookableResource.EntityName);
            CheckLookup(planMetadata, WorkforcePlanning.Project, null);
            CheckLookup(planMetadata, WorkforcePlanning.Position, null);
            CheckLookup(resourceMetadata, BookableResource.Project, null);
            CheckLookup(resourceMetadata, BookableResource.DesignationID, null);
            CheckLookup(resourceMetadata, BookableResource.WorkforcePlanning, WorkforcePlanning.EntityName);

            PicklistAttributeMetadata planType = FindPlanTypeField(planMetadata);
            Dictionary<int, string> planTypeLabels = GetLabels(planType);
            Dictionary<int, string> resourceTypeLabels = GetLabels(
                resourceMetadata.Attributes.OfType<PicklistAttributeMetadata>().First(a => a.LogicalName == BookableResource.Type));

            Console.WriteLine("Link Bookable Resources to Workforce Planning");
            Console.WriteLine("  Plan Type field : {0}", planType.LogicalName);
            Console.WriteLine("  Resources       : {0}", _recordId.HasValue ? _recordId.Value.ToString()
                : _includeInactive ? "active and inactive" : "active only");
            Console.WriteLine("  Plugins         : {0}", _bypassPlugins ? "bypassed (--bypass-plugins)" : "run as normal");
            Console.WriteLine();

            List<Entity> plans = GetActivePlans(planType.LogicalName);
            var plansByKey = new Dictionary<MatchKey, List<Entity>>();
            int incompletePlans = 0;
            foreach (Entity plan in plans)
            {
                MatchKey? key = GetKey(plan, WorkforcePlanning.Project, planType.LogicalName, WorkforcePlanning.Position, planTypeLabels);
                if (key == null)
                {
                    incompletePlans++;
                    Console.WriteLine("Not used, Project, Type or Position is empty: {0}", PlanName(plan));
                    continue;
                }
                if (!plansByKey.TryGetValue(key.Value, out List<Entity> sameKey))
                    plansByKey[key.Value] = sameKey = new List<Entity>();
                sameKey.Add(plan);
            }

            List<Entity> resources = GetResources();
            var rows = new List<Row>();
            var unmatched = new List<Row>();
            int incompleteResources = 0, alreadyCorrect = 0;
            foreach (Entity resource in resources)
            {
                MatchKey? key = GetKey(resource, BookableResource.Project, BookableResource.Type, BookableResource.DesignationID, resourceTypeLabels);
                if (key == null)
                {
                    incompleteResources++;
                    continue;
                }
                if (!plansByKey.TryGetValue(key.Value, out List<Entity> matches))
                {
                    unmatched.Add(new Row
                    {
                        ResourceId = resource.Id,
                        EmployeeId = resource.GetAttributeValue<string>(BookableResource.EmployeeID),
                        Name = resource.GetAttributeValue<string>(BookableResource.PrimaryName),
                        Project = RefName(resource.GetAttributeValue<EntityReference>(BookableResource.Project)),
                        Type = key.Value.Type,
                        Designation = RefName(resource.GetAttributeValue<EntityReference>(BookableResource.DesignationID)),
                        OldPlan = RefName(resource.GetAttributeValue<EntityReference>(BookableResource.WorkforcePlanning)),
                        Result = GetNoMatchReason(key.Value, plansByKey.Keys)
                    });
                    continue;
                }

                var current = resource.GetAttributeValue<EntityReference>(BookableResource.WorkforcePlanning);
                if (matches.Count == 1 && current?.Id == matches[0].Id)
                {
                    alreadyCorrect++;
                    continue;
                }

                rows.Add(new Row
                {
                    ResourceId = resource.Id,
                    EmployeeId = resource.GetAttributeValue<string>(BookableResource.EmployeeID),
                    Name = resource.GetAttributeValue<string>(BookableResource.PrimaryName),
                    Project = RefName(resource.GetAttributeValue<EntityReference>(BookableResource.Project)),
                    Type = key.Value.Type,
                    Designation = RefName(resource.GetAttributeValue<EntityReference>(BookableResource.DesignationID)),
                    OldPlan = RefName(current),
                    NewPlan = string.Join(" | ", matches.Select(PlanName)),
                    NewPlanId = matches.Count == 1 ? matches[0].Id : (Guid?)null,
                    Result = matches.Count == 1 ? null : "SKIPPED: several active plans match"
                });
            }

            List<Row> changes = rows.Where(r => r.NewPlanId.HasValue).ToList();

            Console.WriteLine("Active Workforce Planning records : {0}", plans.Count);
            Console.WriteLine("  Project, Type or Position empty : {0}", incompletePlans);
            Console.WriteLine("  Combinations with several plans : {0}", plansByKey.Values.Count(p => p.Count > 1));
            Console.WriteLine("Bookable Resources checked        : {0}", resources.Count);
            Console.WriteLine("  To update                       : {0}", changes.Count);
            Console.WriteLine("    of which replace another plan : {0}", changes.Count(c => !string.IsNullOrEmpty(c.OldPlan)));
            Console.WriteLine("  Already correct                 : {0}", alreadyCorrect);
            Console.WriteLine("  Several plans match, skipped    : {0}", rows.Count - changes.Count);
            Console.WriteLine("  No matching plan                : {0}", unmatched.Count);
            foreach (var reason in unmatched.GroupBy(u => u.Result).OrderByDescending(g => g.Count()))
                Console.WriteLine("    {0} : {1}", reason.Key, reason.Count());
            Console.WriteLine("  Project, Type or Designation empty : {0}", incompleteResources);
            Console.WriteLine();

            Directory.CreateDirectory(_outputFolder);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string previewFile = Path.Combine(_outputFolder, "workforce_planning_preview_" + stamp + ".csv");
            WriteCsv(previewFile, rows);
            Console.WriteLine("Preview saved to: {0}", previewFile);

            string unmatchedFile = Path.Combine(_outputFolder, "workforce_planning_no_match_" + stamp + ".csv");
            WriteCsv(unmatchedFile, unmatched);
            Console.WriteLine("Resources without a matching plan saved to: {0}", unmatchedFile);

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
            Console.Write("Type UPDATE to update {0} Bookable Resource(s), anything else to cancel: ", changes.Count);
            if (!string.Equals(Console.ReadLine()?.Trim(), "UPDATE", StringComparison.Ordinal))
            {
                Console.WriteLine("Cancelled. Nothing was changed.");
                return;
            }

            ApplyChanges(changes);

            string resultFile = Path.Combine(_outputFolder, "workforce_planning_result_" + stamp + ".csv");
            WriteCsv(resultFile, rows);
            int updated = changes.Count(c => c.Result == "Updated");
            Console.WriteLine("Done. Updated: {0}, failed: {1}", updated, changes.Count - updated);
            Console.WriteLine("Result saved to: {0}", resultFile);
        }

        private void ApplyChanges(List<Row> changes)
        {
            for (int start = 0; start < changes.Count; start += BatchSize)
            {
                List<Row> items = changes.Skip(start).Take(BatchSize).ToList();
                var request = new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = false },
                    Requests = new OrganizationRequestCollection()
                };

                foreach (Row row in items)
                {
                    var update = new UpdateRequest
                    {
                        Target = new Entity(BookableResource.EntityName, row.ResourceId)
                        {
                            [BookableResource.WorkforcePlanning] = new EntityReference(WorkforcePlanning.EntityName, row.NewPlanId.Value)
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
                    foreach (Row row in items.Where(c => c.Result == null))
                        row.Result = "Updated";
                }
                catch (Exception ex)
                {
                    // A timed-out batch may still finish on the server: run the job again to pick up whatever is left
                    foreach (Row row in items)
                        row.Result = "BATCH FAILED (re-run the job): " + ex.Message;
                }

                foreach (Row row in items.Where(c => c.Result != "Updated"))
                    Console.WriteLine("ERROR {0}: {1}", row.Name ?? row.ResourceId.ToString(), row.Result);
                Console.WriteLine("Processed {0}/{1}", start + items.Count, changes.Count);
            }
        }

        private List<Entity> GetActivePlans(string typeField)
        {
            var query = new QueryExpression(WorkforcePlanning.EntityName)
            {
                ColumnSet = new ColumnSet(WorkforcePlanning.PrimaryName, WorkforcePlanning.Project, WorkforcePlanning.Position, typeField)
            };
            query.Criteria.AddCondition(WorkforcePlanning.Status, ConditionOperator.Equal, (int)WorkforcePlanning.Status_OptionSet.Active);
            query.AddOrder(WorkforcePlanning.PrimaryKey, OrderType.Ascending);
            return RetrieveAll(query);
        }

        private List<Entity> GetResources()
        {
            var query = new QueryExpression(BookableResource.EntityName)
            {
                ColumnSet = new ColumnSet(BookableResource.PrimaryName, BookableResource.EmployeeID, BookableResource.Project,
                    BookableResource.Type, BookableResource.DesignationID, BookableResource.WorkforcePlanning)
            };
            if (!_includeInactive)
                query.Criteria.AddCondition(StateCode, ConditionOperator.Equal, 0);
            if (_recordId.HasValue)
                query.Criteria.AddCondition(BookableResource.PrimaryKey, ConditionOperator.Equal, _recordId.Value);
            query.AddOrder(BookableResource.PrimaryKey, OrderType.Ascending);
            return RetrieveAll(query);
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

        private EntityMetadata GetMetadata(string entityName)
        {
            return ((RetrieveEntityResponse)_service.Execute(new RetrieveEntityRequest
            {
                LogicalName = entityName,
                EntityFilters = EntityFilters.Attributes
            })).EntityMetadata;
        }

        private static void CheckLookup(EntityMetadata metadata, string field, string target)
        {
            var lookup = metadata.Attributes.OfType<LookupAttributeMetadata>().FirstOrDefault(a => a.LogicalName == field);
            if (lookup == null)
                throw new InvalidOperationException(string.Format("Lookup {0} was not found on {1}.", field, metadata.LogicalName));
            if (target != null && !lookup.Targets.Contains(target))
                throw new InvalidOperationException(string.Format("Lookup {0} on {1} does not point to {2}.", field, metadata.LogicalName, target));
        }

        /// <summary>The choice field given with --type-field, else the one choice field whose display name is "Type".</summary>
        private PicklistAttributeMetadata FindPlanTypeField(EntityMetadata metadata)
        {
            List<PicklistAttributeMetadata> choices = metadata.Attributes.OfType<PicklistAttributeMetadata>().ToList();
            List<PicklistAttributeMetadata> found = choices.Where(a => _typeFieldOption != null
                ? a.LogicalName == _typeFieldOption
                : string.Equals(a.DisplayName?.UserLocalizedLabel?.Label?.Trim(), "Type", StringComparison.OrdinalIgnoreCase)).ToList();

            if (found.Count == 1)
                return found[0];

            throw new InvalidOperationException(string.Format(
                "Could not tell which Workforce Planning field is the Type. Run again with --type-field <name>. Choice fields: {0}",
                string.Join(", ", choices.Select(a => a.LogicalName + " (" + a.DisplayName?.UserLocalizedLabel?.Label + ")"))));
        }

        private static Dictionary<int, string> GetLabels(PicklistAttributeMetadata field)
        {
            return field.OptionSet.Options
                .Where(o => o.Value.HasValue)
                .ToDictionary(o => o.Value.Value, o => o.Label?.UserLocalizedLabel?.Label?.Trim());
        }

        /// <summary>Null when one of the three values is empty.</summary>
        private static MatchKey? GetKey(Entity record, string projectField, string typeField, string positionField, Dictionary<int, string> typeLabels)
        {
            Guid? project = record.GetAttributeValue<EntityReference>(projectField)?.Id;
            Guid? position = record.GetAttributeValue<EntityReference>(positionField)?.Id;
            int? typeValue = record.GetAttributeValue<OptionSetValue>(typeField)?.Value;
            string type = null;
            if (typeValue.HasValue)
                typeLabels.TryGetValue(typeValue.Value, out type);

            if (project == null || position == null || string.IsNullOrEmpty(type))
                return null;
            return new MatchKey(project.Value, position.Value, type);
        }

        private static string GetNoMatchReason(MatchKey key, ICollection<MatchKey> planKeys)
        {
            bool SameType(MatchKey p) => string.Equals(p.Type, key.Type, StringComparison.OrdinalIgnoreCase);

            if (!planKeys.Any(SameType))
                return "No active plan has Type " + key.Type;
            if (!planKeys.Any(p => p.Project == key.Project))
                return "No active plan for the Project";
            if (planKeys.Any(p => p.Project == key.Project && p.Position == key.Position))
                return "Project and Position are planned, but for another Type";
            return "Position is not planned on the Project";
        }

        private static string PlanName(Entity plan)
        {
            return plan.GetAttributeValue<string>(WorkforcePlanning.PrimaryName) ?? plan.Id.ToString();
        }

        private static string RefName(EntityReference reference)
        {
            return reference == null ? null : reference.Name ?? reference.Id.ToString();
        }

        private static void WriteCsv(string path, IEnumerable<Row> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("BookableResourceId,EmployeeId,Name,Project,Type,Designation,OldWorkforcePlanning,NewWorkforcePlanning,NewWorkforcePlanningId,Result");
            foreach (Row r in rows)
            {
                sb.AppendLine(string.Join(",", r.ResourceId, Csv(r.EmployeeId), Csv(r.Name), Csv(r.Project), Csv(r.Type),
                    Csv(r.Designation), Csv(r.OldPlan), Csv(r.NewPlan), r.NewPlanId, Csv(r.Result)));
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

        private readonly struct MatchKey : IEquatable<MatchKey>
        {
            public MatchKey(Guid project, Guid position, string type)
            {
                Project = project;
                Position = position;
                Type = type;
            }

            public Guid Project { get; }
            public Guid Position { get; }
            public string Type { get; }

            public bool Equals(MatchKey other)
            {
                return Project == other.Project && Position == other.Position
                    && string.Equals(Type, other.Type, StringComparison.OrdinalIgnoreCase);
            }

            public override bool Equals(object obj) => obj is MatchKey other && Equals(other);

            public override int GetHashCode()
            {
                return HashCode.Combine(Project, Position, StringComparer.OrdinalIgnoreCase.GetHashCode(Type));
            }
        }

        private class Row
        {
            public Guid ResourceId { get; set; }
            public string EmployeeId { get; set; }
            public string Name { get; set; }
            public string Project { get; set; }
            public string Type { get; set; }
            public string Designation { get; set; }
            public string OldPlan { get; set; }
            public string NewPlan { get; set; }
            public Guid? NewPlanId { get; set; }
            public string Result { get; set; }
        }
    }
}
