using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace BCCGULF.BatchJobs.Jobs
{
    /// <summary>
    /// Puts back the field values a user overwrote on Leave Balance records, using Audit History.
    ///
    /// 1. Finds every bcc_leavebalance the user updated in the date window (from the audit table,
    ///    so records changed again later by someone else are still found).
    /// 2. For each field the user changed, takes the OLD value of the user's FIRST change in the
    ///    window: the value the record had before the user touched it.
    /// 3. Shows Before / Set by user / Current for every field, and writes it to a CSV.
    /// 4. Only with --commit, and after you type RESTORE, it updates the records. The current values
    ///    are saved to a backup CSV first.
    ///
    /// A field that changed again after the user's change (later audit entry, or the current value
    /// differs from what the user set) is a CONFLICT and is skipped unless --force is given.
    /// </summary>
    public class LeaveBalanceAuditRestoreJob
    {
        private const string EntityName = "bcc_leavebalance";
        private const string PrimaryName = "bcc_name";
        private const int AuditOperationUpdate = 2;
        private const string LeaveTypeField = "bcc_leavetypeid";
        private const string LeaveTypeEntity = "bcc_leavetype";

        // Default user from the saved view: Aditya Fernando
        private static readonly Guid DefaultUserId = new Guid("47054bd6-2454-f111-bec6-7ced8d57eff6");

        private readonly IOrganizationService _service;
        private readonly bool _commit;
        private readonly bool _force;
        private readonly bool _bypassPlugins;
        private readonly Guid _userId;
        private readonly DateTime _fromLocal;
        private readonly DateTime _toLocalExclusive;
        private readonly HashSet<string> _onlyFields;
        private readonly Guid? _onlyRecord;
        private readonly string _onlyName;
        private readonly Guid? _leaveTypeId;
        private EntityReference _leaveType;
        private readonly string _outputFolder;

        private Dictionary<string, AttributeMetadata> _attributes;

        public LeaveBalanceAuditRestoreJob(IOrganizationService service, string[] args, bool commit)
        {
            _service = service;
            _commit = commit;
            _force = args.Contains("--force");
            _bypassPlugins = args.Contains("--bypass-plugins");

            _userId = GetOption(args, "--user") != null ? Guid.Parse(GetOption(args, "--user")) : DefaultUserId;

            DateTime yesterday = DateTime.Today.AddDays(-1);
            _fromLocal = GetOption(args, "--from") != null ? ParseDate(GetOption(args, "--from")) : yesterday;
            DateTime toLocal = GetOption(args, "--to") != null ? ParseDate(GetOption(args, "--to")) : _fromLocal;
            _toLocalExclusive = toLocal.AddDays(1);

            string fields = GetOption(args, "--fields");
            _onlyFields = string.IsNullOrWhiteSpace(fields)
                ? null
                : new HashSet<string>(fields.Split(',').Select(f => f.Trim().ToLowerInvariant()).Where(f => f.Length > 0));

            _onlyRecord = GetOption(args, "--record") != null ? Guid.Parse(GetOption(args, "--record")) : (Guid?)null;

            _onlyName = GetOption(args, "--name");
            _leaveTypeId = GetOption(args, "--leave-type") != null ? Guid.Parse(GetOption(args, "--leave-type")) : (Guid?)null;

            _outputFolder = GetOption(args, "--out") ?? Path.Combine(Environment.CurrentDirectory, "restore-output");
        }

        public void Run()
        {
            DateTime fromUtc = _fromLocal.ToUniversalTime();
            DateTime toUtc = _toLocalExclusive.ToUniversalTime();

            Console.WriteLine("Restore Leave Balance values from Audit History");
            Console.WriteLine("  User      : {0}", _userId);
            Console.WriteLine("  Window    : {0:yyyy-MM-dd HH:mm} to {1:yyyy-MM-dd HH:mm} local ({2:u} to {3:u} UTC)", _fromLocal, _toLocalExclusive, fromUtc, toUtc);
            Console.WriteLine("  Fields    : {0}", _onlyFields == null ? "every field the user changed" : string.Join(", ", _onlyFields));
            Console.WriteLine("  Conflicts : {0}", _force ? "RESTORED (--force)" : "skipped");

            _attributes = LoadAttributeMetadata();

            if (_leaveTypeId.HasValue)
            {
                _leaveType = LoadLeaveType(_leaveTypeId.Value);
                Console.WriteLine("  Leave Type: set to {0} [{1}] on every record", _leaveType.Name, _leaveType.Id);
            }
            Console.WriteLine();

            List<Guid> recordIds = _onlyRecord.HasValue
                ? new List<Guid> { _onlyRecord.Value }
                : _onlyName != null
                    ? GetRecordsByName(_onlyName)
                    : GetRecordsUpdatedByUser(fromUtc, toUtc);

            Console.WriteLine("Records updated by the user in the window: {0}", recordIds.Count);
            Console.WriteLine();

            var rows = new List<RestoreRow>();
            int index = 0;
            foreach (Guid id in recordIds)
            {
                index++;
                Console.Write("\rReading audit history {0}/{1}...", index, recordIds.Count);
                rows.AddRange(BuildRows(id, fromUtc, toUtc));
            }
            Console.WriteLine();
            Console.WriteLine();

            PrintPreview(rows);

            Directory.CreateDirectory(_outputFolder);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string previewFile = Path.Combine(_outputFolder, "preview_" + stamp + ".csv");
            WriteCsv(previewFile, rows);
            Console.WriteLine("Preview saved to: {0}", previewFile);
            Console.WriteLine();

            var toRestore = rows.Where(r => r.Action == RestoreAction.Restore || r.Action == RestoreAction.Set
                || (_force && r.Action == RestoreAction.Conflict)).ToList();
            var recordsToUpdate = toRestore.GroupBy(r => r.RecordId).ToList();

            Console.WriteLine("Fields to restore: {0} on {1} record(s)", toRestore.Count, recordsToUpdate.Count);

            if (!_commit)
            {
                Console.WriteLine("DRY RUN: nothing was changed. Run again with --commit to apply.");
                return;
            }

            if (recordsToUpdate.Count == 0)
            {
                Console.WriteLine("Nothing to restore.");
                return;
            }

            Console.WriteLine();
            Console.Write("Type RESTORE to update {0} record(s), anything else to cancel: ", recordsToUpdate.Count);
            string answer = Console.ReadLine();
            if (!string.Equals(answer?.Trim(), "RESTORE", StringComparison.Ordinal))
            {
                Console.WriteLine("Cancelled. Nothing was changed.");
                return;
            }

            string backupFile = Path.Combine(_outputFolder, "backup_before_restore_" + stamp + ".csv");
            WriteCsv(backupFile, toRestore);
            Console.WriteLine("Current values backed up to: {0}", backupFile);

            int updated = 0, failed = 0;
            foreach (var group in recordsToUpdate)
            {
                var entity = new Entity(EntityName, group.Key);
                foreach (var row in group)
                    entity[row.Field] = row.BeforeValue;

                try
                {
                    var request = new UpdateRequest { Target = entity };
                    if (_bypassPlugins)
                        request.Parameters["BypassBusinessLogicExecution"] = "CustomSync,CustomAsync";

                    _service.Execute(request);
                    foreach (var row in group) row.Result = "Restored";
                    updated++;
                    Console.WriteLine("  Restored {0} ({1} field(s))", group.First().RecordName, group.Count());
                }
                catch (Exception ex)
                {
                    foreach (var row in group) row.Result = "FAILED: " + ex.Message;
                    failed++;
                    Console.WriteLine("  FAILED {0}: {1}", group.First().RecordName, ex.Message);
                }
            }

            string resultFile = Path.Combine(_outputFolder, "result_" + stamp + ".csv");
            WriteCsv(resultFile, toRestore);

            Console.WriteLine();
            Console.WriteLine("Done. Records updated: {0}, failed: {1}", updated, failed);
            Console.WriteLine("Result saved to: {0}", resultFile);
        }

        // ---------------------------------------------------------------- audit lookups

        private List<Guid> GetRecordsUpdatedByUser(DateTime fromUtc, DateTime toUtc)
        {
            var query = new QueryExpression("audit")
            {
                ColumnSet = new ColumnSet("objectid"),
                PageInfo = new PagingInfo { PageNumber = 1, Count = 5000 }
            };
            query.Criteria.AddCondition("objecttypecode", ConditionOperator.Equal, EntityName);
            query.Criteria.AddCondition("userid", ConditionOperator.Equal, _userId);
            query.Criteria.AddCondition("operation", ConditionOperator.Equal, AuditOperationUpdate);
            query.Criteria.AddCondition("createdon", ConditionOperator.GreaterEqual, fromUtc);
            query.Criteria.AddCondition("createdon", ConditionOperator.LessThan, toUtc);

            var ids = new HashSet<Guid>();
            while (true)
            {
                EntityCollection page = _service.RetrieveMultiple(query);
                foreach (Entity audit in page.Entities)
                {
                    var objectId = audit.GetAttributeValue<EntityReference>("objectid");
                    if (objectId != null) ids.Add(objectId.Id);
                }

                if (!page.MoreRecords) break;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }

            return ids.ToList();
        }

        private List<Guid> GetRecordsByName(string name)
        {
            var query = new QueryExpression(EntityName) { ColumnSet = new ColumnSet(false) };
            query.Criteria.AddCondition(PrimaryName, ConditionOperator.Equal, name);
            return _service.RetrieveMultiple(query).Entities.Select(e => e.Id).ToList();
        }

        private List<AttributeAuditDetail> GetChangeHistory(Guid recordId)
        {
            var details = new List<AttributeAuditDetail>();
            var paging = new PagingInfo { PageNumber = 1, Count = 5000 };

            while (true)
            {
                var response = (RetrieveRecordChangeHistoryResponse)_service.Execute(new RetrieveRecordChangeHistoryRequest
                {
                    Target = new EntityReference(EntityName, recordId),
                    PagingInfo = paging
                });

                AuditDetailCollection collection = response.AuditDetailCollection;
                details.AddRange(collection.AuditDetails.OfType<AttributeAuditDetail>());

                if (!collection.MoreRecords) break;
                paging.PageNumber++;
                paging.PagingCookie = collection.PagingCookie;
            }

            return details;
        }

        private IEnumerable<RestoreRow> BuildRows(Guid recordId, DateTime fromUtc, DateTime toUtc)
        {
            var history = GetChangeHistory(recordId)
                .Where(d => d.AuditRecord != null)
                .OrderBy(d => d.AuditRecord.GetAttributeValue<DateTime>("createdon"))
                .ToList();

            var userChanges = history.Where(d =>
            {
                DateTime createdOn = d.AuditRecord.GetAttributeValue<DateTime>("createdon");
                var user = d.AuditRecord.GetAttributeValue<EntityReference>("userid");
                var operation = d.AuditRecord.GetAttributeValue<OptionSetValue>("operation");
                return user != null && user.Id == _userId
                    && operation != null && operation.Value == AuditOperationUpdate
                    && createdOn >= fromUtc && createdOn < toUtc;
            }).ToList();

            if (userChanges.Count == 0)
                yield break;

            // field -> (value before the user's first change, value after the user's last change, time of last change)
            var before = new Dictionary<string, object>();
            var setByUser = new Dictionary<string, object>();
            var lastChangeAt = new Dictionary<string, DateTime>();

            foreach (var change in userChanges)
            {
                DateTime createdOn = change.AuditRecord.GetAttributeValue<DateTime>("createdon");
                foreach (string field in ChangedFields(change))
                {
                    if (!before.ContainsKey(field))
                        before[field] = GetValue(change.OldValue, field);

                    setByUser[field] = GetValue(change.NewValue, field);
                    lastChangeAt[field] = createdOn;
                }
            }

            // With --leave-type the Leave Type is set to that value instead of being restored from audit
            var fields = before.Keys.Where(IsRestorable).Where(f => _leaveType == null || f != LeaveTypeField).ToList();
            if (fields.Count == 0 && _leaveType == null)
                yield break;

            var columns = fields.Concat(new[] { PrimaryName, LeaveTypeField }).Distinct().ToArray();
            Entity current = _service.Retrieve(EntityName, recordId, new ColumnSet(columns));
            string recordName = current.GetAttributeValue<string>(PrimaryName) ?? recordId.ToString();

            foreach (string field in fields)
            {
                object currentValue = current.Contains(field) ? current[field] : null;

                // anyone (including the same user) changed this field after the user's last change in the window
                bool changedLater = history.Any(d =>
                    d.AuditRecord.GetAttributeValue<DateTime>("createdon") > lastChangeAt[field]
                    && ChangedFields(d).Contains(field));

                var row = new RestoreRow
                {
                    RecordId = recordId,
                    RecordName = recordName,
                    Field = field,
                    FieldLabel = GetLabel(field),
                    BeforeValue = before[field],
                    SetByUserValue = setByUser[field],
                    CurrentValue = currentValue,
                    ChangedAt = lastChangeAt[field].ToLocalTime()
                };

                if (ValuesEqual(currentValue, before[field]))
                    row.Action = RestoreAction.AlreadyOk;
                else if (changedLater || !ValuesEqual(currentValue, setByUser[field]))
                    row.Action = RestoreAction.Conflict;
                else
                    row.Action = RestoreAction.Restore;

                yield return row;
            }

            if (_leaveType != null)
            {
                var currentLeaveType = current.GetAttributeValue<EntityReference>(LeaveTypeField);
                yield return new RestoreRow
                {
                    RecordId = recordId,
                    RecordName = recordName,
                    Field = LeaveTypeField,
                    FieldLabel = GetLabel(LeaveTypeField),
                    BeforeValue = _leaveType,
                    SetByUserValue = setByUser.ContainsKey(LeaveTypeField) ? setByUser[LeaveTypeField] : "(not changed)",
                    CurrentValue = currentLeaveType,
                    ChangedAt = lastChangeAt.Count > 0 ? lastChangeAt.Values.Max().ToLocalTime() : DateTime.Now,
                    Action = ValuesEqual(currentLeaveType, _leaveType) ? RestoreAction.AlreadyOk : RestoreAction.Set
                };
            }
        }

        private EntityReference LoadLeaveType(Guid id)
        {
            Entity leaveType = _service.Retrieve(LeaveTypeEntity, id, new ColumnSet(true));
            string name = leaveType.GetAttributeValue<string>("bcc_name") ?? id.ToString();
            return new EntityReference(LeaveTypeEntity, id) { Name = name };
        }

        private static IEnumerable<string> ChangedFields(AttributeAuditDetail detail)
        {
            var fields = new HashSet<string>();
            if (detail.OldValue != null) fields.UnionWith(detail.OldValue.Attributes.Keys);
            if (detail.NewValue != null) fields.UnionWith(detail.NewValue.Attributes.Keys);
            return fields;
        }

        private static object GetValue(Entity image, string field)
        {
            return image != null && image.Contains(field) ? image[field] : null;
        }

        private bool IsRestorable(string field)
        {
            if (_onlyFields != null && !_onlyFields.Contains(field))
                return false;

            if (!_attributes.TryGetValue(field, out AttributeMetadata metadata))
                return false;

            return metadata.IsValidForUpdate == true && metadata.AttributeOf == null;
        }

        private Dictionary<string, AttributeMetadata> LoadAttributeMetadata()
        {
            var response = (RetrieveEntityResponse)_service.Execute(new RetrieveEntityRequest
            {
                LogicalName = EntityName,
                EntityFilters = EntityFilters.Attributes
            });

            return response.EntityMetadata.Attributes.ToDictionary(a => a.LogicalName, StringComparer.OrdinalIgnoreCase);
        }

        private string GetLabel(string field)
        {
            return _attributes.TryGetValue(field, out AttributeMetadata metadata)
                ? metadata.DisplayName?.UserLocalizedLabel?.Label ?? field
                : field;
        }

        // ---------------------------------------------------------------- output

        private void PrintPreview(List<RestoreRow> rows)
        {
            if (rows.Count == 0)
            {
                Console.WriteLine("No field changes by this user were found in Audit History for the window.");
                Console.WriteLine("Check that auditing is on for Leave Balance and that the dates/user are right.");
                Console.WriteLine();
                return;
            }

            const string format = "  {0,-28} {1,-18} {2,-18} {3,-18} {4}";
            foreach (var record in rows.GroupBy(r => r.RecordId))
            {
                Console.WriteLine("{0}  [{1}]", record.First().RecordName, record.Key);
                Console.WriteLine(format, "Field", "Before (restore)", "Set by user", "Current", "Action");
                foreach (var row in record.OrderBy(r => r.FieldLabel))
                {
                    Console.ForegroundColor = row.Action == RestoreAction.Restore || row.Action == RestoreAction.Set ? ConsoleColor.Green
                        : row.Action == RestoreAction.Conflict ? ConsoleColor.Yellow
                        : ConsoleColor.Gray;
                    Console.WriteLine(format,
                        Truncate(row.FieldLabel, 28),
                        Truncate(Format(row.BeforeValue), 18),
                        Truncate(Format(row.SetByUserValue), 18),
                        Truncate(Format(row.CurrentValue), 18),
                        ActionText(row.Action));
                    Console.ResetColor();
                }
                Console.WriteLine();
            }

            Console.WriteLine("Summary: {0} to restore/set, {1} conflict(s), {2} already at the old value",
                rows.Count(r => r.Action == RestoreAction.Restore || r.Action == RestoreAction.Set),
                rows.Count(r => r.Action == RestoreAction.Conflict),
                rows.Count(r => r.Action == RestoreAction.AlreadyOk));
            Console.WriteLine();
        }

        private static void WriteCsv(string path, IEnumerable<RestoreRow> rows)
        {
            var sb = new StringBuilder();
            sb.AppendLine("RecordId,RecordName,Field,FieldLabel,ChangedAt,BeforeValue_ToRestore,SetByUser,CurrentValue,Action,Result");
            foreach (var r in rows)
            {
                sb.AppendLine(string.Join(",", new[]
                {
                    r.RecordId.ToString(), Csv(r.RecordName), r.Field, Csv(r.FieldLabel),
                    r.ChangedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                    Csv(Format(r.BeforeValue)), Csv(Format(r.SetByUserValue)), Csv(Format(r.CurrentValue)),
                    ActionText(r.Action), Csv(r.Result)
                }));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        private static string ActionText(RestoreAction action)
        {
            switch (action)
            {
                case RestoreAction.Restore: return "RESTORE";
                case RestoreAction.Set: return "SET (--leave-type)";
                case RestoreAction.Conflict: return "CONFLICT (changed again later)";
                default: return "already old value";
            }
        }

        private static string Format(object value)
        {
            switch (value)
            {
                case null: return "(empty)";
                case EntityReference er: return er.Name ?? er.Id.ToString();
                case OptionSetValue os: return os.Value.ToString(CultureInfo.InvariantCulture);
                case Money m: return m.Value.ToString(CultureInfo.InvariantCulture);
                case decimal d: return d.ToString("0.##", CultureInfo.InvariantCulture);
                case double db: return db.ToString(CultureInfo.InvariantCulture);
                case DateTime dt: return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                default: return Convert.ToString(value, CultureInfo.InvariantCulture);
            }
        }

        private static bool ValuesEqual(object a, object b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a is EntityReference ra && b is EntityReference rb) return ra.Id == rb.Id;
            if (a is OptionSetValue oa && b is OptionSetValue ob) return oa.Value == ob.Value;
            if (a is Money ma && b is Money mb) return ma.Value == mb.Value;
            if (IsNumber(a) && IsNumber(b)) return Convert.ToDecimal(a) == Convert.ToDecimal(b);
            return a.Equals(b);
        }

        private static bool IsNumber(object o) => o is decimal || o is double || o is int || o is long || o is float;

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        private static string Truncate(string value, int length) =>
            value.Length <= length ? value : value.Substring(0, length - 1) + "…";

        private static DateTime ParseDate(string value) =>
            DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);

        private static string GetOption(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private enum RestoreAction { Restore, Set, Conflict, AlreadyOk }

        private class RestoreRow
        {
            public Guid RecordId { get; set; }
            public string RecordName { get; set; }
            public string Field { get; set; }
            public string FieldLabel { get; set; }
            public DateTime ChangedAt { get; set; }
            public object BeforeValue { get; set; }
            public object SetByUserValue { get; set; }
            public object CurrentValue { get; set; }
            public RestoreAction Action { get; set; }
            public string Result { get; set; }
        }
    }
}
