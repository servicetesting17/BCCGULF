using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace BCCGULF.CustomAPI
{
    /// <summary>
    /// Custom API handler for bcc_ProcessBiometricAttendance (unbound action).
    /// Called by the Biometric Power Automate flow once per row of the Matrix attendance-daily API.
    /// Input Parameters : attendanceRecord (Edm.String — one row of the API response as JSON:
    ///                    userid, username, punch1_time, outpunch_time, worktime_hhmm, overtime, mid1, mid2, workingshift)
    ///                    attendanceDate   (Edm.String — the date the row was requested for, yyyy-MM-dd)
    /// Output Parameters: result (Edm.String — Created / Updated / Skipped), message (Edm.String), attendanceId (Edm.String)
    ///
    /// attendanceDate is the attendance day (and the day of the time entry created from it), except when the
    /// punches, checked against the employee's CRM shift, belong to a shift that started the previous day
    /// (In PM / Out AM, or only the morning part of an overnight shift) — see BelongsToPreviousDay — or when only an
    /// Out (AM) came and the previous day's attendance is missing or has no Out yet.
    /// A row without punches is skipped only while the employee's shift hasn't started yet, so night shifts are not
    /// created as empty (absent) records in the morning. Without a shift on the Bookable Resource the record is
    /// always created.
    /// An existing active record for the employee and day is updated; an approved (inactive) one is left as is.
    /// </summary>
    public class ProcessBiometricAttendance : IPlugin
    {
        private const string ResultCreated = "Created";
        private const string ResultUpdated = "Updated";
        private const string ResultSkipped = "Skipped";

        private static readonly TimeSpan Noon = TimeSpan.FromHours(12);

        private static readonly string[] DateFormats = { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "ddMMyyyy", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ" };

        public void Execute(IServiceProvider serviceProvider)
        {
            var context        = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var factory        = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service        = factory.CreateOrganizationService(context.UserId);
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            tracingService.Trace("ProcessBiometricAttendance plugin started.");

            try
            {
                string recordJson = GetRequiredString(context, "attendanceRecord");
                string dateText   = GetRequiredString(context, "attendanceDate");

                tracingService.Trace("attendanceDate: {0} | attendanceRecord: {1}", dateText, recordJson);

                if (!DateTime.TryParseExact(dateText.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime attendanceDate))
                    throw new InvalidPluginExecutionException(string.Format("attendanceDate '{0}' is not a valid date (expected yyyy-MM-dd).", dateText));
                attendanceDate = DateTime.SpecifyKind(attendanceDate.Date, DateTimeKind.Unspecified);

                var row = ParseRow(recordJson);

                string userId = GetValue(row, "userid");
                if (string.IsNullOrWhiteSpace(userId))
                    throw new InvalidPluginExecutionException("attendanceRecord has no userid.");

                // ── Step 1: Bookable Resource by biometric User ID ──
                var resource = GetBookableResource(service, userId.Trim());
                if (resource == null)
                {
                    SetOutput(context, tracingService, ResultSkipped, string.Format("No Bookable Resource found for User ID '{0}'.", userId), null);
                    return;
                }
                var resourceRef = resource.ToEntityReference();
                tracingService.Trace("BookableResource: {0} ({1})", resource.GetAttributeValue<string>(BookableResource.PrimaryName), resource.Id);

                // ── Step 2: Punches ──
                string inTime  = GetValue(row, "punch1_time");
                string outTime = GetValue(row, "outpunch_time");
                TimeSpan? inTimeOfDay  = ParseTimeOfDay(inTime);
                TimeSpan? outTimeOfDay = ParseTimeOfDay(outTime);
                bool hasPunch = inTimeOfDay.HasValue || outTimeOfDay.HasValue;

                // ── Step 3: Punches checked against the employee's CRM shift decide the attendance day ──
                var gulfTz = TimeZoneInfo.FindSystemTimeZoneById("Arabian Standard Time");
                var shift  = GetShift(service, resource, gulfTz, tracingService);

                string dateReason;
                if (BelongsToPreviousDay(inTimeOfDay, outTimeOfDay, shift, out dateReason))
                {
                    attendanceDate = attendanceDate.AddDays(-1);
                }
                else if (!inTimeOfDay.HasValue && outTimeOfDay.HasValue && outTimeOfDay.Value < Noon)
                {
                    // Only Out (AM) came: it ends the previous day's shift, unless the previous day's attendance
                    // already has its own Out
                    var previous = GetExistingAttendance(service, resourceRef, attendanceDate.AddDays(-1));
                    string previousOut = previous != null ? previous.GetAttributeValue<string>(Attendence.OutTime) : null;

                    if (previous == null)
                    {
                        attendanceDate = attendanceDate.AddDays(-1);
                        dateReason = "Only Out AM and no attendance on the previous day — previous day.";
                    }
                    else if (string.IsNullOrWhiteSpace(previousOut))
                    {
                        attendanceDate = attendanceDate.AddDays(-1);
                        dateReason = string.Format("Only Out AM, and the previous day's attendance (In {0}) has no Out — previous day.",
                            previous.GetAttributeValue<string>(Attendence.InTime) ?? "none");
                    }
                    else
                    {
                        dateReason = string.Format("Only Out AM, but the previous day's attendance already has Out {0} — same day.", previousOut);
                    }
                }
                tracingService.Trace("Attendance date {0:yyyy-MM-dd}: {1}", attendanceDate, dateReason);

                // A row without punches is skipped only while the employee's shift hasn't started yet;
                // without a shift the record is always created
                if (!hasPunch && shift != null)
                {
                    DateTime nowLocal        = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, gulfTz);
                    DateTime shiftStartLocal = attendanceDate.Add(shift.Start);

                    if (nowLocal < shiftStartLocal)
                    {
                        SetOutput(context, tracingService, ResultSkipped,
                            string.Format("No punches yet and the shift for {0:yyyy-MM-dd} starts at {1:HH:mm}.", attendanceDate, shiftStartLocal), null);
                        return;
                    }
                }

                // ── Step 4: Existing attendance for the employee and day ──
                var existing = GetExistingAttendance(service, resourceRef, attendanceDate);
                if (existing != null && existing.GetAttributeValue<OptionSetValue>(Attendence.Status)?.Value == (int)Attendence.Status_OptionSet.Inactive)
                {
                    SetOutput(context, tracingService, ResultSkipped,
                        string.Format("Attendance for {0:yyyy-MM-dd} is already approved.", attendanceDate), existing.Id);
                    return;
                }

                // ── Step 5: Build the attendance values ──
                var attendance = existing != null
                    ? new Entity(Attendence.EntityName, existing.Id)
                    : new Entity(Attendence.EntityName);

                string mid1 = GetValue(row, "mid1");
                string mid2 = GetValue(row, "mid2");

                // On update an empty API value never clears what an earlier run already captured
                bool isUpdate = existing != null;
                SetValue(attendance, Attendence.PrimaryName,  GetValue(row, "username"), isUpdate);
                SetValue(attendance, Attendence.InTime,       inTime, isUpdate);
                SetValue(attendance, Attendence.OutTime,      outTime, isUpdate);
                SetValue(attendance, Attendence.Mid1,         mid1, isUpdate);
                SetValue(attendance, Attendence.Mid1Location, GetLocation(service, mid1), isUpdate);
                SetValue(attendance, Attendence.Mid2,         mid2, isUpdate);
                SetValue(attendance, Attendence.Mid2Location, GetLocation(service, mid2), isUpdate);
                SetValue(attendance, Attendence.WorkingShift, GetValue(row, "workingshift"), isUpdate);
                SetValue(attendance, Attendence.TotalWorkingHours, ToDecimalHours(GetValue(row, "worktime_hhmm")), isUpdate);
                SetValue(attendance, Attendence.Overtime,     MinutesToHhmm(GetValue(row, "overtime")), isUpdate);

                // ── Step 6: Create or update ──
                if (existing != null)
                {
                    service.Update(attendance);
                    SetOutput(context, tracingService, ResultUpdated,
                        string.Format("Attendance for {0:yyyy-MM-dd} updated.", attendanceDate), existing.Id);
                }
                else
                {
                    attendance[Attendence.Date]        = attendanceDate;
                    attendance[Attendence.Employee_ID] = resourceRef;
                    attendance[Attendence.User_ID]     = resourceRef;
                    attendance[Attendence.IsProcessed] = false;

                    Guid attendanceId = service.Create(attendance);
                    SetOutput(context, tracingService, ResultCreated,
                        string.Format("Attendance for {0:yyyy-MM-dd} created.", attendanceDate), attendanceId);
                }
            }
            catch (InvalidPluginExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                tracingService.Trace("ProcessBiometricAttendance unhandled error: {0}", ex.ToString());
                throw new InvalidPluginExecutionException("Error in ProcessBiometricAttendance: " + ex.Message, ex);
            }
        }

        // ─── Lookups ──────────────────────────────────────────────────────────────

        private static Entity GetBookableResource(IOrganizationService service, string userId)
        {
            var query = new QueryExpression(BookableResource.EntityName)
            {
                ColumnSet = new ColumnSet(BookableResource.PrimaryName, BookableResource.Shift),
                TopCount = 1
            };
            query.Criteria.AddCondition(BookableResource.EmployeeID, ConditionOperator.Equal, userId);

            var results = service.RetrieveMultiple(query);
            return results.Entities.Count > 0 ? results.Entities[0] : null;
        }

        /// <summary>
        /// The employee's shift (start/end in Gulf time), or null when the Bookable Resource has no shift
        /// or the shift has no start/end time.
        /// </summary>
        private static ShiftTimes GetShift(IOrganizationService service, Entity resource, TimeZoneInfo gulfTz, ITracingService tracingService)
        {
            var shiftRef = resource.GetAttributeValue<EntityReference>(BookableResource.Shift);
            if (shiftRef == null)
            {
                tracingService.Trace("No shift assigned to the Bookable Resource.");
                return null;
            }

            var shift = service.Retrieve(Shift.EntityName, shiftRef.Id,
                new ColumnSet(Shift.PrimaryName, Shift.Shifttimefrom, Shift.Shifttimeto));
            string shiftName = shift.GetAttributeValue<string>(Shift.PrimaryName);

            if (!(shift.GetAttributeValue<DateTime?>(Shift.Shifttimefrom) is DateTime from)
                || !(shift.GetAttributeValue<DateTime?>(Shift.Shifttimeto) is DateTime to))
            {
                tracingService.Trace("Shift '{0}' has no start/end time.", shiftName);
                return null;
            }

            // Shift times are User Local and come back in UTC — compare in Gulf time
            var shiftTimes = new ShiftTimes
            {
                Name  = shiftName,
                Start = TimeZoneInfo.ConvertTimeFromUtc(from, gulfTz).TimeOfDay,
                End   = TimeZoneInfo.ConvertTimeFromUtc(to, gulfTz).TimeOfDay
            };

            tracingService.Trace("Shift '{0}': {1:hh\\:mm} - {2:hh\\:mm}{3}", shiftTimes.Name,
                shiftTimes.Start, shiftTimes.End, shiftTimes.Overnight ? " (overnight)" : string.Empty);
            return shiftTimes;
        }

        /// <summary>
        /// True when the row's punches belong to a shift that started the previous day:
        ///   - In PM and Out AM (crossed midnight) — for any shift, flagged in the reason when the CRM shift is a day shift;
        ///   - overnight CRM shift and only the morning part was punched: no In with Out AM,
        ///     or In after midnight but before the shift end (late arrival) with Out AM or missing.
        /// </summary>
        private static bool BelongsToPreviousDay(TimeSpan? inTime, TimeSpan? outTime, ShiftTimes shift, out string reason)
        {
            bool inPm  = inTime.HasValue && inTime.Value >= Noon;
            bool inAm  = inTime.HasValue && inTime.Value < Noon;
            bool outAm = outTime.HasValue && outTime.Value < Noon;

            if (inPm && outAm)
            {
                if (shift == null)
                    reason = "In PM / Out AM (no CRM shift to compare) — previous day.";
                else if (shift.Overnight)
                    reason = string.Format("In PM / Out AM matches overnight shift '{0}' — previous day.", shift.Name);
                else
                    reason = string.Format("In PM / Out AM although shift '{0}' is a day shift (worked past midnight) — previous day.", shift.Name);
                return true;
            }

            if (shift != null && shift.Overnight)
            {
                if (!inTime.HasValue && outAm)
                {
                    reason = string.Format("Only Out AM for overnight shift '{0}' — previous day.", shift.Name);
                    return true;
                }

                if (inAm && inTime.Value < shift.End && (!outTime.HasValue || outAm))
                {
                    reason = string.Format("In after midnight, before the end of overnight shift '{0}' — previous day.", shift.Name);
                    return true;
                }
            }

            reason = "same day as the API row.";
            return false;
        }

        private class ShiftTimes
        {
            public string Name { get; set; }
            public TimeSpan Start { get; set; }
            public TimeSpan End { get; set; }
            public bool Overnight { get { return End <= Start; } }
        }

        private static Entity GetExistingAttendance(IOrganizationService service, EntityReference resourceRef, DateTime attendanceDate)
        {
            var query = new QueryExpression(Attendence.EntityName)
            {
                ColumnSet = new ColumnSet(Attendence.Status, Attendence.InTime, Attendence.OutTime),
                TopCount = 1
            };
            query.Criteria.AddCondition(Attendence.Employee_ID, ConditionOperator.Equal, resourceRef.Id);
            query.Criteria.AddCondition(Attendence.Date, ConditionOperator.On, attendanceDate);
            // Prefer the active record when an approved one also exists
            query.AddOrder(Attendence.Status, OrderType.Ascending);

            var results = service.RetrieveMultiple(query);
            return results.Entities.Count > 0 ? results.Entities[0] : null;
        }

        private static string GetLocation(IOrganizationService service, string machineId)
        {
            if (string.IsNullOrWhiteSpace(machineId))
                return null;

            var query = new QueryExpression(BioMarticLocations.EntityName)
            {
                ColumnSet = new ColumnSet(BioMarticLocations.Location),
                TopCount = 1
            };
            query.Criteria.AddCondition(BioMarticLocations.ID, ConditionOperator.Equal, machineId.Trim());

            var results = service.RetrieveMultiple(query);
            return results.Entities.Count > 0 ? results.Entities[0].GetAttributeValue<string>(BioMarticLocations.Location) : null;
        }

        // ─── Parsing ──────────────────────────────────────────────────────────────

        /// <summary>One API row as a case-insensitive field → text map (the API returns MID1/mid1 inconsistently).</summary>
        private static Dictionary<string, string> ParseRow(string json)
        {
            Dictionary<string, object> raw;
            try
            {
                var serializer = new DataContractJsonSerializer(typeof(Dictionary<string, object>),
                    new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
                using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    raw = (Dictionary<string, object>)serializer.ReadObject(stream);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidPluginExecutionException("attendanceRecord is not valid JSON: " + ex.Message, ex);
            }

            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in raw ?? new Dictionary<string, object>())
                row[pair.Key] = pair.Value == null ? null : Convert.ToString(pair.Value, CultureInfo.InvariantCulture);
            return row;
        }

        private static string GetValue(Dictionary<string, string> row, string key)
        {
            return row.TryGetValue(key, out string value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
        }

        private static void SetValue(Entity attendance, string attributeName, string value, bool isUpdate)
        {
            if (value != null || !isUpdate)
                attendance[attributeName] = value;
        }

        private static TimeSpan? ParseTimeOfDay(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out TimeSpan time))
                return time;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dateTime))
                return dateTime.TimeOfDay;
            return null;
        }

        /// <summary>"08:30" → "8.50" (same format the flow wrote).</summary>
        private static string ToDecimalHours(string hhmm)
        {
            if (string.IsNullOrWhiteSpace(hhmm))
                return null;

            string[] parts = hhmm.Split(':');
            if (parts.Length < 2
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes))
                return null;

            return (hours + minutes / 60m).ToString("0.00", CultureInfo.InvariantCulture);
        }

        /// <summary>Overtime minutes → "HH:mm" (same format the flow wrote).</summary>
        private static string MinutesToHhmm(string minutesText)
        {
            if (string.IsNullOrWhiteSpace(minutesText)
                || !decimal.TryParse(minutesText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal minutesDec))
                return null;

            int minutes = (int)Math.Round(minutesDec);
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", minutes / 60, minutes % 60);
        }

        // ─── Parameters ───────────────────────────────────────────────────────────

        private static string GetRequiredString(IPluginExecutionContext context, string name)
        {
            if (!context.InputParameters.Contains(name) || string.IsNullOrWhiteSpace(context.InputParameters[name] as string))
                throw new InvalidPluginExecutionException(string.Format("Input parameter '{0}' is required.", name));
            return (string)context.InputParameters[name];
        }

        private static void SetOutput(IPluginExecutionContext context, ITracingService tracingService,
            string result, string message, Guid? attendanceId)
        {
            tracingService.Trace("Result: {0} | {1} | AttendanceId: {2}", result, message, attendanceId);
            context.OutputParameters["result"]       = result;
            context.OutputParameters["message"]      = message;
            context.OutputParameters["attendanceId"] = attendanceId.HasValue ? attendanceId.Value.ToString() : string.Empty;
        }
    }
}
