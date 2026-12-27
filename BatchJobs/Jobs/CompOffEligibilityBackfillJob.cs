using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;

namespace BCCGULF.BatchJobs.Jobs
{
    /// <summary>
    /// Sets Comp Off Eligibility (bcc_compoffeligibility) on existing Attendance records, using the same
    /// rule as the OnCreateAttendanceSetLeaveRequest plugin:
    ///   Yes when the date is a Saturday, Sunday or an active Holiday (bcc_holidays, start to end date
    ///   inclusive, single day when there is no end date) and both In Time and Out Time have data.
    ///
    /// Records: active Attendance with In Time and Out Time, Date on or after --from (default 2026-11-01).
    /// Only records whose value changes are updated, so the job can be re-run safely.
    /// </summary>
    public class CompOffEligibilityBackfillJob
    {
        private const string HolidayEntityName = "bcc_holidays";
        private const string HolidayStartDate = "bcc_holidaydate";
        private const string HolidayEndDate = "bcc_holidayenddate";
        // Attendance updates run the other Attendance plugins, so keep each request well under the timeout
        private readonly int _batchSize;

        private readonly IOrganizationService _service;
        private readonly bool _commit;
        private readonly bool _bypassPlugins;
        private readonly DateTime _fromDate;
        private readonly string _outputFolder;

        public CompOffEligibilityBackfillJob(IOrganizationService service, string[] args, bool commit)
        {
            _service = service;
            _commit = commit;
            _bypassPlugins = args.Contains("--bypass-plugins");

            string from = GetOption(args, "--from");
            _fromDate = from != null
                ? DateTime.ParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : new DateTime(2026, 11, 1);

            _outputFolder = GetOption(args, "--out") ?? Path.Combine(Environment.CurrentDirectory, "compoff-output");
            _batchSize = GetOption(args, "--batch-size") != null ? int.Parse(GetOption(args, "--batch-size")) : 50;
        }

        public void Run()
        {
            Console.WriteLine("Comp Off Eligibility backfill");
            Console.WriteLine("  Attendance from : {0:yyyy-MM-dd}", _fromDate);
            Console.WriteLine("  Plugins         : {0}", _bypassPlugins ? "bypassed (--bypass-plugins)" : "run as normal");
            Console.WriteLine();

            HashSet<DateTime> holidays = LoadHolidayDates();
            Console.WriteLine("Holiday days loaded: {0}", holidays.Count);

            List<Entity> records = GetAttendance();
            Console.WriteLine("Attendance records (FetchXML): {0}", records.Count);
            Console.WriteLine();

            var changes = new List<Change>();
            int alreadyYes = 0, alreadyNo = 0;

            foreach (Entity record in records)
            {
                DateTime? date = record.Contains(Attendence.Date) ? record.GetAttributeValue<DateTime>(Attendence.Date).Date : (DateTime?)null;
                if (date == null) continue;

                bool hasTimes = !string.IsNullOrWhiteSpace(record.GetAttributeValue<string>(Attendence.InTime))
                             && !string.IsNullOrWhiteSpace(record.GetAttributeValue<string>(Attendence.OutTime));
                bool isWeekend = date.Value.DayOfWeek == DayOfWeek.Saturday || date.Value.DayOfWeek == DayOfWeek.Sunday;
                bool isHoliday = holidays.Contains(date.Value);
                bool eligible = hasTimes && (isWeekend || isHoliday);
                bool current = record.GetAttributeValue<bool>(Attendence.CompOffEligibility);

                if (current == eligible)
                {
                    if (eligible) alreadyYes++; else alreadyNo++;
                    continue;
                }

                changes.Add(new Change
                {
                    Id = record.Id,
                    Name = record.GetAttributeValue<string>(Attendence.PrimaryName),
                    Date = date.Value,
                    Reason = !eligible ? "working day" : isWeekend ? date.Value.DayOfWeek.ToString() : "Holiday",
                    NewValue = eligible
                });
            }

            Console.WriteLine("Set to Yes      : {0}", changes.Count(c => c.NewValue));
            Console.WriteLine("  Saturday      : {0}", changes.Count(c => c.NewValue && c.Reason == "Saturday"));
            Console.WriteLine("  Sunday        : {0}", changes.Count(c => c.NewValue && c.Reason == "Sunday"));
            Console.WriteLine("  Holiday       : {0}", changes.Count(c => c.NewValue && c.Reason == "Holiday"));
            Console.WriteLine("Set back to No  : {0}", changes.Count(c => !c.NewValue));
            Console.WriteLine("Already Yes     : {0}", alreadyYes);
            Console.WriteLine("Already No      : {0}", alreadyNo);
            Console.WriteLine();

            Directory.CreateDirectory(_outputFolder);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string previewFile = Path.Combine(_outputFolder, "compoff_preview_" + stamp + ".csv");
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
            Console.Write("Type UPDATE to update {0} Attendance record(s), anything else to cancel: ", changes.Count);
            if (!string.Equals(Console.ReadLine()?.Trim(), "UPDATE", StringComparison.Ordinal))
            {
                Console.WriteLine("Cancelled. Nothing was changed.");
                return;
            }

            int updated = 0, failed = 0;
            foreach (var batch in changes.Select((c, i) => new { c, i }).GroupBy(x => x.i / _batchSize, x => x.c))
            {
                var request = new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = false },
                    Requests = new OrganizationRequestCollection()
                };

                var items = batch.ToList();
                foreach (var change in items)
                {
                    var update = new UpdateRequest
                    {
                        Target = new Entity(Attendence.EntityName, change.Id) { [Attendence.CompOffEligibility] = change.NewValue }
                    };
                    if (_bypassPlugins)
                        update.Parameters["BypassBusinessLogicExecution"] = "CustomSync,CustomAsync";
                    request.Requests.Add(update);
                }

                ExecuteMultipleResponse response;
                try
                {
                    response = (ExecuteMultipleResponse)_service.Execute(request);
                }
                catch (Exception ex)
                {
                    // A timed-out batch may still finish on the server: run the job again to pick up whatever is left
                    foreach (var change in items) change.Result = "BATCH FAILED (re-run the job): " + ex.Message;
                    failed += items.Count;
                    Console.WriteLine();
                    Console.WriteLine("  Batch of {0} failed: {1}", items.Count, ex.Message);
                    continue;
                }

                foreach (var fault in response.Responses.Where(r => r.Fault != null))
                {
                    items[fault.RequestIndex].Result = "FAILED: " + fault.Fault.Message;
                    failed++;
                }
                foreach (var change in items.Where(c => c.Result == null))
                {
                    change.Result = "Updated";
                    updated++;
                }

                Console.Write("\rUpdated {0}/{1} (failed {2})...", updated, changes.Count, failed);
            }
            Console.WriteLine();

            string resultFile = Path.Combine(_outputFolder, "compoff_result_" + stamp + ".csv");
            WriteCsv(resultFile, changes);
            Console.WriteLine("Done. Updated: {0}, failed: {1}", updated, failed);
            Console.WriteLine("Result saved to: {0}", resultFile);
        }

        private List<Entity> GetAttendance()
        {
            // The FetchXML provided, plus bcc_compoffeligibility and an order for stable paging
            string fetchTemplate =
                "<fetch distinct='true' page='{0}' count='5000' {1}>" +
                "  <entity name='new_biometric'>" +
                "    <attribute name='new_name' />" +
                "    <attribute name='statecode' />" +
                "    <attribute name='createdon' />" +
                "    <attribute name='new_date' />" +
                "    <attribute name='bcc_intime' />" +
                "    <attribute name='bcc_outtime' />" +
                "    <attribute name='bcc_totalworkinghours' />" +
                "    <attribute name='bcc_overtime' />" +
                "    <attribute name='new_biometricid' />" +
                "    <attribute name='bcc_isprocessed' />" +
                "    <attribute name='bcc_earlycheckout' />" +
                "    <attribute name='bcc_latecheckin' />" +
                "    <attribute name='bcc_compoffeligibility' />" +
                "    <order attribute='new_biometricid' />" +
                "    <filter type='and'>" +
                "      <condition attribute='statecode' operator='eq' value='0' />" +
                "      <condition attribute='new_date' operator='on-or-after' value='" + _fromDate.ToString("yyyy-MM-dd") + "' />" +
                "      <condition attribute='bcc_intime' operator='not-null' />" +
                "      <condition attribute='bcc_outtime' operator='not-null' />" +
                "    </filter>" +
                "  </entity>" +
                "</fetch>";

            var records = new List<Entity>();
            int page = 1;
            string cookie = null;

            while (true)
            {
                string cookieAttribute = cookie == null ? "" : "paging-cookie='" + SecurityElement.Escape(cookie) + "'";
                EntityCollection result = _service.RetrieveMultiple(new FetchExpression(string.Format(fetchTemplate, page, cookieAttribute)));
                records.AddRange(result.Entities);

                if (!result.MoreRecords) break;
                page++;
                cookie = result.PagingCookie;
            }

            return records;
        }

        private HashSet<DateTime> LoadHolidayDates()
        {
            var query = new QueryExpression(HolidayEntityName)
            {
                ColumnSet = new ColumnSet(HolidayStartDate, HolidayEndDate)
            };
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);

            var dates = new HashSet<DateTime>();
            foreach (Entity holiday in _service.RetrieveMultiple(query).Entities)
            {
                if (!holiday.Contains(HolidayStartDate)) continue;

                DateTime start = holiday.GetAttributeValue<DateTime>(HolidayStartDate).Date;
                DateTime end = holiday.Contains(HolidayEndDate) ? holiday.GetAttributeValue<DateTime>(HolidayEndDate).Date : start;

                for (DateTime d = start; d <= end; d = d.AddDays(1))
                    dates.Add(d);
            }
            return dates;
        }

        private static void WriteCsv(string path, IEnumerable<Change> changes)
        {
            var sb = new StringBuilder();
            sb.AppendLine("AttendanceId,Name,Date,Day,Reason,NewCompOffEligibility,Result");
            foreach (var c in changes.OrderBy(c => c.Date))
            {
                sb.AppendLine(string.Join(",", c.Id, Csv(c.Name), c.Date.ToString("yyyy-MM-dd"), c.Date.DayOfWeek,
                    c.Reason, c.NewValue ? "Yes" : "No", Csv(c.Result)));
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

        private class Change
        {
            public Guid Id { get; set; }
            public string Name { get; set; }
            public DateTime Date { get; set; }
            public string Reason { get; set; }
            public bool NewValue { get; set; }
            public string Result { get; set; }
        }
    }
}
