namespace SakerBrowser;

internal enum FormHistoryDeclaredBrowser { Chrome,Edge }
internal enum FormHistorySourceTable { LegacyAutofill,LabelSensitiveAutocomplete }
internal enum FormHistoryOmissionReason { RequiredNull,StorageClass,FieldKey,Value,DerivedValue,Date,UseCount,LabelContextUnsupported }
internal sealed record FormHistoryOmissionCount(FormHistorySourceTable Table,FormHistoryOmissionReason Reason,int Count);
internal sealed record FormHistorySourceReceipt(FormHistoryDeclaredBrowser DeclaredBrowser,int Version,int LastCompatibleVersion,string Revision,string SHA256,long Bytes,DateTimeOffset CapturedUtc,bool ClosedWalHeaderNormalized,
    ImportSqliteEmptyRollbackJournal? ClosedEmptyRollbackJournal=null)
{
    internal bool ClosedEmptyRollbackJournalCaptured=>ClosedEmptyRollbackJournal!=null;
}

// All value inputs have been disposed/zeroed before this object exists. Its
// preparation holds the usual immutable encrypted snapshot plus display metadata;
// a later service must compare ExpectedVault at publication, never reopen source.
internal sealed class ChromiumFormHistoryPreview
{
    internal WindowsDataVault ExpectedVault {get;}
    internal VaultFormValueImportPreparation Preparation {get;}
    internal FormHistorySourceReceipt SourceReceipt {get;}
    internal int LegacyRows {get;}
    internal int EligibleRows {get;}
    internal IReadOnlyList<FormHistoryOmissionCount> TypedOmissions {get;}
    internal IReadOnlyList<string> Warnings {get;}
    internal ChromiumFormHistoryPreview(WindowsDataVault expected,VaultFormValueImportPreparation preparation,FormHistorySourceReceipt source,int legacyRows,int eligibleRows,IReadOnlyList<FormHistoryOmissionCount> omissions,IReadOnlyList<string> warnings)
    {ExpectedVault=expected;Preparation=preparation;SourceReceipt=source;LegacyRows=legacyRows;EligibleRows=eligibleRows;TypedOmissions=Array.AsReadOnly(omissions.ToArray());Warnings=Array.AsReadOnly(warnings.ToArray());}
}
