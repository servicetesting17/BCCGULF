// *********************************************************************
// Created by : Latebound Constants Generator 1.2025.8.1 for XrmToolBox
// Tool Author: Jonas Rapp https://jonasr.app/
// GitHub     : https://github.com/rappen/LCG-UDG/
// Source Org : https://bccgulf.crm15.dynamics.com/
// Filename   : D:\DOCS\Personal\BLCC\Constants\Passport.cs
// Created    : 2026-12-24 17:00:49
// *********************************************************************
namespace BCCGULF.Constants
{
    /// <summary>OwnershipType: UserOwned, IntroducedVersion: 1.0</summary>
    public static class Passport
    {
        public const string EntityName = "bcc_passport";
        public const string EntityCollectionName = "bcc_passports";

        #region Attributes

        /// <summary>Type: Uniqueidentifier, RequiredLevel: SystemRequired</summary>
        public const string PrimaryKey = "bcc_passportid";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 850, Format: Text</summary>
        public const string PrimaryName = "bcc_passportno";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: bookableresource</summary>
        public const string BookableResource = "bcc_bookableresourceid";
        /// <summary>Type: DateTime, RequiredLevel: None, Format: DateOnly, DateTimeBehavior: TimeZoneIndependent</summary>
        public const string DateofBirth = "bcc_dateofbirth";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: bcc_designation</summary>
        public const string DesignationID = "bcc_designation_id";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 100, Format: Text</summary>
        public const string EmployeeID = "bcc_userid";
        /// <summary>Type: Lookup, RequiredLevel: None, Targets: msdyn_region</summary>
        public const string Nationality = "bcc_nationality";
        /// <summary>Type: String, RequiredLevel: None, MaxLength: 100, Format: Text</summary>
        public const string Nationality1 = "bcc_nationality_";
        /// <summary>Type: DateTime, RequiredLevel: None, Format: DateOnly, DateTimeBehavior: TimeZoneIndependent</summary>
        public const string PPExpiryDate = "bcc_ppexpirydate";
        /// <summary>Type: Lookup, RequiredLevel: Recommended, Targets: bcc_project</summary>
        public const string Project = "new_project";
        /// <summary>Type: State, RequiredLevel: SystemRequired, DisplayName: Status, OptionSetType: State</summary>
        public const string Status = "statecode";
        /// <summary>Type: Status, RequiredLevel: None, DisplayName: Status Reason, OptionSetType: Status</summary>
        public const string StatusReason = "statuscode";

        #endregion Attributes

        #region Relationships

        /// <summary>Parent: "Position" Child: "Passport" Lookup: "DesignationID"</summary>
        public const string RelM1_PassportDesignationID = "bcc_passport_Designation_ID_bcc_designation";
        /// <summary>Parent: "Region" Child: "Passport" Lookup: "Nationality"</summary>
        public const string RelM1_PassportNationality = "bcc_passport_Nationality_msdyn_region";
        /// <summary>Parent: "Project" Child: "Passport" Lookup: "Project"</summary>
        public const string RelM1_PassportProject = "new_bcc_project_bcc_passport_Project";
        /// <summary>Parent: "Passport" Child: "PassportTransactions" Lookup: "Passport"</summary>
        public const string Rel1M_PassportTransactionsPassport = "bcc_passporttransactions_PassportId_bcc_passport";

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
