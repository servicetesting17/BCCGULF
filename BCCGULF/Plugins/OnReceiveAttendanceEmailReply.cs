using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Net;
using System.Text.RegularExpressions;

namespace BCCGULF.Plugins
{
    /// <summary>
    /// Email — Create (Post-Operation, Asynchronous), and optionally Update with filtering attribute regardingobjectid
    /// (server-side sync can set Regarding after the email is created).
    /// For a received (incoming) email answering an attendance alert, fills the matching Attendance fields:
    ///   - Late check-in : bcc_emailreply         = Description, bcc_reply         = text without HTML, first 400 characters
    ///   - Early check-out: bcc_checkoutemailreply = Description, bcc_checkoutreply = text without HTML, first 400 characters
    /// The alert email is the replied-to email (parentactivityid), else the outgoing email with the CRM tracking token
    /// found in the reply subject (CRM:0386022). The Attendance is the reply's Regarding, else the alert's Regarding.
    /// Check-in vs check-out comes from the alert's flags bcc_latecheckin / bcc_earlycheckout, else the latest flagged
    /// alert sent for the same Attendance, else the subject.
    /// </summary>
    public class OnReceiveAttendanceEmailReply : IPlugin
    {
        private const int ReplyMaxLength = 400;

        // Yes/No columns on email set by AttendanceShiftAlertPlugin
        private const string EmailLateCheckInField   = "bcc_latecheckin";
        private const string EmailEarlyCheckOutField = "bcc_earlycheckout";

        private static readonly Regex HiddenBlocks = new Regex(@"<(head|style|script)[^>]*>.*?</\1\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex LineBreakTags = new Regex(@"<\s*(br|/p|/div|/tr|/li|/h[1-6])[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Tags = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex Spaces = new Regex(@"[ \t\f\v ]+", RegexOptions.Compiled);
        private static readonly Regex BlankLines = new Regex(@"\s*\n\s*", RegexOptions.Compiled);
        // CRM tracking token in a reply subject, e.g. "RE: Late Check-In ... CRM:0386022"
        private static readonly Regex TrackingToken = new Regex(@"CRM:\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

            if (target.LogicalName != "email")
                return;

            try
            {
                tracingService.Trace("OnReceiveAttendanceEmailReply: Plugin execution started. Message={0}", context.MessageName);

                // ── Step 1: Email with Regarding, direction and description ──
                var email = service.Retrieve("email", target.Id,
                    new ColumnSet("regardingobjectid", "directioncode", "description", "subject", "parentactivityid"));

                // directioncode: false = incoming (received), true = outgoing
                if (email.GetAttributeValue<bool>("directioncode"))
                {
                    tracingService.Trace("Outgoing email. Exiting.");
                    return;
                }

                // ── Step 2: The alert email this answers — replied-to email, else CRM tracking token in the subject ──
                string alertSource;
                var alert = FindAlert(service, email, out alertSource);
                tracingService.Trace("Alert email: {0}", alert != null ? alert.Id + " (" + alertSource + ")" : "not found");

                // Attendance from the reply's Regarding, else from the alert's Regarding
                var regardingRef = email.GetAttributeValue<EntityReference>("regardingobjectid");
                if ((regardingRef == null || regardingRef.LogicalName != Attendence.EntityName) && alert != null)
                    regardingRef = alert.GetAttributeValue<EntityReference>("regardingobjectid");

                if (regardingRef == null || regardingRef.LogicalName != Attendence.EntityName)
                {
                    tracingService.Trace("Regarding is not an Attendance record. Exiting.");
                    return;
                }

                // ── Step 3: Which alert is this a reply to — late check-in or early check-out ──
                string reason;
                bool isCheckOut = IsCheckOutReply(service, email, alert, regardingRef, out reason);
                tracingService.Trace("Reply to {0} alert ({1}).", isCheckOut ? "early check-out" : "late check-in", reason);

                string emailReplyField = isCheckOut ? Attendence.CheckOutEmailReply : Attendence.EmailReply;
                string replyField      = isCheckOut ? Attendence.CheckOutReply      : Attendence.Reply;

                // ── Step 4: Copy the reply to the Attendance record ──
                string description = email.GetAttributeValue<string>("description") ?? string.Empty;
                string replyText = StripHtml(description);

                // First 400 characters, never more than the column allows
                int maxLength = Math.Min(ReplyMaxLength, GetMaxLength(service, Attendence.EntityName, replyField) ?? ReplyMaxLength);
                if (replyText.Length > maxLength)
                    replyText = replyText.Substring(0, maxLength);

                var attendanceUpdate = new Entity(Attendence.EntityName, regardingRef.Id);
                attendanceUpdate[emailReplyField] = description;
                attendanceUpdate[replyField] = replyText;
                service.Update(attendanceUpdate);

                tracingService.Trace("Attendance {0} updated ({1}, {2}) from email '{3}'. Reply: {4}",
                    regardingRef.Id, emailReplyField, replyField, email.GetAttributeValue<string>("subject"), replyText);
                tracingService.Trace("OnReceiveAttendanceEmailReply: Plugin execution completed successfully.");
            }
            catch (Exception ex)
            {
                tracingService.Trace("OnReceiveAttendanceEmailReply: Error - {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "An error occurred in OnReceiveAttendanceEmailReply plugin: " + ex.Message, ex);
            }
        }

        /// <summary>
        /// The outgoing email this reply answers: the replied-to email (parentactivityid), else the outgoing email
        /// whose CRM tracking token (e.g. "CRM:0386022") appears in the reply subject. Null when neither is found.
        /// </summary>
        private static Entity FindAlert(IOrganizationService service, Entity email, out string source)
        {
            var columns = new ColumnSet("regardingobjectid", EmailLateCheckInField, EmailEarlyCheckOutField);

            var parentRef = email.GetAttributeValue<EntityReference>("parentactivityid");
            if (parentRef != null && parentRef.LogicalName == "email")
            {
                source = "replied-to email";
                return service.Retrieve("email", parentRef.Id, columns);
            }

            var tokenMatch = TrackingToken.Match(email.GetAttributeValue<string>("subject") ?? string.Empty);
            if (tokenMatch.Success)
            {
                var query = new QueryExpression("email") { ColumnSet = columns, TopCount = 1 };
                query.Criteria.AddCondition("trackingtoken", ConditionOperator.Equal, tokenMatch.Value);
                query.Criteria.AddCondition("directioncode", ConditionOperator.Equal, true);

                var results = service.RetrieveMultiple(query);
                if (results.Entities.Count > 0)
                {
                    source = "tracking token " + tokenMatch.Value;
                    return results.Entities[0];
                }
            }

            source = null;
            return null;
        }

        /// <summary>
        /// True when the received email answers an early check-out alert, false for a late check-in alert.
        /// 1. The alert email (replied-to email / tracking token) and its bcc_latecheckin / bcc_earlycheckout flags.
        /// 2. Otherwise the latest outgoing flagged alert regarding the same Attendance.
        /// 3. Otherwise the subject ("Early Check-Out Alert" in the alert subject); default late check-in.
        /// </summary>
        private static bool IsCheckOutReply(IOrganizationService service, Entity email, Entity alert, EntityReference attendanceRef, out string reason)
        {
            if (alert != null)
            {
                if (alert.GetAttributeValue<bool>(EmailEarlyCheckOutField)) { reason = "alert email is flagged Early Check Out"; return true; }
                if (alert.GetAttributeValue<bool>(EmailLateCheckInField))   { reason = "alert email is flagged Late Check In"; return false; }
            }

            var query = new QueryExpression("email")
            {
                ColumnSet = new ColumnSet(EmailLateCheckInField, EmailEarlyCheckOutField),
                TopCount = 1
            };
            query.Criteria.AddCondition("regardingobjectid", ConditionOperator.Equal, attendanceRef.Id);
            query.Criteria.AddCondition("directioncode", ConditionOperator.Equal, true);
            var flagFilter = new FilterExpression(LogicalOperator.Or);
            flagFilter.AddCondition(EmailLateCheckInField, ConditionOperator.Equal, true);
            flagFilter.AddCondition(EmailEarlyCheckOutField, ConditionOperator.Equal, true);
            query.Criteria.AddFilter(flagFilter);
            query.AddOrder("createdon", OrderType.Descending);

            var alerts = service.RetrieveMultiple(query);
            if (alerts.Entities.Count > 0)
            {
                bool earlyCheckOut = alerts.Entities[0].GetAttributeValue<bool>(EmailEarlyCheckOutField);
                reason = "latest alert sent for this attendance is " + (earlyCheckOut ? "Early Check Out" : "Late Check In");
                return earlyCheckOut;
            }

            string subject = email.GetAttributeValue<string>("subject") ?? string.Empty;
            if (subject.IndexOf("Early Check-Out", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reason = "subject mentions Early Check-Out";
                return true;
            }

            reason = "no flagged alert found — treated as late check-in";
            return false;
        }

        /// <summary>Max length of a single line of text column (null for other column types).</summary>
        private static int? GetMaxLength(IOrganizationService service, string entityName, string attributeName)
        {
            var response = (Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse)service.Execute(
                new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest
                {
                    EntityLogicalName = entityName,
                    LogicalName = attributeName,
                    RetrieveAsIfPublished = true
                });
            return (response.AttributeMetadata as Microsoft.Xrm.Sdk.Metadata.StringAttributeMetadata)?.MaxLength;
        }

        /// <summary>
        /// Plain text of an HTML email body: drops head/style/script, keeps line breaks, decodes entities,
        /// collapses spaces and blank lines.
        /// </summary>
        public static string StripHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return string.Empty;

            string text = HiddenBlocks.Replace(html, string.Empty);
            text = LineBreakTags.Replace(text, "\n");
            text = Tags.Replace(text, string.Empty);
            text = WebUtility.HtmlDecode(text).Replace("\r", string.Empty);
            text = Spaces.Replace(text, " ");
            text = BlankLines.Replace(text, "\n");
            return text.Trim();
        }
    }
}
