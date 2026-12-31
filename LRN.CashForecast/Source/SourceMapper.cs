using System.Globalization;

namespace LRN.CashForecast.Source;

/// <summary>
/// Maps a lab's claim and line rows (as stored, all text) to the engine's raw schema
/// (design §5): prices lines (expected_amount_method: the most frequent paid amount per CPT, see
/// <see cref="PaidModes"/>, falling back to the fee schedule; or the fee schedule only), derives work_status (§5.1), picks the test
/// category, normalizes dates to yyyy-MM-dd, and lists what it found on the way. The engine's
/// Standardiser then applies the lab's maps; the values it cannot map show up in its own issue counts.
/// </summary>
public static class SourceMapper
{
    public const string ArwbPrefix = "ARWB:";

    public const string CheckClaims = "claims";
    public const string CheckDuplicateClaims = "duplicate_claims";
    public const string CheckLines = "lines";
    public const string CheckUnpricedLines = "unpriced_lines";
    public const string CheckClaimsNoPricedLines = "claims_no_priced_lines";
    public const string CheckClaimsNoLines = "claims_no_lines";
    public const string CheckOrphanLines = "orphan_lines";
    public const string CheckWorkStatusArwb = "work_status_arwb";
    public const string CheckWorkStatusDenial = "work_status_denial";
    public const string CheckUnmappedArwbQueues = "unmapped_arwb_queues";
    public const string CheckUnmappedDenialCodes = "unmapped_denial_codes";
    public const string CheckNoTestCategory = "no_test_category";
    public const string CheckUnreadableDates = "unreadable_dates";
    public const string CheckExpectedModePayerPanel = "expected_mode_payer_panel";
    public const string CheckExpectedModePayer = "expected_mode_payer";
    public const string CheckExpectedModeCpt = "expected_mode_cpt";
    public const string CheckExpectedFeeSchedule = "expected_fee_schedule";
    public const string CheckExpectedPayerGroup = "expected_payer_group";
    public const string CheckExpectedOtherPayers = "expected_other_payers";
    public const string CheckNoExpectedPayment = "no_expected_payment";
    public const string CheckClaimsNoPaymentHistory = "claims_no_payment_history";
    public const string CheckClaimsPartlyPriced = "claims_partly_priced";
    public const string CheckLookbackPayments = "lookback_payments";
    public const string CheckWrittenOff = "written_off_claims";
    public const string CheckWrittenOffResolved = "written_off_resolved";
    public const string CheckUngroupedPayers = "ungrouped_payers";
    public const string CheckModeGroups = "mode_payer_groups";
    public const string CheckModeLines = "mode_priced_lines";
    public const string CheckModeNoPayment = "mode_no_payment";
    public const string CheckWorkStatusRules = "work_status_rules";
    public const string CheckNotCredentialed = "not_credentialed_claims";

    /// <summary>expected_note values on claim rows (StdClaim.ExpectedNote).</summary>
    public const string NoteWrittenOff = "Written off";
    public const string NoteNoPaymentHistory = "No payment history";
    public const string NotePartlyPriced = "Partly priced";
    public const string NoReasonGiven = "(no reason given)";

    private const int TopN = 15;

    /// <param name="claims">Claim rows, latest first: when a ClaimID repeats, the first row is kept.</param>
    /// <param name="lines">Line rows, any order.</param>
    /// <param name="feeSchedule">CPT / HCPCS (upper case) → rate.</param>
    /// <param name="isArwbLab">The lab database has dbo.ARWB_Claim (only reported; the queue on each claim decides).</param>
    /// <param name="groups">Payer groups (payer_group_mode); null = every payer in "Other Payers".</param>
    /// <param name="today">Dates after this are ignored for the default as-of date; null = today.</param>
    public static SourceLoad Map(IEnumerable<SourceClaim> claims, IEnumerable<SourceLine> lines,
        IReadOnlyDictionary<string, decimal> feeSchedule, LabForecastConfig cfg, bool isArwbLab, PayerGroupMap? groups = null,
        DateOnly? today = null)
    {
        var notAfter = today ?? DateOnly.FromDateTime(DateTime.Today);
        var fees = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in feeSchedule) fees[k.Trim()] = (double)v;
        var categoryMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in cfg.TestCategoryMap) categoryMap[DateUtil.CollapseSpaces(k)] = v;
        var workMap = new HashSet<string>(cfg.WorkStatusMap.Keys.Select(k => k.ToLowerInvariant()), StringComparer.Ordinal);
        var denialLookup = DenialCodes.BuildLookup(cfg.DenialCodeWorkStatus);

        // ---- claims (first row per ClaimID wins)
        var kept = new List<SourceClaim>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        int claimRows = 0, duplicates = 0;
        foreach (var c in claims)
        {
            claimRows++;
            var id = c.ClaimId?.Trim() ?? "";
            if (id.Length > 0)
            {
                if (index.ContainsKey(id)) { duplicates++; continue; }
                index[id] = kept.Count;
            }
            kept.Add(c);
        }

        // ---- per claim: payer group, dates, written off (claim-level Status / Claim Status)
        var method = cfg.ExpectedAmountMethodOrDefault;
        bool historical = method == LabForecastConfig.ExpectedHistoricalMode;
        bool groupMode = method == LabForecastConfig.ExpectedPayerGroupMode;
        bool panelMode = method == LabForecastConfig.ExpectedGroupPanelMode;
        groups ??= PayerGroupMap.Empty;
        var writeOff = new HashSet<string>((cfg.WriteOffStatuses ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
        bool woByReason = cfg.WriteOffByReason == true;
        var rules = (cfg.WorkStatusRules ?? []).Where(r => r is not null).ToList();
        var notCredentialed = cfg.NotCredentialedKeys;
        var typeMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in cfg.PayerTypeMap) typeMap[k.ToLowerInvariant()] = v;
        var facts = panelMode ? new GroupPanelModes.ClaimFacts[kept.Count] : null;
        var alias = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in cfg.PayerAlias) alias[k.ToLowerInvariant()] = v;
        var claimGroup = new string[kept.Count];
        var lookbackDate = new DateOnly?[kept.Count];
        var claimCheck = new DateOnly?[kept.Count];
        var claimWo = new bool[kept.Count];
        var ungrouped = new Counter();
        DateOnly? maxDos = null, maxCheck = null;
        for (int i = 0; i < kept.Count; i++)
        {
            var c = kept[i];
            var p = DateUtil.CollapseSpaces(c.PayerName);
            if (p.Length == 0) p = DateUtil.CollapseSpaces(c.PayerNameRaw);
            if (p.Length > 0) p = alias.GetValueOrDefault(p.ToLowerInvariant(), p);
            claimGroup[i] = groups.GroupOf(p);
            if (groupMode && p.Length > 0 && !groups.Contains(p)) ungrouped.Add(p);
            var dos = PayerGroupModes.ParseDate(c.DateOfService);
            claimCheck[i] = PayerGroupModes.ParseDate(c.CheckDate);
            // Dates after today (typos such as 12/31/2049) are ignored for the as-of date, as in ForecastEngine.LastDataDate.
            if (dos is { } dd && dd <= notAfter && (maxDos is null || dd > maxDos)) maxDos = dd;
            if (claimCheck[i] is { } cc0 && cc0 <= notAfter && (maxCheck is null || cc0 > maxCheck)) maxCheck = cc0;
            lookbackDate[i] = cfg.LookbackDateOrDefault == LabForecastConfig.LookbackIngested ? PayerGroupModes.ParseDate(c.IngestedOn) : dos;
            claimWo[i] = (writeOff.Count > 0 && (writeOff.Contains(c.Status?.Trim() ?? "") || writeOff.Contains(c.ClaimStatus?.Trim() ?? "")))
                || (woByReason && DateUtil.CollapseSpaces(c.WriteOffReason).Length > 0);
            if (facts is not null)
            {
                // The Standardiser's rules: a claim with no payer or no readable DOS is dropped; the payer type
                // comes from payer_type_map by payer, else by raw type; case-only spellings are one payer.
                var billedOn = PayerGroupModes.ParseDate(c.FirstBilledDate);
                var key = p.ToLowerInvariant();
                facts[i] = new GroupPanelModes.ClaimFacts(
                    Valid: p.Length > 0 && dos is not null, PayerKey: key, PayerName: p,
                    Insurance: PayerTypeOf(key, c.PayerType, typeMap) == "insurance",
                    Submitted: (c.FirstBilledDate?.Trim().Length ?? 0) > 0, Dos: dos, Billed: billedOn,
                    InsPaid: Math.Max(Money(c.InsurancePayment) ?? 0, 0), CheckDate: claimCheck[i],
                    PanelKey: DateUtil.CollapseSpaces(c.PanelName).ToLowerInvariant(), NotCredentialed: notCredentialed.Contains(key));
            }
        }

        var lineList = lines as IReadOnlyList<SourceLine> ?? lines.ToList();

        // ---- lines written off (line Status in the list, nothing paid) and paid, per claim
        var paidLines = new int[kept.Count];
        var woLines = new int[kept.Count];
        if (writeOff.Count > 0)
            foreach (var l in lineList)
            {
                if (!index.TryGetValue(l.ClaimId?.Trim() ?? "", out var ci)) continue;
                bool paid = Money(l.InsurancePayment) is > 0;
                if (paid) paidLines[ci]++;
                else if (writeOff.Contains(l.Status?.Trim() ?? "")) woLines[ci]++;
            }
        var anyWo = new bool[kept.Count];
        for (int i = 0; i < kept.Count; i++) anyWo[i] = claimWo[i] || woLines[i] > 0;

        // ---- lines: price, sum per claim
        DateOnly asOf = cfg.AsOfDate() ?? (maxDos is null ? maxCheck : maxCheck is null ? maxDos : maxDos > maxCheck ? maxDos : maxCheck)
            ?? DateOnly.FromDateTime(DateTime.Today);
        var modes = historical ? PaidModes.Build(lineList, kept, index, cfg) : null;
        var groupModes = groupMode
            ? PayerGroupModes.Build(lineList, index, claimGroup, lookbackDate, claimCheck, asOf, cfg.LookbackWeeksOrDefault, cfg.MinPaymentsOrDefault)
            : null;
        ForecastParams modelParams;
        try { modelParams = cfg.ResolveParams(); }
        catch (FormatException) { modelParams = new ForecastParams(); }   // Validate reports it; price with the defaults
        var panelModes = facts is not null
            ? GroupPanelModes.Build(facts, lineList, index, modelParams, asOf, cfg.LookbackMonthsOrDefault)
            : null;
        var noHistoryCpts = new Counter();
        int noHistoryLines = 0, woLineRows = 0, modeLines = 0;
        var expected = new double[kept.Count];
        var priced = new int[kept.Count];
        var lineCount = new int[kept.Count];
        var lineRows = new List<IReadOnlyDictionary<string, string?>>();
        var unpricedCpts = new Counter();
        var orphanClaims = new Counter();
        var bySource = new int[6];   // ExpectedSource order
        var feeOnlyCpts = new Counter();
        int lineTotal = 0, unpricedLines = 0, orphanLines = 0;
        double unpricedCharge = 0;
        foreach (var l in lineList)
        {
            lineTotal++;
            var id = l.ClaimId?.Trim() ?? "";
            var cpt = DateUtil.CollapseSpaces(l.CptCode).ToUpperInvariant();
            double units = Money(l.Units) is { } u && u != 0 ? u : 1.0;   // ARWB: COALESCE(NULLIF(Units, 0), 1)
            double? lineExpected = null;
            bool known = index.TryGetValue(id, out var li);
            if (panelModes is not null)
            {
                // Written-off claims are priced too: they stay in the payment history.
                if (known && cpt.Length > 0 && panelModes.LineAmount(li, cpt) is { } a)
                {
                    lineExpected = a;
                    modeLines++;
                }
                else
                {
                    lineExpected = 0;
                    noHistoryLines++;
                    noHistoryCpts.Add(cpt.Length > 0 ? cpt : CashForecastConstants.NotSet);
                }
            }
            else if (known && anyWo[li])
            {
                lineExpected = 0;   // written off: no expected payment
                woLineRows++;
            }
            else if (groupModes is not null)
            {
                var g = known ? claimGroup[li] : PayerGroupMap.OtherPayers;
                if (cpt.Length > 0 && groupModes.Find(g, cpt) is { } gm)
                {
                    lineExpected = gm.PerUnit * units;
                    bySource[(int)gm.Source]++;
                }
                else
                {
                    noHistoryLines++;
                    noHistoryCpts.Add(cpt.Length > 0 ? cpt : CashForecastConstants.NotSet);
                }
            }
            else
            {
                if (modes is not null && cpt.Length > 0 && known && modes.Find(li, cpt) is { } m)
                {
                    lineExpected = m.PerUnit * units;
                    bySource[(int)m.Source]++;
                }
                else if (cpt.Length > 0 && fees.TryGetValue(cpt, out var rate))
                {
                    lineExpected = rate * units;
                    bySource[(int)ExpectedSource.FeeSchedule]++;
                    if (modes is not null) feeOnlyCpts.Add(cpt);
                }
                if (lineExpected is null)
                {
                    unpricedLines++;
                    unpricedCpts.Add(cpt.Length > 0 ? cpt : CashForecastConstants.NotSet);
                    unpricedCharge += Money(l.ChargeAmount) ?? 0;
                }
            }

            if (index.TryGetValue(id, out var ci))
            {
                lineCount[ci]++;
                if (panelModes is not null)
                {
                    if (lineExpected is { } e && e > 0) { expected[ci] += e; priced[ci]++; }
                }
                else if (lineExpected is { } e && !anyWo[ci]) { expected[ci] += e; priced[ci]++; }
            }
            else
            {
                orphanLines++;
                orphanClaims.Add(id.Length > 0 ? id : CashForecastConstants.NotSet);
            }

            lineRows.Add(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["claim_id"] = id,
                ["cpt"] = cpt,
                ["units"] = Num(units),
                ["expected_amount"] = Num(lineExpected ?? 0.0),
                ["paid_amount"] = MoneyText(l.InsurancePayment),
            });
        }

        // ---- claims → engine rows
        var claimOut = new List<IReadOnlyDictionary<string, string?>>(kept.Count);
        var statuses = new Counter(); var payerTypes = new Counter(); var payers = new Counter();
        var queues = new Counter(); var denialCodes = new Counter(); var noCategory = new Counter();
        var noPanelType = new Counter(); var panelTypes = new Counter();
        var unmappedQueues = new Counter(); var unmappedDenials = new Counter(); var badDates = new Counter();
        var writtenOff = new Counter(); var resolvedAs = new Counter(); var billingStatuses = new Counter();
        var ruleHits = new Counter(); var notCredentialedClaims = new Counter();
        int fromArwb = 0, fromDenial = 0, noPricedLines = 0, noLines = 0, noHistoryClaims = 0, partlyPricedClaims = 0;
        DateOnly? firstDos = null, lastDos = null, lastCheck = null;
        var unmappedScratch = new List<DenialCodeParts>();

        for (int i = 0; i < kept.Count; i++)
        {
            var c = kept[i];
            var payer = DateUtil.CollapseSpaces(c.PayerName);
            if (payer.Length == 0) payer = DateUtil.CollapseSpaces(c.PayerNameRaw);

            var dos = Date(c.DateOfService, "DateofService", badDates);
            var billed = Date(c.FirstBilledDate, "FirstBilledDate", badDates);
            var check = Date(c.CheckDate, "CheckDate", badDates);
            if (DateUtil.TryParse(dos, out var dd) && dd is { } dosDate)
            {
                if (firstDos is null || dosDate < firstDos) firstDos = dosDate;
                if (lastDos is null || dosDate > lastDos) lastDos = dosDate;
            }
            if (DateUtil.TryParse(check, out var cd) && cd is { } checkDate && (lastCheck is null || checkDate > lastCheck))
                lastCheck = checkDate;

            // Test category: PanelType, else test_category_map on the panel name, else blank ("All").
            var panel = DateUtil.CollapseSpaces(c.PanelName);
            var category = DateUtil.CollapseSpaces(c.PanelType);
            if (category.Length > 0) panelTypes.Add(category);
            else noPanelType.Add(panel.Length > 0 ? panel : CashForecastConstants.NotSet);
            if (category.Length == 0 && panel.Length > 0 && categoryMap.TryGetValue(panel, out var mapped)) category = mapped;
            if (category.Length == 0 && cfg.TestCategoryFromPanel == true) category = panel;
            if (category.Length == 0) noCategory.Add(panel.Length > 0 ? panel : CashForecastConstants.NotSet);

            // work_status: work_status_rules on the billing Status (when configured, they replace the rest);
            // else AR Workbench queue → denial codes → NONE.
            string workStatus = "";
            var queue = c.ArwbQueue?.Trim();
            if (rules.Count > 0)
            {
                var hit = rules.FirstOrDefault(r => r.IsMatch(c.Status, c.ClaimStatus));
                workStatus = hit?.WorkStatus ?? "NONE";
                ruleHits.Add(hit is null ? "NONE (no rule matched)" : $"{workStatus}: {hit.FieldOrDefault} {hit.MatchOrDefault} \"{DateUtil.CollapseSpaces(hit.Value)}\"");
            }
            else if (!string.IsNullOrEmpty(queue))
            {
                workStatus = ArwbPrefix + queue;
                fromArwb++;
                queues.Add(workStatus);
                if (!workMap.Contains(workStatus.ToLowerInvariant())) unmappedQueues.Add(workStatus);
            }
            else
            {
                var codes = DenialCodes.Split(c.DenialCode);
                unmappedScratch.Clear();
                if (DenialCodes.Resolve(codes, denialLookup, unmappedScratch) is { } ws)
                {
                    workStatus = ws;
                    fromDenial++;
                    foreach (var code in codes) denialCodes.Add(code.ToString());
                    foreach (var code in unmappedScratch) unmappedDenials.Add(code.ToString());
                }
            }

            if (lineCount[i] == 0) noLines++;
            else if (priced[i] == 0 && !anyWo[i]) noPricedLines++;

            // Written off (claim Status / Claim Status in the list, or a line written off): no expected payment.
            // Every line paid or written off (or the claim itself written off) = resolved: PAID when anything
            // was paid, else ADJUSTED. Otherwise the claim keeps its status, still with no expected payment.
            string note = "", woReason = "", statusOverride = "";
            bool insPaid = Money(c.InsurancePayment) is > 0;
            if (panelMode)
            {
                // The reporting team's rules: a claim with an insurance payment is finished, even when the check
                // is dated after the as-of date (the engine still counts that payment as later in the history).
                // A written-off claim keeps its amount and status; the engine excludes it while unpaid.
                if (insPaid) statusOverride = "PAID";
                if (anyWo[i])
                {
                    note = NoteWrittenOff;
                    woReason = DateUtil.CollapseSpaces(c.WriteOffReason);
                    if (woReason.Length == 0) woReason = NoReasonGiven;
                    writtenOff.Add(woReason);
                    resolvedAs.Add(insPaid ? "paid (finished)" : "unpaid: Excluded: written off");
                }
                else if (lineCount[i] > 0 && priced[i] < lineCount[i])
                {
                    note = priced[i] == 0 ? NoteNoPaymentHistory : NotePartlyPriced;
                    if (priced[i] == 0) noHistoryClaims++; else partlyPricedClaims++;
                }
                if (facts![i].NotCredentialed) notCredentialedClaims.Add(facts[i].PayerName);
            }
            else if (anyWo[i])
            {
                note = NoteWrittenOff;
                woReason = DateUtil.CollapseSpaces(c.WriteOffReason);
                if (woReason.Length == 0) woReason = NoReasonGiven;
                expected[i] = 0;
                writtenOff.Add(woReason);
                bool resolved = claimWo[i] || (lineCount[i] > 0 && paidLines[i] + woLines[i] == lineCount[i]);
                if (resolved)
                {
                    statusOverride = Money(c.InsurancePayment) is > 0 || paidLines[i] > 0 ? "PAID" : "ADJUSTED";
                    resolvedAs.Add(statusOverride);
                }
                else resolvedAs.Add("still open (lines not all paid or written off)");
            }
            else if (groupMode && lineCount[i] > 0 && priced[i] < lineCount[i])
            {
                note = priced[i] == 0 ? NoteNoPaymentHistory : NotePartlyPriced;
                if (priced[i] == 0) noHistoryClaims++; else partlyPricedClaims++;
            }

            var billingStatus = c.Status?.Trim() ?? "";
            if (billingStatus.Length > 0) billingStatuses.Add(billingStatus);
            var status = c.ClaimStatus?.Trim() ?? "";
            statuses.Add(status.Length > 0 ? status : CashForecastConstants.NotSet);
            var payerType = c.PayerType?.Trim() ?? "";
            payerTypes.Add(payerType.Length > 0 ? payerType : CashForecastConstants.NotSet);
            if (payer.Length > 0) payers.Add(payer);

            claimOut.Add(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["claim_id"] = c.ClaimId?.Trim(),
                ["payer"] = payer,
                ["payer_type"] = payerType,
                ["dos"] = dos,
                ["submitted"] = billed is { Length: > 0 } ? "Y" : "N",
                ["submitted_date"] = billed,
                ["status"] = status,
                ["expected_amount"] = Num(expected[i]),
                ["ins_paid"] = MoneyText(c.InsurancePayment),
                ["payment_date"] = check,
                ["test_category"] = category,
                ["work_status"] = workStatus,
                ["sales_rep"] = c.SalesRep,
                ["clinic"] = c.Clinic,
                ["referring_provider"] = c.ReferringProvider,
                ["panel"] = panel,
                ["status_override"] = statusOverride,
                ["expected_note"] = note,
                ["write_off_reason"] = woReason,
                ["payer_group"] = panelModes is not null ? panelModes.GroupName(i) : claimGroup[i],
                ["written_off"] = panelMode && anyWo[i] ? "Y" : "",
            });
        }

        var checks = new List<SourceCheck>
        {
            new(CheckClaims, "Claims read (ClaimLevelData)", claimRows, null, []),
            new(CheckDuplicateClaims, "Repeated ClaimID rows (latest kept)", duplicates, null, []),
            new(CheckLines, "Lines read (LineLevelData)", lineTotal, null, []),
            new(CheckUnpricedLines, historical
                    ? "CPT with no paid history and no fee-schedule rate (lines; amount = their charge)"
                    : "CPT with no fee-schedule rate (lines; amount = their charge)",
                unpricedLines, Round(unpricedCharge), unpricedCpts.Top(TopN)),
            new(CheckClaimsNoPricedLines, "Claims whose lines are all unpriced (expected amount 0)", noPricedLines, null, []),
            new(CheckClaimsNoLines, "Claims with no lines (expected amount 0)", noLines, null, []),
            new(CheckOrphanLines, "Lines for a ClaimID not in ClaimLevelData", orphanLines, null, orphanClaims.Top(TopN)),
            new(CheckWorkStatusArwb, "Work status from the AR Workbench queue", fromArwb, null, queues.Top(TopN)),
            new(CheckWorkStatusDenial, "Work status from denial codes (not in an AR Workbench queue)", fromDenial, null, []),
            new(CheckUnmappedArwbQueues, "AR Workbench queues not in work_status_map (claims)", unmappedQueues.Total, null, unmappedQueues.Top(TopN)),
            new(CheckUnmappedDenialCodes, "Denial codes not in denial_code_work_status (treated as DENIAL_WORKING)", unmappedDenials.Total, null, unmappedDenials.Top(TopN)),
            new(CheckNoTestCategory, "Claims with no test category (PanelType blank, panel not mapped)", noCategory.Total, null, noCategory.Top(TopN)),
            new(CheckUnreadableDates, "Dates that could not be read (passed through; the engine counts them)", badDates.Total, null, badDates.Top(TopN)),
        };
        if (historical)
        {
            int min = cfg.ModeMinPaidLines;
            checks.Add(new(CheckExpectedModePayerPanel, $"Lines priced at the most frequent paid amount for their payer + panel + CPT (≥ {min} paid lines)", bySource[(int)ExpectedSource.PayerPanel], null, []));
            checks.Add(new(CheckExpectedModePayer, "Lines priced at the most frequent paid amount for their payer + CPT (too few for payer + panel)", bySource[(int)ExpectedSource.Payer], null, []));
            checks.Add(new(CheckExpectedModeCpt, "Lines priced at the most frequent paid amount for the CPT, all payers (too few for the payer)", bySource[(int)ExpectedSource.Cpt], null, []));
            checks.Add(new(CheckExpectedFeeSchedule, $"Lines priced from the fee schedule (fewer than {min} paid lines for the CPT)", bySource[(int)ExpectedSource.FeeSchedule], null, feeOnlyCpts.Top(TopN)));
        }
        if (groupModes is not null)
        {
            int min = cfg.MinPaymentsOrDefault;
            checks.Add(new(CheckLookbackPayments,
                $"Payments learned from: paid lines with {(cfg.LookbackDateOrDefault == LabForecastConfig.LookbackIngested ? "claim load date" : "date of service")} {DateUtil.Iso(groupModes.From.AddDays(1))} to {DateUtil.Iso(groupModes.To)} ({cfg.LookbackWeeksOrDefault} weeks)",
                groupModes.PaymentsInWindow, null, []));
            checks.Add(new(CheckExpectedPayerGroup, $"Lines priced at their payer group's most frequent amount for the CPT (≥ {min} payments)", bySource[(int)ExpectedSource.PayerGroup], null, []));
            checks.Add(new(CheckExpectedOtherPayers, $"Lines priced at \"{PayerGroupMap.OtherPayers}\" for the CPT (their group had fewer than {min})", bySource[(int)ExpectedSource.OtherPayers], null, []));
            checks.Add(new(CheckNoExpectedPayment, $"Lines with no expected payment (fewer than {min} payments for the CPT, \"{PayerGroupMap.OtherPayers}\" too)", noHistoryLines, null, noHistoryCpts.Top(TopN)));
            checks.Add(new(CheckClaimsNoPaymentHistory, $"Claims with no expected payment: \"{NoteNoPaymentHistory}\"", noHistoryClaims, null, []));
            checks.Add(new(CheckClaimsPartlyPriced, $"Claims with some lines priced: \"{NotePartlyPriced}\" (expected = the priced lines)", partlyPricedClaims, null, []));
            checks.Add(new(CheckUngroupedPayers, $"Payers not in a payer group (treated as \"{PayerGroupMap.OtherPayers}\"; claims)", ungrouped.Total, null, ungrouped.Top(TopN)));
        }
        if (panelModes is not null)
        {
            var pm = panelModes;
            checks.Add(new(CheckLookbackPayments,
                $"Payments learned from: lines paid above 0 with date of service {DateUtil.Iso(pm.From)} to {DateUtil.Iso(pm.AsOf)} ({cfg.LookbackMonthsOrDefault} months) and a check date on or before {DateUtil.Iso(pm.AsOf)}",
                pm.PaymentsInWindow, null, []));
            checks.Add(new(CheckModeGroups, $"Payers with their own group ({modelParams.MinClaimsOwnPattern:0} or more history claims; the rest are \"{CashForecastConstants.Pooled}\")",
                pm.OwnGroups.Count, null, pm.OwnGroups.Take(TopN).Select(g => new KeyValuePair<string, int>(g, 1)).ToList()));
            checks.Add(new(CheckModeLines, "Lines priced at the most frequent payment for their payer group + panel + CPT", modeLines, null, []));
            checks.Add(new(CheckModeNoPayment, "Lines with no payment to learn from (expected 0 for the line)", noHistoryLines, null, noHistoryCpts.Top(TopN)));
            checks.Add(new(CheckClaimsNoPaymentHistory, $"Claims with no expected payment: \"{NoteNoPaymentHistory}\"", noHistoryClaims, null, []));
            checks.Add(new(CheckClaimsPartlyPriced, $"Claims with some lines at 0: \"{NotePartlyPriced}\"", partlyPricedClaims, null, []));
            if (notCredentialed.Count > 0)
                checks.Add(new(CheckNotCredentialed, "Claims of not-credentialed payers (left out of the forecast and the history)", notCredentialedClaims.Total, null, notCredentialedClaims.Top(TopN)));
        }
        if (rules.Count > 0)
            checks.Add(new(CheckWorkStatusRules, "Work status from work_status_rules (billing Status / ClaimStatus; claims by rule)", ruleHits.Total, null, ruleHits.Top(TopN)));
        if (writeOff.Count > 0 || woByReason)
        {
            checks.Add(new(CheckWrittenOff, panelMode
                ? "Claims written off: kept in the payment history, excluded from the forecast (by write-off reason)"
                : "Claims written off: no expected payment (by write-off reason)", writtenOff.Total, null, writtenOff.Top(TopN)));
            checks.Add(new(CheckWrittenOffResolved, "Written-off claims, by what they became", resolvedAs.Total, null, resolvedAs.Top(TopN)));
        }

        var profile = new SourceProfile(statuses.Dict(), payerTypes.Dict(), payers.Dict(), queues.Dict(), denialCodes.Dict(),
            noPanelType.Dict(), panelTypes.Dict(), firstDos, lastDos, lastCheck) { BillingStatuses = billingStatuses.Dict() };
        return new SourceLoad(claimOut, lineRows, checks, profile, isArwbLab);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The Standardiser's payer type: payer_type_map by payer (lower case), else by raw type, else the raw type; unknown = insurance.</summary>
    private static string PayerTypeOf(string payerKey, string? rawType, IReadOnlyDictionary<string, string> typeMap)
    {
        var raw = (rawType ?? "").Trim();
        var t = typeMap.TryGetValue(payerKey, out var byPayer) ? byPayer
              : typeMap.TryGetValue(raw.ToLowerInvariant(), out var byType) ? byType
              : raw.Length > 0 ? raw.ToLowerInvariant() : "insurance";
        return CashForecastConstants.PayerTypes.Contains(t) ? t : "insurance";
    }

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-ddTHH:mm:ss", "yyyyMMdd",
        "M/d/yyyy h:mm:ss tt", "M/d/yyyy H:mm:ss", "M/d/yyyy H:mm", "M-d-yyyy", "MM-dd-yyyy",
        "d-MMM-yyyy", "dd-MMM-yyyy", "d-MMM-yy", "MMM d yyyy", "MMM d, yyyy", "d MMM yyyy",
    ];

    /// <summary>
    /// The date as yyyy-MM-dd when it can be read; blank stays blank; anything else is passed through
    /// unchanged (and counted) so the engine applies its own rule for an unreadable date.
    /// </summary>
    internal static string? Date(string? raw, string column, Counter bad)
    {
        if (raw is null) return null;
        var s = raw.Trim();
        if (s.Length == 0) return "";
        if (DateUtil.TryParse(s, out var d) && d is { } v) return DateUtil.Iso(v);
        if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt))
            return DateUtil.Iso(DateOnly.FromDateTime(dt));
        bad.Add(column);
        return raw;
    }

    /// <summary>A money or number text ("$1,234.50", "(12.00)", "1.00") as a double; null when blank or not a number.</summary>
    internal static double? Money(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = new string(raw.Where(ch => ch != '$' && ch != ',' && !char.IsWhiteSpace(ch)).ToArray());
        bool negative = s.StartsWith('(') && s.EndsWith(')');
        if (negative) s = s[1..^1];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (negative ? -v : v) : null;
    }

    /// <summary>Money text as a plain number when it can be read, otherwise as written (the engine counts it).</summary>
    private static string? MoneyText(string? raw) => Money(raw) is { } v ? Num(v) : raw;

    private static string Num(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static double Round(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    internal sealed class Counter
    {
        private readonly Dictionary<string, int> _d = new(StringComparer.Ordinal);
        public int Total { get; private set; }
        public void Add(string key) { _d[key] = _d.GetValueOrDefault(key) + 1; Total++; }
        public IReadOnlyList<KeyValuePair<string, int>> Top(int n) =>
            _d.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(n).ToList();
        public IReadOnlyDictionary<string, int> Dict() =>
            _d.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
              .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }
}
