namespace LRN.MasterFileProcessorWorker.ExcelValidation;

/// <summary>
/// Source headers StandardCsvExporter accepts for a COMMON column on top of the aliases in the common
/// schema. In its own file because LabMetricsDashboard compiles it too (Lab Mapping Manager).
/// </summary>
public static class BuiltInSourceAliases
{
    public static IEnumerable<string> For(string? commonColumnName)
    {
        var name = (commonColumnName ?? string.Empty).Trim();

        if (name.Equals("ChargeAmount", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Billed Amounts";
            yield return "Biilled Amounts";
            yield return "Billed Amount";
            yield return "Claim Amount";
            yield return "Charge Amount";
            yield return "Total Charge";
            yield return "Total Charges";
            yield return "TotalCharge";
            yield break;
        }

        if (name.Equals("InsurancePayment", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Insurance Payments";
            yield return "Insurance Payment";
            yield return "CarrierPayment";
            yield return "Carrier Payment";
            yield return "Ins. Payment";
            yield break;
        }

        if (name.Equals("PatientPayment", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Patient Payments";
            yield return "Patient Payment";
            yield return "PatientPayment";
            yield return "Pat Payments";
            yield return "Pat. Payments";
            yield break;
        }

        if (name.Equals("InsuranceAdjustments", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Adjustments";
            yield return "Adjustment";
            yield return "Insurance Adjustment";
            yield return "InsuranceAdjustment";
            yield return "CarrierWO";
            yield break;
        }

        if (name.Equals("InsuranceBalance", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Insurance Balance";
            yield return "InsuranceBalance";
            yield return "Ins Balance";
            yield return "CarrierBalance";
            yield return "Carrier Balance";
            yield break;
        }

        if (name.Equals("PatientBalance", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Patient Balance";
            yield return "PatientBalance";
            yield return "Pat Balance";
            yield break;
        }
    }
}
