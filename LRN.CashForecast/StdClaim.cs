namespace LRN.CashForecast;

/// <summary>One claim in the standard schema after standardising (the reference's claim dict).</summary>
public sealed class StdClaim
{
    public required string Id { get; init; }
    /// <summary>Payer after alias and spelling merge (set once by the Standardiser).</summary>
    public required string Payer { get; set; }
    /// <summary>insurance / self_pay / client_bill.</summary>
    public required string Type { get; init; }
    public required DateOnly Dos { get; init; }
    /// <summary>Sent to the payer.</summary>
    public required bool Submitted { get; init; }
    public DateOnly? SubmittedDate { get; init; }
    /// <summary>Standard status: OPEN, PAID, PARTIAL_PAID, ADJUSTED, PATIENT_RESP.</summary>
    public required string Status { get; init; }
    /// <summary>expected_amount, floored at 0.</summary>
    public required double ExpectedAmount { get; init; }
    /// <summary>ins_paid, floored at 0.</summary>
    public required double InsPaid { get; init; }
    public DateOnly? PaymentDate { get; init; }
    /// <summary>test_category ("All" when blank).</summary>
    public required string TestCategory { get; init; }
    /// <summary>Standard work status: NONE, DENIAL_WORKING, HARD_DENIAL, PATIENT_RESP, ON_HOLD, PAID_NOT_POSTED.</summary>
    public required string WorkStatus { get; init; }
    public required string SalesRep { get; init; }
    public required string Clinic { get; init; }
    public required string ReferringProvider { get; init; }
    public required string Panel { get; init; }
    /// <summary>Why the claim has no (or a partial) expected payment: "Written off", "No payment history", "Partly priced"; "" otherwise.</summary>
    public string ExpectedNote { get; init; } = "";
    /// <summary>The lab's write-off reason when <see cref="ExpectedNote"/> is "Written off".</summary>
    public string WriteOffReason { get; init; } = "";
    /// <summary>The payer's group (shared payer grouping); "" when the lab's rows did not carry one.</summary>
    public string PayerGroup { get; init; } = "";
    /// <summary>
    /// Written off but priced (expected_amount_method group_panel_mode): the claim stays in the payment history
    /// with its expected amount and, while unpaid, is "Excluded: written off".
    /// </summary>
    public bool WrittenOff { get; init; }
    /// <summary>The payer is in not_credentialed_payers: out of the history and the run-rate, unpaid claims excluded.</summary>
    public bool NotCredentialed { get; init; }
}

/// <summary>One CPT line of a claim (optional lines file).</summary>
public sealed class StdLine
{
    public required string Cpt { get; init; }
    public required double Units { get; init; }
    public required double ExpectedAmount { get; init; }
    /// <summary>Insurance paid on the line; null = allocate the claim's payment by expected amount.</summary>
    public double? PaidAmount { get; init; }
}

/// <summary>Standardised claims plus data-quality counts by reason (insertion order kept for display).</summary>
public sealed record StandardiseResult(List<StdClaim> Claims, IReadOnlyDictionary<string, int> Issues);

/// <summary>Lines by claim_id plus data-quality counts.</summary>
public sealed record LineStandardiseResult(IReadOnlyDictionary<string, List<StdLine>> Lines, IReadOnlyDictionary<string, int> Issues);
