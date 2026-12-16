using BCCGULF.Constants;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Crm.Sdk.Messages;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BCCGULF.Plugins
{
    public class OnUpdateEvaluationItem : IPlugin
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

            var inputTarget = (Entity)context.InputParameters["Target"];
            if (inputTarget.LogicalName != EvaluationItem.EntityName)
                return;

            // Post Image when registered, otherwise the saved record
            var target = context.PostEntityImages.Contains("PostImage")
                ? context.PostEntityImages["PostImage"]
                : service.Retrieve(EvaluationItem.EntityName, inputTarget.Id, new ColumnSet(EvaluationItem.Evaluation));

            try
            {
                tracingService.Trace("OnUpdateEvaluationItem: Plugin execution started.");

                // ── Step 1: Get Evaluation ID from EvaluationItem record ──
                if (!target.Contains(EvaluationItem.Evaluation) || target[EvaluationItem.Evaluation] == null)
                {
                    tracingService.Trace("Evaluation is not set on EvaluationItem. Exiting.");
                    return;
                }



                var evaluationRef = target.GetAttributeValue<EntityReference>(EvaluationItem.Evaluation);
                tracingService.Trace("Evaluation: {0}", evaluationRef.Id);

                // Recalculate rollup fields on the parent Evaluation so rollup values stay current
                try
                {
                    var rollupFields = new[]
                    {
                        Evaluation.TotalEmployeeInput,
                        Evaluation.TotalMangerInput,
                        Evaluation.TotalWeitage
                    };

                    foreach (var rollupField in rollupFields)
                    {
                        tracingService.Trace("Recalculating rollup field {0} for Evaluation {1}", rollupField, evaluationRef.Id);
                        var recalcReq = new CalculateRollupFieldRequest
                        {
                            Target = new EntityReference(Evaluation.EntityName, evaluationRef.Id),
                            FieldName = rollupField
                        };
                        service.Execute(recalcReq);
                    }
                }
                catch (Exception rex)
                {
                    tracingService.Trace("Failed to recalculate rollup fields: {0}", rex.ToString());
                    // Do not abort plugin execution for rollup failures; continue with normal processing
                }

                // ── Step 2: Fetch all EvaluationItems for this Evaluation ──
                string fetchXml = string.Format(@"
                    <fetch version='1.0' output-format='xml-platform' mapping='logical' distinct='false'>
                      <entity name='{0}'>
                        <attribute name='{1}' />
                        <attribute name='{2}' />
                        <attribute name='{5}' />
                        <attribute name='{6}' />
                        <filter type='and'>
                          <condition attribute='statecode' operator='eq' value='0' />
                          <condition attribute='{3}' operator='eq' value='{4}' />
                        </filter>
                      </entity>
                    </fetch>",
                    EvaluationItem.EntityName,     // {0} bcc_evaluationitem
                    EvaluationItem.ManagerInput,   // {1} bcc_managerinput
                    EvaluationItem.PrimaryKey,     // {2} bcc_evaluationitemid
                    EvaluationItem.Evaluation,     // {3} bcc_evaluationid
                    evaluationRef.Id,              // {4} evaluation id
                    EvaluationItem.Weightage,      // {5} bcc_weightage
                    EvaluationItem.EmployeeInput); // {6} bcc_employeeinput

                var evaluationItems = service.RetrieveMultiple(new FetchExpression(fetchXml));
                tracingService.Trace("Evaluation Items found: {0}", evaluationItems.Entities.Count);

                // ── Validation: Manager Input and Employee Input totals may not exceed 100 ──
                ValidateInputTotals(evaluationItems, inputTarget, tracingService);

                if (evaluationItems.Entities.Count == 0)
                {
                    tracingService.Trace("No Evaluation Items found for this Evaluation. Exiting.");
                    return;
                }

                // ── Step 3: Check if all ManagerInput fields are filled ──
                List<int?> managerInputs = new List<int?>();
                foreach (var item in evaluationItems.Entities)
                {
                    int? managerInput = item.Contains(EvaluationItem.ManagerInput) && item[EvaluationItem.ManagerInput] != null
                        ? item.GetAttributeValue<int>(EvaluationItem.ManagerInput)
                        : (int?)null;
                    managerInputs.Add(managerInput);
                    tracingService.Trace("EvaluationItem {0}: ManagerInput = {1}", item.Id, managerInput ?? -1);
                }

                // Check if any ManagerInput is null
                if (managerInputs.Any(mi => mi == null))
                {
                    tracingService.Trace("Not all Manager Input fields are filled. Exiting without updating Evaluation rating.");
                    return;
                }

                // ── Step 4: Score % = total Manager Input / total Weightage × 100 ──
                // (equals the plain total when the weightages add up to 100)
                int totalManagerInput = managerInputs.Sum(mi => mi.Value);
                int totalWeightage = evaluationItems.Entities.Sum(item => item.GetAttributeValue<int?>(EvaluationItem.Weightage) ?? 0);
                decimal scorePercentage = totalWeightage > 0
                    ? Math.Round(totalManagerInput * 100m / totalWeightage, 2)
                    : totalManagerInput;
                tracingService.Trace("Total Manager Input: {0}, Total Weightage: {1}, Score: {2}%",
                    totalManagerInput, totalWeightage, scorePercentage);

                // ── Step 5: Fetch all active Grade records ──
                string gradeFetchXml = string.Format(@"
                    <fetch version='1.0' output-format='xml-platform' mapping='logical' distinct='false'>
                      <entity name='{0}'>
                        <attribute name='{1}' />
                        <attribute name='{2}' />
                        <attribute name='{3}' />
                        <filter type='and'>
                          <condition attribute='statecode' operator='eq' value='0' />
                        </filter>
                      </entity>
                    </fetch>",
                    Grade.EntityName,       // {0} bcc_grade
                    Grade.PrimaryName,      // {1} bcc_name
                    Grade.Percentage,       // {2} bcc_percentage
                    Grade.Grade_);          // {3} bcc_grade

                var grades = service.RetrieveMultiple(new FetchExpression(gradeFetchXml));
                tracingService.Trace("Grade records found: {0}", grades.Entities.Count);

                if (grades.Entities.Count == 0)
                {
                    tracingService.Trace("No Grade records found. Cannot determine grade for Evaluation.");
                    return;
                }

                // ── Step 6: Match the score to a grade — the grade with the highest lower bound the score reaches ──
                // Ranges touch each other ("100-85", "85-70", "69-50", "< 50"), so every score gets exactly one grade
                int? matchedGradeOptionValue = null;
                decimal matchedLowerBound = decimal.MinValue;
                foreach (var grade in grades.Entities)
                {
                    string percentageRange = grade.GetAttributeValue<string>(Grade.Percentage) ?? "";
                    var gradeValue = grade.GetAttributeValue<OptionSetValue>(Grade.Grade_);
                    decimal? lowerBound = GetLowerBound(percentageRange);

                    tracingService.Trace("Grade: {0}, Percentage Range: {1}, Lower bound: {2}",
                        grade.GetAttributeValue<string>(Grade.PrimaryName), percentageRange,
                        lowerBound.HasValue ? lowerBound.Value.ToString() : "not recognised");

                    if (gradeValue == null || !lowerBound.HasValue)
                        continue;

                    if (scorePercentage >= lowerBound.Value && lowerBound.Value > matchedLowerBound)
                    {
                        matchedLowerBound = lowerBound.Value;
                        matchedGradeOptionValue = gradeValue.Value;
                    }
                }

                if (matchedGradeOptionValue == null)
                {
                    tracingService.Trace("Could not match score {0}% to any grade range.", scorePercentage);
                    return;
                }
                tracingService.Trace("Matched Grade Option Value: {0}", matchedGradeOptionValue);

                // ── Step 7: Update Evaluation record with matched grade ──
                var updateEvaluation = new Entity(Evaluation.EntityName, evaluationRef.Id);
                updateEvaluation[Evaluation.Rating] = new OptionSetValue(matchedGradeOptionValue.Value);
                service.Update(updateEvaluation);

                tracingService.Trace("Evaluation record updated with Grade Rating. Score: {0}%, Matched Grade Option Value: {1}",
                    scorePercentage, matchedGradeOptionValue);
                tracingService.Trace("OnUpdateEvaluationItem: Plugin execution completed successfully.");
            }
            catch (InvalidPluginExecutionException)
            {
                // Validation messages go to the user as they are
                throw;
            }
            catch (Exception ex)
            {
                tracingService.Trace("OnUpdateEvaluationItem: Error - {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    "An error occurred in OnUpdateEvaluationItem plugin: " + ex.Message, ex);
            }
        }

        private const int MaxInputTotal = 100;

        /// <summary>
        /// Throws when the sum of Manager Input or Employee Input across the Evaluation's active items is above 100.
        /// Values being saved on the current item (Target) are used in place of the stored ones, so the check is
        /// correct whether the step runs before or after the save.
        /// </summary>
        private static void ValidateInputTotals(EntityCollection items, Entity inputTarget, ITracingService tracingService)
        {
            int totalManager = 0, totalEmployee = 0;
            bool currentFound = false;

            foreach (var item in items.Entities)
            {
                bool isCurrent = item.Id == inputTarget.Id;
                currentFound |= isCurrent;
                totalManager += GetInt(isCurrent && inputTarget.Contains(EvaluationItem.ManagerInput) ? inputTarget : item, EvaluationItem.ManagerInput);
                totalEmployee += GetInt(isCurrent && inputTarget.Contains(EvaluationItem.EmployeeInput) ? inputTarget : item, EvaluationItem.EmployeeInput);
            }

            // Item not returned yet (e.g. pre-operation Create) — add its values
            if (!currentFound && inputTarget.GetAttributeValue<OptionSetValue>(EvaluationItem.Status)?.Value != (int)EvaluationItem.Status_OptionSet.Inactive)
            {
                totalManager += GetInt(inputTarget, EvaluationItem.ManagerInput);
                totalEmployee += GetInt(inputTarget, EvaluationItem.EmployeeInput);
            }

            tracingService.Trace("Input totals — Manager: {0}, Employee: {1} (max {2})", totalManager, totalEmployee, MaxInputTotal);

            var errors = new List<string>();
            if (totalManager > MaxInputTotal)
                errors.Add(string.Format("Total Manager Input is {0}", totalManager));
            if (totalEmployee > MaxInputTotal)
                errors.Add(string.Format("Total Employee Input is {0}", totalEmployee));

            if (errors.Count > 0)
            {
                throw new InvalidPluginExecutionException(string.Format(
                    "{0}. The sum of the Evaluation Items cannot be greater than {1}. Please reduce the values and save again.",
                    string.Join(" and ", errors), MaxInputTotal));
            }
        }

        private static int GetInt(Entity entity, string attribute)
        {
            return entity.Contains(attribute) && entity[attribute] != null ? entity.GetAttributeValue<int>(attribute) : 0;
        }

        /// <summary>
        /// Lower bound (inclusive) of a grade's percentage range, or null when the text isn't recognised.
        /// Supports "100-85%", "85 - 70 %", "69-50%" (lower = smaller number) and "< 50%" / "<50%" (lower = no bound).
        /// The score gets the grade with the highest lower bound it reaches, so 85 → "100-85", 70 → "85-70",
        /// 69.5 → "69-50", 50 → "69-50", 49 → "< 50".
        /// </summary>
        private static decimal? GetLowerBound(string percentageRange)
        {
            if (string.IsNullOrWhiteSpace(percentageRange))
                return null;

            // Normalize common less-than characters (some records use a unicode '˂' instead of ASCII '<')
            string range = percentageRange.Replace("%", "").Replace("˂", "<").Replace("＜", "<").Replace("‹", "<").Trim();

            // "< 50" — everything below the other grades
            if (range.StartsWith("<"))
                return decimal.MinValue / 2;

            string[] parts = range.Split('-');
            if (parts.Length == 2
                && decimal.TryParse(new string(parts[0].Where(c => char.IsDigit(c) || c == '.').ToArray()),
                    System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal first)
                && decimal.TryParse(new string(parts[1].Where(c => char.IsDigit(c) || c == '.').ToArray()),
                    System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal second))
            {
                return Math.Min(first, second);
            }

            return null;
        }
    }
}
