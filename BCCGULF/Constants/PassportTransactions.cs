// *********************************************************************
// Created by : Latebound Constants Generator 1.2025.8.1 for XrmToolBox
// Tool Author: Jonas Rapp https://jonasr.app/
// GitHub     : https://github.com/rappen/LCG-UDG/
// Source Org : https://bccgulf.crm15.dynamics.com/
// Filename   : D:\DOCS\Personal\BLCC\Constants\PassportTransactions.cs
// Created    : 2026-12-24 17:00:49
// *********************************************************************
namespace
{
    /// <summary>DisplayName: Passport Transactions, OwnershipType: UserOwned, IntroducedVersion: 1.0</summary>
    public static class PassportTransactions
    {
        public const string EntityName = "bcc_passporttransactions";
        public const string EntityCollectionName = "bcc_passporttransactionses";

        #region Attributes

        /// <summary>Type: Uniqueidentifier, RequiredLevel: SystemRequired</summary>
        public const string PrimaryKey = "bcc_passporttransactionsid";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 850, Format: Text</summary>
        public const string PrimaryName = "bcc_passportno";
        /// <summary>Type: Virtual, RequiredLevel: None</summary>
        public const string Attachment = "bcc_attachment";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: bookableresource</summary>
        public const string BookableResource = "bcc_bookableresourceid";
        /// <summary>Type: DateTime, RequiredLevel: None, Format: DateOnly, DateTimeBehavior: TimeZoneIndependent</summary>
        public const string DateofBirth = "bcc_dateofbirth";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 2000, Format: TextArea</summary>
        public const string Description = "bcc_description";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: bcc_designation</summary>
        public const string DesignationID = "bcc_designation_id";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 100, Format: Text</summary>
        public const string EmployeeID = "bcc_userid";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: bcc_leaverequest</summary>
        public const string LeaveRequest = "bcc_leaverequestid";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: msdyn_region</summary>
        public const string Nationality = "bcc_nationality";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 100, Format: Text</summary>
        public const string Nationality1 = "bcc_nationality_";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: bcc_passport</summary>
        public const string Passport = "bcc_passportid";
        /// <summary>Type: DateTime, RequiredLevel: None, Format: DateOnly, DateTimeBehavior: TimeZoneIndependent</summary>
        public const string PPExpiryDate = "bcc_ppexpirydate";
        /// <summary>Type: Lookup, RequiredLevel: Recommended, Targets: bcc_project</summary>
        public const string Project = "new_project";
        /// <summary>Type: String, RequiredLevel: ApplicationRequired, MaxLength: 800, Format: Text</summary>
        public const string ReasonForRelease = "bcc_reasonforrelease";
        /// <summary>Type: State, RequiredLevel: SystemRequired, DisplayName: Status, OptionSetType: State</summary>
        public const string Status = "statecode";
        /// <summary>Type: Status, RequiredLevel: None, DisplayName: Status Reason, OptionSetType: Status</summary>
        public const string StatusReason = "statuscode";

        #endregion Attributes

        #region Relationships

        /// <summary>Parent: "Position" Child: "PassportTransactions" Lookup: "DesignationID"</summary>
        public const string RelM1_PassportTransactionsDesignationID = "bcc_passporttransactions_Designation_ID_bcc_designation";
        /// <summary>Parent: "Region" Child: "PassportTransactions" Lookup: "Nationality"</summary>
        public const string RelM1_PassportTransactionsNationality = "bcc_passporttransactions_Nationality_msdyn_region";
        /// <summary>Parent: "Project" Child: "PassportTransactions" Lookup: "Project"</summary>
        public const string RelM1_PassportTransactionsProject = "new_bcc_project_bcc_passporttransactions_Project";

        #endregion Relationships

        #region OptionSets

        public enum Status_OptionSet
        {
            Active = 0,
            Inactive = 1
        }
        public enum StatusReason_OptionSet
        {
            Active = 1,
            Inactive = 2
        }

        #endregion OptionSets
    }
}
