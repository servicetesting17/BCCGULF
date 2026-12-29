using BCCGULF.BatchJobs.Jobs;
using Microsoft.PowerPlatform.Dataverse.Client;
using System;
using System.Linq;

namespace BCCGULF.BatchJobs
{
    /// <summary>
    /// Usage:
    ///   BatchJobs projected-leaves --url https://bccgulf.crm15.dynamics.com [--commit] [--verbose]
    ///   BatchJobs projected-leaves --connection "&lt;Dataverse connection string&gt;" [--commit]
    ///
    /// The connection string can also come from the BCCGULF_DATAVERSE_CONNECTION environment variable.
    /// Without --commit the job only prints what it would do.
    /// </summary>
    public static class Program
    {
        private const string ConnectionEnvironmentVariable = "BCCGULF_DATAVERSE_CONNECTION";

        // Microsoft's sample app registration for interactive sign-in during development
        private const string InteractiveConnectionFormat =
            "AuthType=OAuth;Url={0};AppId=51f81489-12ee-4a9e-aaae-a2591f45987d;RedirectUri=http://localhost;LoginPrompt=Auto";

        public static int Main(string[] args)
        {
            string job = args.FirstOrDefault(a => !a.StartsWith("--"));
            bool commit = args.Contains("--commit");
            bool verbose = args.Contains("--verbose");

            string connectionString = GetOption(args, "--connection")
                ?? (GetOption(args, "--url") != null ? string.Format(InteractiveConnectionFormat, GetOption(args, "--url")) : null)
                ?? Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable);

            if (string.IsNullOrWhiteSpace(job) || string.IsNullOrWhiteSpace(connectionString))
            {
                PrintUsage();
                return 1;
            }

            try
            {
                // Default is 4 minutes; batch updates that run plugins can take longer
                ServiceClient.MaxConnectionTimeout = TimeSpan.FromMinutes(15);

                using (var service = new ServiceClient(connectionString))
                {
                    if (!service.IsReady)
                    {
                        Console.Error.WriteLine("Could not connect to Dataverse: " + service.LastError);
                        return 1;
                    }

                    Console.WriteLine("Connected to {0} ({1})", service.ConnectedOrgFriendlyName, commit ? "COMMIT" : "DRY RUN");
                    Console.WriteLine();

                    var tracingService = new ConsoleTracingService { Verbose = verbose };

                    switch (job.ToLowerInvariant())
                    {
                        case "projected-leaves":
                            new ProjectedLeavesBackfillJob(service, tracingService, commit).Run();
                            break;

                        case "compoff-eligibility":
                            new CompOffEligibilityBackfillJob(service, args, commit).Run();
                            break;

                        case "restore-leave-balances":
                            new LeaveBalanceAuditRestoreJob(service, args, commit).Run();
                            break;

                        case "previous-leave":
                            new PreviousLeaveBackfillJob(service, args, commit).Run();
                            break;

                        case "link-workforce-planning":
                            new WorkforcePlanningLinkJob(service, args, commit).Run();
                            break;

                        default:
                            Console.Error.WriteLine("Unknown job: " + job);
                            PrintUsage();
                            return 1;
                    }
                }

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Batch job failed: " + ex);
                return 1;
            }
        }

        private static string GetOption(string[] args, string name)
        {
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage: BatchJobs <job> (--url <org url> | --connection <connection string>) [--commit] [--verbose]");
            Console.WriteLine("       The connection string can also be set in " + ConnectionEnvironmentVariable + ".");
            Console.WriteLine();
            Console.WriteLine("Jobs:");
            Console.WriteLine("  projected-leaves   Create Projected Leaves (current leave year) for existing Bookable Resources");
            Console.WriteLine("  compoff-eligibility   Set Comp Off Eligibility on existing Attendance (weekend/holiday with In and Out Time)");
            Console.WriteLine("        [--from yyyy-MM-dd]   Attendance Date on or after, default: 2026-11-01");
            Console.WriteLine("        [--bypass-plugins]   skip custom plugins on the update (needs the bypass privilege)");
            Console.WriteLine("        [--out <folder>]   where CSVs go, default: .\\compoff-output");
            Console.WriteLine("        [--batch-size <n>]   updates per request, default: 50");
            Console.WriteLine("  previous-leave   Fill previous leave details on Pending Approval / Manager Approved Leave Requests");
            Console.WriteLine("        [--record <bcc_leaverequestid>]   one record only (for a test)");
            Console.WriteLine("        [--bypass-plugins]   skip custom plugins on the update (needs the bypass privilege)");
            Console.WriteLine("        [--out <folder>]   where CSVs go, default: .\\previous-leave-output");
            Console.WriteLine("  link-workforce-planning   Set Workforce Planning on Bookable Resources with the same Project, Type and Designation");
            Console.WriteLine("        [--record <bookableresourceid>]   one resource only (for a test)");
            Console.WriteLine("        [--include-inactive]   also update inactive Bookable Resources");
            Console.WriteLine("        [--type-field <name>]   Workforce Planning Type field, default: the choice field named Type");
            Console.WriteLine("        [--bypass-plugins]   skip custom plugins on the update (needs the bypass privilege)");
            Console.WriteLine("        [--out <folder>]   where CSVs go, default: .\\workforce-planning-output");
            Console.WriteLine("  restore-leave-balances   Restore Leave Balance fields from Audit History");
            Console.WriteLine("        [--user <systemuserid>]   default: Aditya Fernando (47054bd6-2454-f111-bec6-7ced8d57eff6)");
            Console.WriteLine("        [--from yyyy-MM-dd] [--to yyyy-MM-dd]   local dates, default: yesterday");
            Console.WriteLine("        [--fields bcc_usedleaves,bcc_totalleaves,...]   default: every field the user changed");
            Console.WriteLine("        [--record <bcc_leavebalanceid>]   one record only (for a test)");
            Console.WriteLine("        [--name <bcc_name>]   one record by name, e.g. LBS-0001");
            Console.WriteLine("        [--leave-type <bcc_leavetypeid>]   also set Leave Type to this value on every record");
            Console.WriteLine("        [--force]   also restore fields that changed again later (conflicts)");
            Console.WriteLine("        [--bypass-plugins]   skip custom plugins on the update (needs the bypass privilege)");
            Console.WriteLine("        [--out <folder>]   where CSVs go, default: .\\restore-output");
            Console.WriteLine();
            Console.WriteLine("Without --commit the job runs as a dry run and changes nothing.");
        }
    }
}
