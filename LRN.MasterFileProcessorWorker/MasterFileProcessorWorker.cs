using LRN.MasterFileProcessorWorker.BulkLoad;
using LRN.MasterFileProcessorWorker.ExcelValidation;
using LRN.MasterFileProcessorWorker.Logging;
using LRN.MasterFileProcessorWorker.Notifications;
using LRN.MasterFileProcessorWorker.Security;
using LRN.MasterFileProcessorWorker.SharePoint;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using static LRN.MasterFileProcessorWorker.SharePoint.SharePointDownloader;

public sealed class MasterFileProcessorWorker : BackgroundService
{
	private sealed class OutputUploadResult
	{
		public string Summary { get; set; } = "SKIPPED";
		public SharePointPublishedFile? ClaimFile { get; set; }
		public SharePointPublishedFile? LineFile { get; set; }
	}

	private readonly ILogger<MasterFileProcessorWorker> _logger;   // console/eventlog
	private readonly ILoggerService _fileLog;                      // log4net file (only what we write)
	private readonly ImportOptions _opt;
	private readonly SharePointDownloader _sp;
	private readonly MasterFileProcessorFileStatusStore _status;
	private readonly IExcelSchemaValidator _schemaValidator;
	private readonly IColumnSchemaLoader _schemaLoader;
	private readonly IProcessLogService _processLog;
	private readonly ITeamsNotifier _teamsNotifier;
	private readonly ModeMedianReportPublisher _modeMedianPublisher;
	private readonly LabInsuranceMasterRepository _labInsuranceMaster;
	private readonly IConfiguration _configuration;
	private readonly LineClaimImportOptions _lineClaimOptions;
	private readonly LabRegistry _labRegistry;
	private readonly LineClaimImportService _lineClaimImport;
	private readonly LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader _labDbReader;
	private readonly LRN.MasterFileProcessorWorker.Database.LabSourceRunGate _labRunGate;
	private readonly ReportRunIdInfoLogger _runInfo;
	private readonly ReportsWorkflowTrackerRepository _workflowTracker;
	private readonly LRN.MasterFileProcessorWorker.ProcessLogging.RerunRequestStore _rerunRequests;
	private readonly LRN.MasterFileProcessorWorker.ProcessLogging.MasterFileUploadStore _uploads;
	private readonly LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncService _arWorkbenchSync;
	private readonly LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotService _masterDataSnapshot;
	private readonly TempFileJanitor _tempFiles;
	private readonly LRN.MasterFileProcessorWorker.Database.LabActivationReader _labActivation;
	private readonly LRN.MasterFileProcessorWorker.Database.LabMappingFileSync _mappingSync;

	private ColumnSchema? _commonLineSchema;
	private ColumnSchema? _commonClaimSchema;

	private Dictionary<string, StandardCsvExporter.InsuranceMasterEntry>? _insuranceMaster;

	public MasterFileProcessorWorker(
		ILogger<MasterFileProcessorWorker> logger,
		ILoggerService fileLog,
		IOptions<ImportOptions> options,
		SharePointDownloader sp,
		MasterFileProcessorFileStatusStore status,
		IExcelSchemaValidator schemaValidator,
		IColumnSchemaLoader schemaLoader,
		IProcessLogService processLog,
		ITeamsNotifier teamsNotifier,
		ModeMedianReportPublisher modeMedianPublisher,
		LabInsuranceMasterRepository labInsuranceMaster,
		IConfiguration configuration,
		IOptions<LineClaimImportOptions> lineClaimOptions,
		LabRegistry labRegistry,
		LineClaimImportService lineClaimImport,
		LRN.MasterFileProcessorWorker.Database.LabDatabaseMasterReader labDbReader,
		LRN.MasterFileProcessorWorker.Database.LabSourceRunGate labRunGate,
		ReportRunIdInfoLogger runInfo,
		ReportsWorkflowTrackerRepository workflowTracker,
		LRN.MasterFileProcessorWorker.ProcessLogging.RerunRequestStore rerunRequests,
		LRN.MasterFileProcessorWorker.ProcessLogging.MasterFileUploadStore uploads,
		LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncService arWorkbenchSync,
		LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotService masterDataSnapshot,
		TempFileJanitor tempFiles,
		LRN.MasterFileProcessorWorker.Database.LabActivationReader labActivation,
		LRN.MasterFileProcessorWorker.Database.LabMappingFileSync mappingSync)
	{
		_mappingSync = mappingSync;
		_labActivation = labActivation;
		_logger = logger;
		_fileLog = fileLog;
		_opt = options.Value;
		_sp = sp;
		_status = status;
		_schemaValidator = schemaValidator;
		_schemaLoader = schemaLoader;
		_processLog = processLog;
		_teamsNotifier = teamsNotifier;
		_modeMedianPublisher = modeMedianPublisher;
		_labInsuranceMaster = labInsuranceMaster;
		_configuration = configuration;
		_lineClaimOptions = lineClaimOptions.Value;
		_labRegistry = labRegistry;
		_lineClaimImport = lineClaimImport;
		_labDbReader = labDbReader;
		_labRunGate = labRunGate;
		_runInfo = runInfo;
		_workflowTracker = workflowTracker;
		_rerunRequests = rerunRequests;
		_uploads = uploads;
		_arWorkbenchSync = arWorkbenchSync;
		_masterDataSnapshot = masterDataSnapshot;
		_tempFiles = tempFiles;
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		EnsureFolders();

		_logger.LogInformation("Worker started. SharePoint.Enabled={Enabled}", _opt.SharePoint.Enabled);
		_fileLog.Info($"Worker started. SharePoint.Enabled={_opt.SharePoint.Enabled}");

		////await TrySendTeamNotificationAsync("Test : Master File Processor", string.Join(Environment.NewLine, "Message : This is test"), stoppingToken);

		// Anything this host had Claimed is not running any more - the process just started. Left as
		// it was, it would block every future re-run request for those labs.
		await _rerunRequests.ReleaseAbandonedClaimsAsync(stoppingToken);

		var nextScheduledPassUtc = DateTime.UtcNow;

		while (!stoppingToken.IsCancellationRequested)
		{
			// Before the next scheduled pass is due, a pass only runs because a re-run is waiting,
			// and then it touches only the requested labs - asking to re-run one lab must not start
			// the whole schedule for every other lab ahead of it.
			var rerunOnly = DateTime.UtcNow < nextScheduledPassUtc;

			try
			{
				if (_opt.SharePoint.Enabled)
				{
					await ProcessSharePointOnceAsync(stoppingToken, rerunOnly);
				}
				else
				{
					_logger.LogWarning("SharePoint is disabled. Nothing to do.");
					_fileLog.Warn("SharePoint is disabled. Nothing to do.");
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				// graceful shutdown
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Top-level worker loop error.");
				_fileLog.Error("Top-level worker loop error.", ex);
			}

			if (!rerunOnly)
				nextScheduledPassUtc = DateTime.UtcNow.AddSeconds(Math.Max(10, _opt.PollSeconds));

			try
			{
				await WaitForNextPassAsync(nextScheduledPassUtc, stoppingToken);
			}
			catch (OperationCanceledException) { }
		}
	}

	/// <summary>
	/// Sleeps until the next scheduled pass is due, but returns early as soon as a re-run request
	/// for one of this instance's labs is waiting. The queue is checked first, so a request that
	/// arrived while a long pass was running starts the moment that pass ends.
	/// </summary>
	private async Task WaitForNextPassAsync(DateTime nextScheduledPassUtc, CancellationToken ct)
	{
		var labIds = ConfiguredLabIds();
		var slice = TimeSpan.FromSeconds(Math.Max(10, _opt.RerunCheckSeconds));

		while (!ct.IsCancellationRequested)
		{
			if (_opt.SharePoint.Enabled && await _rerunRequests.HasPendingAsync(labIds, ct))
			{
				_logger.LogInformation("Re-run request waiting; starting a re-run pass now.");
				_fileLog.Info("Re-run request waiting; starting a re-run pass now.");
				return;
			}

			var remaining = nextScheduledPassUtc - DateTime.UtcNow;
			if (remaining <= TimeSpan.Zero) return;

			await Task.Delay(remaining < slice ? remaining : slice, ct);
		}
	}

	private int[] ConfiguredLabIds() => _opt.Labs.Select(l => l.LabId).Distinct().ToArray();

	private void EnsureFolders()
	{
		if (string.IsNullOrWhiteSpace(_opt.WatchFolder))
			_opt.WatchFolder = Path.Combine(AppContext.BaseDirectory, "LRN-Input");

		if (string.IsNullOrWhiteSpace(_opt.ErrorFolder))
			_opt.ErrorFolder = Path.Combine(AppContext.BaseDirectory, "error");

		if (string.IsNullOrWhiteSpace(_opt.ReportOutputsRoot))
			_opt.ReportOutputsRoot = Path.Combine(AppContext.BaseDirectory, "LabReportOutputs");

		Directory.CreateDirectory(_opt.WatchFolder);
		//Directory.CreateDirectory(_opt.ErrorFolder);
		Directory.CreateDirectory(_opt.ReportOutputsRoot);
		Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "logs"));
	}

	/// <param name="rerunOnly">
	/// True between scheduled passes: only labs with a claimed re-run request are processed, and the
	/// pass ends immediately when nothing was claimed.
	/// </param>
	private async Task ProcessSharePointOnceAsync(CancellationToken ct, bool rerunOnly = false)
	{
		// Claimed first, before any of the per-pass setup below, so a re-run-only pass with nothing
		// to do costs one query. Claimed once per pass and BEFORE the lab loop, so a request that
		// arrives mid-pass waits for the next one (seconds away now) rather than being half-applied
		// to a lab the loop has already passed. Only this instance's labs are claimed.
		var rerunByLab = new Dictionary<int, LRN.MasterFileProcessorWorker.ProcessLogging.RerunRequest>();

		foreach (var request in (await _rerunRequests.ClaimPendingAsync(ConfiguredLabIds(), ct)).OrderBy(r => r.RerunRequestId))
		{
			// Two requests for one lab (e.g. one from the Report Audit Log and one from the AR
			// Workbench) run once, as the newest. The older one is closed here; left in the dictionary
			// overwrite it would stay Claimed forever and block the lab.
			if (rerunByLab.TryGetValue(request.LabId, out var superseded))
			{
				await _rerunRequests.CompleteAsync(superseded.RerunRequestId, runId: null, resultStatus: "SKIPPED",
					message: $"Superseded by re-run request #{request.RerunRequestId} for the same lab, which ran instead.", ct);
				if (superseded.UploadId is long supersededUpload)
					await _uploads.PurgeContentAsync(supersededUpload, ct);
			}
			rerunByLab[request.LabId] = request;
		}

		// Requests for labs that no instance runs. Closed only after a long wait, because another
		// instance that does run the lab may simply be in the middle of a long pass.
		foreach (var orphanUpload in await _rerunRequests.CloseUnclaimedOrphansAsync(
					 ConfiguredLabIds(), TimeSpan.FromMinutes(Math.Max(30, _opt.RerunOrphanMinutes)), ct))
		{
			await _uploads.PurgeContentAsync(orphanUpload, ct);
		}

		if (rerunOnly && rerunByLab.Count == 0)
			return;

		if (rerunByLab.Count > 0)
		{
			var labsText = string.Join(", ", rerunByLab.Values.Select(r => $"{r.LabName ?? r.LabId.ToString(CultureInfo.InvariantCulture)} (request #{r.RerunRequestId}, by {r.RequestedBy})"));
			_logger.LogInformation("Re-run requested for: {Labs}. {Mode}", labsText, rerunOnly ? "Running only these labs now." : "Running with the scheduled pass.");
			_fileLog.Info($"Re-run requested for: {labsText}. {(rerunOnly ? "Running only these labs now." : "Running with the scheduled pass.")}");
		}

		var runLocalNow = DateTime.Now;

		// HIPAA MF-03: remove temp copies of lab data that an interrupted run left behind (hourly at most).
		_tempFiles.SweepIfDue();

		// Daily master processor log (local)
		var masterLogFolder = Path.Combine(_opt.ReportOutputsRoot, "Logs", "Master File Processor");

		// Load COMMON schemas once (used for standardized CSV output)
		_commonLineSchema ??= _schemaLoader.LoadFromFile(ResolvePath(_opt.CommonLineLevelSchemaJsonPath));
		_commonClaimSchema ??= _schemaLoader.LoadFromFile(ResolvePath(_opt.CommonClaimLevelSchemaJsonPath));

		// Load Insurance Master once (required for Global_Payer_ID and normalized PayerName)
		if (_insuranceMaster == null)
		{
			var configuredPath = ResolvePath(_opt.InsuranceMasterCsvPath); // keep same option name for now
			var insPath = InsuranceMasterExcelReader.ResolveLatestInsuranceMasterPath(configuredPath);

			if (!string.IsNullOrWhiteSpace(insPath))
			{
				_insuranceMaster = InsuranceMasterExcelReader.LoadInsuranceMasterFromExcel(insPath);

				_logger.LogInformation(
					"Loaded Insurance Master: {Count} payer rows from latest Excel file {Path}",
					_insuranceMaster.Count,
					insPath);

				_fileLog.Info($"Loaded Insurance Master: {_insuranceMaster.Count} payer rows from latest Excel file {insPath}");
			}
			else
			{
				_logger.LogWarning("Insurance master Excel file not found. Global_Payer_ID and PayerName normalization will be blank.");
				_fileLog.Warn("Insurance master Excel file not found. Global_Payer_ID and PayerName normalization will be blank.");

				_insuranceMaster = new Dictionary<string, StandardCsvExporter.InsuranceMasterEntry>(StringComparer.OrdinalIgnoreCase);
			}
		}

		// Resolve driveId once (needed for status log upload even when selected is null)
		string? siteDriveId = null;
		try
		{
			siteDriveId = await _sp.TryGetDriveIdAsync(ct);
		}
		catch (Exception ex)
		{
			_fileLog.Error("Failed to resolve SharePoint driveId.", ex);
		}

		// Labs switched off in LRN Metrics (Admin > Manage Labs, dbo.Labs.IsActive = 0). Read once
		// per pass, so enabling a lab again takes effect on the next pass without a restart.
		var inactiveLabs = await _labActivation.GetInactiveLabsAsync(ct);
		var skippedInactive = _opt.Labs.Where(l => inactiveLabs.ContainsKey(l.LabId)).Select(l => l.LabName).Distinct().ToList();
		if (skippedInactive.Count > 0 && !rerunOnly)
		{
			_logger.LogInformation("Inactive labs skipped this pass (Admin > Manage Labs): {Labs}", string.Join(", ", skippedInactive));
			_fileLog.Info($"Inactive labs skipped this pass (Admin > Manage Labs): {string.Join(", ", skippedInactive)}");
		}

		foreach (var lab in _opt.Labs)
		{
			ct.ThrowIfCancellationRequested();

			// A re-run asked for from the Report Audit Log screen, or null for the normal schedule.
			// The run log records WHO asked rather than the service account, so the audit trail on
			// the screen and the audit trail in LRN_Run_Log name the same person.
			rerunByLab.TryGetValue(lab.LabId, out var rerun);

			// A re-run-only pass leaves every other lab to the schedule.
			if (rerunOnly && rerun is null)
				continue;

			// The same LabId listed twice in Labs would run the request twice and complete it twice.
			// The first entry takes it; the request is removed so later entries run as scheduled.
			if (rerun is not null)
				rerunByLab.Remove(lab.LabId);

			// An inactive lab is not processed at all - no SharePoint lookup, no run log row, no
			// reports, no AR Workbench sync. A re-run asked for it is closed with the reason rather
			// than left Claimed, which would block the lab once it is enabled again.
			if (inactiveLabs.ContainsKey(lab.LabId))
			{
				if (rerun is not null)
				{
					await _rerunRequests.CompleteAsync(rerun.RerunRequestId, runId: null, resultStatus: "SKIPPED",
						message: $"{lab.LabName} is inactive. Enable it in LRN Metrics under Admin > Manage Labs, then request the re-run again.",
						ct);
					if (rerun.UploadId is long inactiveUpload)
						await _uploads.PurgeContentAsync(inactiveUpload, ct);
				}
				continue;
			}

			// A master file uploaded in the AR Workbench (standard template). It replaces the
			// SharePoint / lab-database read for this run only; every later step is unchanged.
			var uploadId = rerun?.UploadId;
			var fromUpload = uploadId is not null;

			// An upload-only lab has no SharePoint master folder, so the schedule has nothing to look
			// for. It is skipped without a run log: a SKIPPED row every
			// poll would be noise about a lab that is working as intended.
			if (lab.UsesUploadOnlySource && !fromUpload)
			{
				if (rerun is not null)
				{
					await _rerunRequests.CompleteAsync(rerun.RerunRequestId, runId: null, resultStatus: "SKIPPED",
						message: $"{lab.LabName} takes its master file by upload only (MasterDataSource \"Upload\"). Use Upload Master File in the AR Workbench.",
						ct);
				}
				continue;
			}

			// The data of an upload comes from the workbook even for a lab that normally reads its
			// own tables, so the lab-database gate and exports are off for that run.
			var useLabDatabase = lab.UsesLabDatabaseSource && !fromUpload;

			var triggerType = rerun is null ? "Schedule" : fromUpload ? "Upload" : "Rerun";
			var triggeredBy = rerun?.RequestedBy ?? Environment.UserName;

			// A scheduled pass looks the file up BEFORE a Run ID is taken. When this exact version
			// (same ETag) of the file has already failed validation, nothing about it has changed, so
			// running it again would only fail the same way: a new Run ID, run log rows and the same
			// Teams card every poll. It is skipped quietly instead, until the file is replaced on
			// SharePoint (new ETag) or someone asks for a re-run. The lookup is reused below.
			SharePointDownloader.LatestFileLookupResult? prefetchedLookup = null;
			if (rerun is null && !useLabDatabase)
			{
				try
				{
					prefetchedLookup = await _sp.TryGetLatestFileForLabAsync(lab, runLocalNow.Year, ct);
					var candidate = prefetchedLookup.File;
					if (candidate is not null)
					{
						var previous = await _status.GetStatusAsync(candidate.LabId, candidate.ItemId, candidate.ETagKey, ct);
						if (previous is { } prior && string.Equals(prior.Status, SchemaErrorStatus, StringComparison.OrdinalIgnoreCase))
						{
							var quietMsg = $"Lab {lab.LabId}: '{candidate.Name}' already failed validation and has not changed since; " +
								"skipped without a new run or alert. Replace the file on SharePoint or request a re-run.";
							_logger.LogInformation("{Message}", quietMsg);
							_fileLog.Info(quietMsg);
							continue;
						}
					}
				}
				catch (OperationCanceledException) when (ct.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					// The pre-check is only an optimisation: the run below repeats the lookup and logs
					// any failure against its own Run ID.
					prefetchedLookup = null;
					_fileLog.Warn($"Lab {lab.LabId}: pre-run file check failed, continuing with a normal run. {ex.Message}");
				}
			}

			// One unique RunID per lab-run: R<YYYYMMDD><SHORT><NNNN>, e.g. R20260803CRT0001
			// A re-run takes a NEW RunID rather than reusing the old one: the previous run's logs,
			// tracker rows and error entries stay exactly as they were, and the two runs can be
			// compared. Nothing about a re-run rewrites history.
			var runCtx = await _processLog.StartRunAsync(
				labId: lab.LabId,
				labName: lab.LabName,
				pipelineName: "LRN.MasterFileProcessor",
				triggerType: triggerType,
				triggeredBy: triggeredBy,
				ct: ct);

			var runRow = new RunLogRow
			{
				RunID = runCtx.RunId,
				LabName = lab.LabName,
				PipelineName = "LRN.MasterFileProcessor",
				TriggerType = triggerType,
				TriggeredBy = triggeredBy,
				StartTimeIST = runCtx.StartTimeIST,
				OverallStatus = "IN_PROGRESS",
				LatestMasterFileFound = "NO",
				MandatoryColumnCheck = "SKIPPED",
				SplitOutputWrittenToSharePoint = "SKIPPED",
				PayerPolicyValidationStatus = "PENDING",
				CodingValidationStatus = "PENDING",
				AveragesProcessStatus = "PENDING",
				OutputsCopiedToSharePoint = "PENDING",
				MasterSyncPerformed = "PENDING",
				TotalErrors = 0,
				TotalWarnings = 0
			};

			// Before anything reads the lab's schemas. An upload is read with the standard template instead.
			if (!fromUpload)
				await SyncLabMappingFilesAsync(lab, ct);

			SharePointDownloader.SelectedFile? selected = null;

			// What the status table said about this version of the file before this run overwrote it
			// with IN_PROGRESS. Lets the failure path tell a repeat of the last error from a new one.
			(string Status, string? StatusMessage)? previousFileStatus = null;
			int stepSeq = 0;
			StepLogRow? activeStep = null;
			ModeMedianReportPublisher.ModeMedianPublishResult? modeMedianPublishResult = null;

			// Declared out here so the finally below can remove it however this lab's run ends.
			// It holds only work-in-progress copies: everything worth keeping has already been moved
			// into the week folder by then.
			string? stagingFolder = null;

			// Working copies of the lab's claims that only this run needs: the workbook downloaded into
			// LRN-RAWFILE and its RAW CSV exports. Declared out here for the same reason (HIPAA MF-02/03).
			string? rawDownloadPath = null;
			string? lineRawPath = null;
			string? claimRawPath = null;

			// The upstream run that fills this lab's tables has to have finished, and its RunID has
			// to be one we have not already taken. Checked BEFORE the SharePoint lookup: there is
			// no point downloading a workbook for a lab whose data has not moved.
			string? sourceRunId = null;

			try
			{
				if (useLabDatabase)
				{
					// A re-run ignores the "already ingested" marker - that is the whole point of
					// asking for one - but NOT the readiness check. LIS, LINELEVEL and CLAIMLEVEL
					// must still all read Completed on the same RunID: re-running against tables a
					// half-finished upstream run is still writing would publish a torn week, and
					// nobody clicking a button in a browser is asking for that.
					var gate = await EvaluateLabDatabaseGateAsync(lab, ct, ignoreAlreadyIngested: rerun is not null);

					if (!gate.ShouldIngest)
					{
						_logger.LogInformation("Lab {LabId}: skipping - {Reason}", lab.LabId, gate.Reason);
						_fileLog.Info($"Lab {lab.LabId}: skipping - {gate.Reason}");

						runRow.OverallStatus = "SKIPPED";
						runRow.Notes = gate.Reason;
						await _processLog.CompleteRunAsync(runCtx, runRow, ct);
						continue;
					}

					sourceRunId = gate.RunId;

					_logger.LogInformation("Lab {LabId}: ingesting source run {RunId} - {Reason}",
						lab.LabId, sourceRunId, gate.Reason);
					_fileLog.Info($"Lab {lab.LabId}: ingesting source run {sourceRunId} - {gate.Reason}");
				}

				// STEP 10: Find latest eligible SharePoint file
				stepSeq = 10;
				var step10 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = fromUpload ? "Read Uploaded Master File" : "Find Latest Master File",
					StepCategory = "Ingestion",
					SourceSystem = fromUpload ? "AR Workbench Upload" : "SharePoint",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS"
				};
				activeStep = step10;
				await _processLog.StepStartAsync(runCtx, step10, ct);

				SharePointDownloader.LatestFileLookupResult? lookup = null;
				if (fromUpload)
				{
					var upload = await _uploads.GetAsync(uploadId!.Value, lab.LabId, ct);
					if (upload is null || !upload.ContentAvailable)
						throw new InvalidOperationException(upload is null
							? $"Uploaded master file #{uploadId} was not found for lab {lab.LabId}."
							: $"Uploaded master file #{uploadId} has no content any more (it was already processed). Upload the file again.");

					selected = BuildUploadedSelectedFile(lab, upload, siteDriveId);
				}
				else
				{
					lookup = prefetchedLookup ?? await _sp.TryGetLatestFileForLabAsync(lab, runLocalNow.Year, ct);
					selected = lookup.File;
				}

				// HIPAA MF-08: the file's name and path are copied into every log, every loaded row and
				// the local folders. One that carries a patient identifier is refused here, before any
				// of that, and the message never repeats it.
				var nameProblem = selected is null || !_configuration.GetValue("Security:RejectPhiInFileNames", true)
					? null
					: PhiFileNameGuard.FindIdentifier(selected.Name) ?? PhiFileNameGuard.FindIdentifier(selected.SharePointPath);

				if (nameProblem is not null)
				{
					var rejectMsg = fromUpload
						? $"Uploaded master file rejected: its name {nameProblem}, so it was not loaded. " +
						  $"Rename the file without patient identifiers and upload it again (upload #{uploadId})."
						: $"Master file rejected: its name or SharePoint path {nameProblem}, so it was not downloaded. " +
						  $"Rename it on SharePoint without patient identifiers; the next poll picks it up (SharePoint item {selected!.ItemId}).";

					step10.EndTimeIST = _processLog.NowIST();
					step10.Status = "FAILED";
					step10.ErrorCode = "PHI_IN_FILE_NAME";
					step10.ErrorMessage = rejectMsg;
					await _processLog.StepEndAsync(runCtx, step10, ct);
					activeStep = null;

					await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
					{
						Severity = "ERROR",
						StepName = step10.StepName,
						ErrorCode = "PHI_IN_FILE_NAME",
						ErrorSummary = rejectMsg,
						RecommendedAction = "Rename the file on SharePoint to the lab's usual name (lab, report and week only).",
						OwnerTeam = "LRN",
						Status = "OPEN"
					}, ct);
					runRow.TotalErrors += 1;

					runRow.OverallStatus = "FAILED";
					runRow.Notes = rejectMsg;
					await _processLog.CompleteRunAsync(runCtx, runRow, ct);

					_logger.LogWarning("Lab {LabId}: {Message}", lab.LabId, rejectMsg);
					_fileLog.Warn($"Lab {lab.LabId}: {rejectMsg}");
					await NotifyProcessingErrorAsync(lab, rejectMsg, null, null, ct);

					selected = null;
					continue;
				}

				step10.EndTimeIST = _processLog.NowIST();
				step10.Status = selected == null ? "SKIPPED" : "SUCCESS";
				step10.PathOut = selected?.SharePointPath;
				step10.FileNameOut = selected?.Name;
				step10.ErrorMessage = selected == null ? lookup?.Message : null;
				await _processLog.StepEndAsync(runCtx, step10, ct);
				activeStep = null;

				// Only a SharePoint lookup can come back empty; a missing upload has already thrown.
				if (selected == null && lookup is not null)
				{
					_logger.LogInformation("Lab {LabId}: {Message}", lab.LabId, lookup.Message);
					_fileLog.Info($"Lab {lab.LabId}: {lookup.Message}");

					runRow.OverallStatus = "SKIPPED";
					runRow.LatestMasterFileFound = "NO";
					runRow.Notes = lookup.Message;
					await _processLog.CompleteRunAsync(runCtx, runRow, ct);

					MasterProcessorLogCsv.Append(
						folder: masterLogFolder,
						localNow: runLocalNow,
						labId: lab.LabId,
						labName: lab.LabName,
						sourceFileName: "",
						sourceFileLocation: "",
						status: "Skipped",
						message: lookup.Message ?? "no eligible SharePoint file found",
						claimOutput: "",
						lineOutput: "");

					await TryWriteAndUploadFileStatusLogAsync(
						lab,
						selected,
						siteDriveId,
						status: "Skipped",
						outputLocation: "",
						logMessage: lookup.Message ?? "no eligible SharePoint file found",
						ct: ct);

					// No Teams message: it is sent for successful and failed runs only.
					continue;
				}

				if (selected == null)
					throw new InvalidOperationException("No master file was selected for this run.");

				runRow.LatestMasterFileFound = "YES";

				// What the run log calls its input has to be what the data actually came from. A
				// LabDatabase lab still downloads the workbook - the client-paid file lives beside it
				// and the week folder is still the output destination - but not one claim or line row
				// comes out of it, so naming it here would send anyone reconciling a figure to a file
				// that never fed the load.
				var dbRunSourceLabel = useLabDatabase
					? LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.RunSourceLabel(
						sourceRunId,
						new[] { lab.LineLevelSourceTable, lab.ClaimLevelSourceTable, lab.LimsSourceTable })
					: null;

				// Per level, because a lab may take one level from its tables and another from the
				// workbook. SourceLabel returns null when that level has no table configured, so the
				// fallback names the workbook only where the workbook is genuinely the source.
				var lineSourceLabel =
					LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.SourceLabel(sourceRunId, lab.LineLevelSourceTable)
					?? selected.Name;
				var claimSourceLabel =
					LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.SourceLabel(sourceRunId, lab.ClaimLevelSourceTable)
					?? selected.Name;

				if (dbRunSourceLabel is not null)
				{
					runRow.InputMasterSharePointPath = dbRunSourceLabel;
					runRow.InputMasterFileName = dbRunSourceLabel;

					// Deliberately left null: a table has no modified time or size on disk, and
					// carrying the workbook's would describe a file this run did not read.
					runRow.InputMasterFileModifiedTime = null;
				}
				else
				{
					runRow.InputMasterSharePointPath = selected.SharePointPath;
					runRow.InputMasterFileName = selected.Name;
					runRow.InputMasterFileModifiedTime = selected.LastModifiedUtc?.ToLocalTime().DateTime;
				}

				// STEP 15: Check already processed
				stepSeq = 15;
				var step15 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Check Already Processed",
					StepCategory = "Validation",
					SourceSystem = "SQL",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = selected.Name,
					PathIn = selected.SharePointPath
				};
				activeStep = step15;
				await _processLog.StepStartAsync(runCtx, step15, ct);

				// The same file, unchanged, is normally processed once. A re-run is an explicit
				// instruction to do it again, so the check is skipped rather than the marker being
				// deleted: deleting would destroy the record of the original run having happened.
				var alreadyProcessed = rerun is null
					&& await _status.IsProcessedAsync(
						selected.LabId,
						selected.DriveId,
						selected.ItemId,
						selected.ETagKey,
						ct);

				step15.EndTimeIST = _processLog.NowIST();
				step15.Status = alreadyProcessed ? "SKIPPED" : "SUCCESS";
				step15.ErrorMessage = alreadyProcessed ? "already processed (etag unchanged)"
					: fromUpload ? "uploaded in the AR Workbench; the already-processed check does not apply"
					: rerun is not null ? "re-run requested; the already-processed check was bypassed"
					: null;
				await _processLog.StepEndAsync(runCtx, step15, ct);
				activeStep = null;

				if (alreadyProcessed)
				{
					_logger.LogInformation("Lab {LabId}: already processed, skipping: {File}", lab.LabId, selected.Name);
					_fileLog.Info($"Lab {lab.LabId}: already processed, skipping: {selected.Name}");

					runRow.OverallStatus = "SKIPPED";
					runRow.LatestMasterFileFound = "YES";
					runRow.Notes = "already processed (etag unchanged)";
					await _processLog.CompleteRunAsync(runCtx, runRow, ct);

					MasterProcessorLogCsv.Append(
						folder: masterLogFolder,
						localNow: runLocalNow,
						labId: lab.LabId,
						labName: lab.LabName,
						sourceFileName: selected.Name,
						sourceFileLocation: selected.SharePointPath,
						status: "Skipped",
						message: "already processed (etag unchanged)",
						claimOutput: "",
						lineOutput: "");

					await TryWriteAndUploadFileStatusLogAsync(
						lab,
						selected,
						siteDriveId,
						status: "Skipped",
						outputLocation: "",
						logMessage: "already processed (etag unchanged)",
						ct: ct);

					// IMPORTANT FIX:
					// Do not skip LIMS import just because the billing/master file eTag was already processed.
					// LIMS is a separate sibling file and may need to be reloaded while testing or when only LIMS changed.
					if (ParseBool(GetLabConfigValue(lab, "LimsSqlImportEnabled"), false))
					{
						var (limsMonthFolder, limsWeekFolder) = ParseMonthAndDateFolder(selected.SharePointPath);
						var limsYearFolder = TryParseYearFromSharePointPath(selected.SharePointPath)
							?? DateTime.Now.ToString("yyyy", CultureInfo.InvariantCulture);
						var limsRawMasterFolder = Path.Combine(_opt.WatchFolder, GetLabOutputPrefix(lab), limsYearFolder, limsMonthFolder, limsWeekFolder);
						Directory.CreateDirectory(limsRawMasterFolder);

						_logger.LogInformation("Lab {LabId}: master file already processed, but LIMS SQL import is enabled. Checking sibling LIMS file.", lab.LabId);
						_fileLog.Info($"Lab {lab.LabId}: master file already processed, but LIMS SQL import is enabled. Checking sibling LIMS file.");

						await TryDownloadSiblingRawMasterAsync(lab, selected, limsRawMasterFolder, runCtx.RunId, limsWeekFolder, ct);
					}

					var (clientPaidMonthFolder, clientPaidWeekFolder) = ParseMonthAndDateFolder(selected.SharePointPath);
					var clientPaidYearFolder = TryParseYearFromSharePointPath(selected.SharePointPath)
						?? DateTime.Now.ToString("yyyy", CultureInfo.InvariantCulture);
					var clientPaidOutFolder = Path.Combine(_opt.WatchFolder, GetLabOutputPrefix(lab), clientPaidYearFolder, clientPaidMonthFolder, clientPaidWeekFolder);
					await TrySyncClientPaidFileAsync(lab, selected, clientPaidOutFolder, runCtx.RunId, ct);

					continue;
				}

				try
				{
					previousFileStatus = await _status.GetStatusAsync(selected.LabId, selected.ItemId, selected.ETagKey, ct);
				}
				catch (Exception statusEx) when (statusEx is not OperationCanceledException)
				{
					// Only used to avoid a repeated alert; without it the alert is simply sent.
					_fileLog.Warn($"Lab {lab.LabId}: could not read the previous file status. {statusEx.Message}");
				}

				await _status.UpsertStatusAsync(
					selected.LabId, selected.DriveId, selected.ItemId, selected.ETagKey,
					selected.Name, selected.SharePointPath, selected.LastModifiedUtc,
					status: "IN_PROGRESS",
					statusMessage: "Downloading from SharePoint",
					processedAtUtc: null,
					ct: ct);

				// STEP 20: Download XLSX
				stepSeq = 20;
				var step20 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Download Master File",
					StepCategory = "Ingestion",
					SourceSystem = fromUpload ? "LRNMaster" : "SharePoint",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = selected.Name,
					PathIn = selected.SharePointPath
				};
				activeStep = step20;
				await _processLog.StepStartAsync(runCtx, step20, ct);

				// --------------------------------------------------------------------
				// NEW PATH LOGIC (matches SharePoint input structure)
				// SharePoint input example:
				// Data Analysis/Beech Tree/2026/02.February/02.06.2026 - 02.12.2026/Beech Tree_Production Report.xlsx
				// We extract:
				//   monthFolder = "02.February"
				//   weekFolder  = "02.06.2026 - 02.12.2026"
				// --------------------------------------------------------------------
				var (monthFolder, weekFolder) = ParseMonthAndDateFolder(selected.SharePointPath);

				// Lab prefix (Beech_Tree style) used for local folder + file names
				var labPrefix = GetLabOutputPrefix(lab); // e.g. Beech_Tree

				var yearFolder = TryParseYearFromSharePointPath(selected.SharePointPath)
					?? DateTime.Now.ToString("yyyy", CultureInfo.InvariantCulture);

				// PROCESSED OUTPUTS (Claim/Line) go under WatchFolder (LRN-Input):
				// D:\LRN\Automation\LRN-Input\Beech_Tree\2026\02.February\02.06.2026 - 02.12.2026\Beech_Tree_LineLevel.csv
				var labBaseFolder = Path.Combine(_opt.WatchFolder, labPrefix);
				var processedOutFolder = Path.Combine(labBaseFolder, yearFolder, monthFolder, weekFolder);
				Directory.CreateDirectory(processedOutFolder);

				var rawMasterFolder = processedOutFolder;

				var sourceDateLabel = NormalizeWeekFolderForFileName(weekFolder);

				// Move previous output files for same lab + same week into Obsolete
				ArchiveExistingWeekOutputFiles(processedOutFolder, lab.LabName, sourceDateLabel);

				var claimOutFileName = BuildProcessedOutputFileName(runCtx.RunId, lab.LabName, "Claim Level", sourceDateLabel);
				var lineOutFileName = BuildProcessedOutputFileName(runCtx.RunId, lab.LabName, "Line Level", sourceDateLabel);
				var modeMedianOutFileName = BuildModeMedianOutputFileName(runCtx.RunId, lab.LabName, sourceDateLabel);

				var claimOutPath = Path.Combine(processedOutFolder, claimOutFileName);
				var lineOutPath = Path.Combine(processedOutFolder, lineOutFileName);
				var modeMedianOutPath = Path.Combine(processedOutFolder, modeMedianOutFileName);

				// Build all standardized outputs inside a temporary staging folder first.
				// A downstream watcher scans the week folder and can grab a CSV the instant it
				// appears, locking it while we are still enriching/reading it back. To avoid that,
				// we generate + enrich + cross-copy entirely in staging and only move the finished
				// files into processedOutFolder (an atomic rename on the same volume), then delete
				// the staging folder.
				//
				// Staging sits at the LAB BASE folder, not inside the week folder:
				//   D:\LRN\Automation\LRN-Input\Beech_Tree\~staging_<RunId>\
				// so nothing half-written ever appears beneath the week folder the watcher reads.
				// Still under WatchFolder, so the publish step remains a same-volume rename.
				stagingFolder = Path.Combine(labBaseFolder, $"~staging_{runCtx.RunId}");

				// Remove any leftover staging folders (e.g. from a prior run that was skipped due to
				// a lock). The week folder is swept too, to clear folders left by the previous
				// layout, when staging lived inside it.
				CleanupStaleStagingFolders(labBaseFolder);
				CleanupStaleStagingFolders(processedOutFolder);
				Directory.CreateDirectory(stagingFolder);

				var claimStagePath = Path.Combine(stagingFolder, claimOutFileName);
				var lineStagePath = Path.Combine(stagingFolder, lineOutFileName);
				var modeMedianStagePath = Path.Combine(stagingFolder, modeMedianOutFileName);

				// RAW ROOT (no lab folder):
				// D:\LRN\Automation\LRN-RAWFILE\02.February\02.06.2026 - 02.12.2026\
				var rawRoot = Path.Combine(_opt.ReportOutputsRoot, "LRN-RAWFILE", monthFolder, weekFolder);
				Directory.CreateDirectory(rawRoot);

				// Download XLSX into RAW ROOT
				var stagingFileName = $"{labPrefix}_{SanitizeFileName(selected.Name)}";
				var stagingPath = Path.Combine(rawRoot, stagingFileName);
				rawDownloadPath = stagingPath;
				var productionRawMasterPath = Path.Combine(rawMasterFolder, SanitizeFileName(selected.Name));

				_logger.LogInformation("Lab {LabId}: downloading {SpPath} -> {Local}", lab.LabId, selected.SharePointPath, stagingPath);
				_fileLog.Info($"Lab {lab.LabId}: downloading {selected.SharePointPath} -> {stagingPath}");

				if (fromUpload)
					await _uploads.SaveContentToFileAsync(uploadId!.Value, lab.LabId, stagingPath, ct);
				else
					await DownloadSharePointFileWithRetryAsync(selected.DriveId, selected.ItemId, stagingPath, ct);

				File.Copy(stagingPath, productionRawMasterPath, overwrite: true);

				_logger.LogInformation(
					"Lab {LabId}: Production raw master copied to WatchFolder week folder -> {Path}",
					lab.LabId,
					productionRawMasterPath);

				_fileLog.Info($"Lab {lab.LabId}: Production raw master copied to WatchFolder week folder -> {productionRawMasterPath}");

				// An upload is the claim and line levels only: there is no SharePoint week folder for a
				// LIMS master or a client-paid file to sit in, so both are skipped and the lab's LIMS
				// table keeps what it has.
				(bool Available, long? LimsRows) limsMaster = fromUpload
					? (true, null)
					: await TryDownloadSiblingRawMasterAsync(lab, selected, rawMasterFolder, runCtx.RunId, weekFolder, ct, sourceRunId);
				if (!limsMaster.Available)
					throw new InvalidOperationException("Required LIMS master file was not available in the same SharePoint week folder as the production master file.");

				if (!fromUpload)
					await TrySyncClientPaidFileAsync(lab, selected, processedOutFolder, runCtx.RunId, ct);

				// Update file size after download
				// Skipped for a LabDatabase lab: the size of a workbook it did not read from would
				// sit beside a table name and read as that table's size.
				if (!useLabDatabase)
				{
					try
					{
						var fi = new FileInfo(stagingPath);
						runRow.InputMasterFileSizeMB = Math.Round((decimal)fi.Length / (1024m * 1024m), 2);
					}
					catch { }
				}

				step20.EndTimeIST = _processLog.NowIST();
				step20.Status = "SUCCESS";
				step20.FileNameOut = Path.GetFileName(stagingPath);
				step20.PathOut = stagingPath;
				await _processLog.StepEndAsync(runCtx, step20, ct);
				activeStep = null;

				// STEP 30: Validate XLSX
				stepSeq = 30;
				var step30 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Validate Downloaded XLSX",
					StepCategory = "Validation",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(stagingPath),
					PathIn = stagingPath
				};
				activeStep = step30;
				await _processLog.StepStartAsync(runCtx, step30, ct);
				XlsxFileValidator.ValidateDownloadedXlsxOrThrow(stagingPath);
				step30.EndTimeIST = _processLog.NowIST();
				step30.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step30, ct);
				activeStep = null;

				// -------- Column validation --------
				// An uploaded workbook is the standard template, whatever the lab: its headers are the
				// common column names, so the template schema stands in for the lab's own schema - for
				// the required-column check here and for header matching in the standardization below.
				var lineSchemaPath = fromUpload
					? ResolvePath(_opt.StandardUploadLineLevelSchemaJsonPath)
					: ResolvePath(!string.IsNullOrWhiteSpace(lab.LineLevelSchemaJsonPath)
						? lab.LineLevelSchemaJsonPath!
						: _opt.LineLevelSchemaJsonPath);

				var claimSchemaPath = fromUpload
					? ResolvePath(_opt.StandardUploadClaimLevelSchemaJsonPath)
					: ResolvePath(!string.IsNullOrWhiteSpace(lab.ClaimLevelSchemaJsonPath)
						? lab.ClaimLevelSchemaJsonPath!
						: _opt.ClaimLevelSchemaJsonPath);

				var claimSheetCandidates = fromUpload
					? _schemaLoader.LoadFromFile(claimSchemaPath).SheetName ?? "Claim Level"
					: _opt.ClaimSheetName;

				// STEP 40: Schema validation
				stepSeq = 40;
				var step40 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Validate Mandatory Columns",
					StepCategory = "Validation",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(stagingPath),
					PathIn = stagingPath
				};
				activeStep = step40;
				await _processLog.StepStartAsync(runCtx, step40, ct);

				// The template has exactly one line-level sheet; the lab's multi-sheet layouts (NorthWest,
				// period sheets) belong to its own workbook, not to the template.
				var effectiveLineCandidates = fromUpload
					? _schemaLoader.LoadFromFile(lineSchemaPath).SheetName ?? "Line Level"
					: GetEffectiveLineSheetCandidates(lab, stagingPath);

				// A LabDatabase lab still has a SharePoint week folder - the LIMS master and the
				// client-paid file live there - but its claim/line DATA comes from its own tables,
				// so those two are validated against the tables' columns, not the workbook's sheets.
				SchemaValidationResult lineValidation;
				SchemaValidationResult claimValidation;

				if (useLabDatabase)
				{
					(lineValidation, claimValidation) =
						await ValidateLabDatabaseSourceTablesAsync(lab, lineSchemaPath, claimSchemaPath, ct);
				}
				else
				{
					lineValidation = _schemaValidator.Validate(stagingPath, effectiveLineCandidates, lineSchemaPath);
					claimValidation = _schemaValidator.Validate(stagingPath, claimSheetCandidates, claimSchemaPath);
				}

				if (!lineValidation.IsValid || !claimValidation.IsValid)
				{
					var msg = BuildSchemaErrorMessage(lineValidation, claimValidation, effectiveLineCandidates, claimSheetCandidates);

					_logger.LogError("Lab {LabId}: schema validation failed for file {File}. {Msg}", lab.LabId, selected.Name, msg);
					_fileLog.Error($"Lab {lab.LabId}: schema validation failed for {selected.Name}. {msg}");

					await _status.UpsertStatusAsync(
						selected.LabId, selected.DriveId, selected.ItemId, selected.ETagKey,
						selected.Name, selected.SharePointPath, selected.LastModifiedUtc,
						// Not plain ERROR: a schema failure is a property of this version of the file,
						// so the next scheduled pass skips it without a run (see the pre-run check).
						status: SchemaErrorStatus,
						statusMessage: msg,
						processedAtUtc: null,
						ct: ct,
						errorLogInfo: msg);

					//await TryWriteAndUploadFileStatusLogAsync(lab, selected, siteDriveId, status: "Failed", outputLocation: _opt.ErrorFolder, logMessage: msg, ct: ct);

					step40.EndTimeIST = _processLog.NowIST();
					step40.Status = "FAILED";
					step40.ErrorCode = "SCHEMA_VALIDATION_FAILED";
					step40.ErrorMessage = msg;
					await _processLog.StepEndAsync(runCtx, step40, ct);
					activeStep = null;

					// Error_Log entry
					await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
					{
						Severity = "ERROR",
						StepName = step40.StepName,
						ErrorCode = "SCHEMA_VALIDATION_FAILED",
						ErrorSummary = msg,
						MissingColumns = string.Join(" | ",
							new[]
							{
								lineValidation.MissingRequiredColumns.Count > 0 ? $"LineLevel: {string.Join(", ", lineValidation.MissingRequiredColumns)}" : "",
								claimValidation.MissingRequiredColumns.Count > 0 ? $"ClaimLevel: {string.Join(", ", claimValidation.MissingRequiredColumns)}" : ""
							}.Where(x => !string.IsNullOrWhiteSpace(x))),
						SheetName = string.Join(" | ",
							new[]
							{
								lineValidation.SheetUsed != null ? $"LineLevel={lineValidation.SheetUsed}" : "",
								claimValidation.SheetUsed != null ? $"ClaimLevel={claimValidation.SheetUsed}" : ""
							}.Where(x => !string.IsNullOrWhiteSpace(x))),
						FileName = selected.Name,
						FilePath = selected.SharePointPath,
						RecommendedAction = "Fix missing columns in the master file or update lab schema aliases.",
						OwnerTeam = "LRN",
						Status = "OPEN"
					}, ct);
					runRow.TotalErrors += 1;
					runRow.OverallStatus = "FAILED";
					runRow.MandatoryColumnCheck = "FAIL";
					runRow.Notes = msg;
					await _processLog.CompleteRunAsync(runCtx, runRow, ct);

					//MoveToErrorFolder(stagingPath, msg);
					await NotifyProcessingErrorAsync(lab, msg, selected.Name, selected.SharePointPath, ct);
					continue;
				}

				step40.EndTimeIST = _processLog.NowIST();
				step40.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step40, ct);
				activeStep = null;
				runRow.MandatoryColumnCheck = "PASS";

				// Load LAB schemas for preferred header mapping / composite expressions during standardization
				var labLineSchema = _schemaLoader.LoadFromFile(lineSchemaPath);
				var labClaimSchema = _schemaLoader.LoadFromFile(claimSchemaPath);

				// RAW intermediate exports (Excel -> CSV) stored under RAW ROOT (no lab folder)
				var baseName = SanitizeFileName(Path.GetFileNameWithoutExtension(selected.Name));
				lineRawPath = Path.Combine(rawRoot, $"{labPrefix}_{baseName}_LineLevel_RAW.csv");
				claimRawPath = Path.Combine(rawRoot, $"{labPrefix}_{baseName}_ClaimLevel_RAW.csv");

				await _status.UpsertStatusAsync(
					selected.LabId, selected.DriveId, selected.ItemId, selected.ETagKey,
					selected.Name, selected.SharePointPath, selected.LastModifiedUtc,
					status: "IN_PROGRESS",
					statusMessage: $"Exporting ClaimLevel + LineLevel to CSV. Output={processedOutFolder}",
					processedAtUtc: null,
					ct: ct);

				var sw = Stopwatch.StartNew();

				// Per-level output switches, resolved from this lab's *FieldMappings.json.
				// Line level and claim level are independent: either can be turned off on its own,
				// and turning one off skips its RAW export, its standardized CSV, its publish to the
				// output folder and its bulk copy. Defaults are true, so a lab whose mapping says
				// nothing behaves exactly as before.
				var (createLineCsv, createClaimCsv) = ResolveCsvOutputToggles(lab);

				if (!createLineCsv)
				{
					_logger.LogInformation("Lab {LabId}: LineLevel.CreateCsv=false - skipping line-level CSV output.", lab.LabId);
					_fileLog.Info($"Lab {lab.LabId}: LineLevel.CreateCsv=false, line-level CSV skipped.");
				}

				if (!createClaimCsv)
				{
					_logger.LogInformation("Lab {LabId}: ClaimLevel.CreateCsv=false - skipping claim-level CSV output.", lab.LabId);
					_fileLog.Info($"Lab {lab.LabId}: ClaimLevel.CreateCsv=false, claim-level CSV skipped.");
				}

				// STEP 50: LineLevel RAW export
				// Always runs. CreateLineLevelCsv controls only whether the finished file is
				// PUBLISHED to the output folder - the SQL load reads from staging either way.
				stepSeq = 50;
				var step50 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Export LineLevel RAW CSV",
					StepCategory = "Transform",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(stagingPath),
					PathIn = stagingPath,
					FileNameOut = Path.GetFileName(lineRawPath),
					PathOut = lineRawPath
				};
				activeStep = step50;
				await _processLog.StepStartAsync(runCtx, step50, ct);
				var lineSheetNames = effectiveLineCandidates
					.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

				if (useLabDatabase)
				{
					var rows = await ExportLabDatabaseTableAsync(lab, lab.LineLevelSourceTable, "LineLevel", lineRawPath, ct);
					step50.SourceSystem = "LabDatabase";
					step50.FileNameIn = lab.LineLevelSourceTable;
					step50.PathIn = lab.LineLevelSourceTable;
					step50.RecordsIn = rows;
				}
				else if (lineSheetNames.Length > 1)
				{
					var sheetSourcePairs = BuildLineSheetSourcePairs(lab, lineSheetNames);
					await ExcelCsvExporter.ExportMultiSheetCombinedToCsvAsync(stagingPath, sheetSourcePairs, AuditColumns.SourceStamp, lineRawPath, ct);
				}
				else
				{
					await ExcelCsvExporter.ExportSingleSheetToCsvAsync(stagingPath, effectiveLineCandidates, lineRawPath, ct);
				}

				step50.EndTimeIST = _processLog.NowIST();
				step50.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step50, ct);
				activeStep = null;
				_logger.LogInformation("Lab {LabId}: LineLevel RAW CSV export done -> {Path}", lab.LabId, lineRawPath);
				_fileLog.Info($"Lab {lab.LabId}: LineLevel RAW CSV export -> {lineRawPath}");

				// STEP 60: LineLevel STANDARD CSV
				stepSeq = 60;
				var step60 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Generate LineLevel STANDARD CSV",
					StepCategory = "Transform",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(lineRawPath),
					PathIn = lineRawPath,
					FileNameOut = Path.GetFileName(lineOutPath),
					PathOut = lineOutPath
				};
				activeStep = step60;
				await _processLog.StepStartAsync(runCtx, step60, ct);

				var lineAugmentation = StandardCsvExporter.BuildAugmentationContext(
						lab.LabName,
						true,
						ResolvePanelMasterFilePath(lab));

				StandardCsvExporter.Generate(
					sourceCsvPath: lineRawPath,
					headerRow: _commonLineSchema!.HeaderRow,
					outputCsvPath: lineStagePath,
					commonSchema: _commonLineSchema!,
					labId: lab.LabId,
					labName: lab.LabName,
					sourceFileName: lineSourceLabel,
					ingestedOnLocal: DateTime.Now,
					labSchema: labLineSchema,
					insuranceMaster: _insuranceMaster,
					augmentation: lineAugmentation,
					log: m => { _logger.LogInformation("Lab {LabId}: {Message}", lab.LabId, m); _fileLog.Info($"Lab {lab.LabId}: {m}"); });



				step60.EndTimeIST = _processLog.NowIST();
				step60.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step60, ct);
				activeStep = null;

				_logger.LogInformation("Lab {LabId}: LineLevel STANDARD CSV generated -> {Path}", lab.LabId, lineOutPath);
				_fileLog.Info($"Lab {lab.LabId}: LineLevel STANDARD CSV -> {lineOutPath}");

				await TrySyncLabInsuranceMasterPayersAsync(lab, lineStagePath, ct);

				try
				{
					modeMedianPublishResult = await _modeMedianPublisher.PublishAsync(
						runCtx.RunId,
						lab.LabName,
						lab.LabId,
						sourceDateLabel,
						lineStagePath,
						ct);

					_logger.LogInformation(
						"Median/Mode publish result for lab {LabId}: {Summary}",
						lab.LabId,
						modeMedianPublishResult.Summary);

					_fileLog.Info(
						$"Median/Mode publish result for lab {lab.LabId}: {modeMedianPublishResult.Summary}");
				}
				catch (Exception ex)
				{
					_logger.LogWarning(
						ex,
						"Median/Mode publish failed for lab {LabId}",
						lab.LabId);

					_fileLog.Error(
						$"Median/Mode publish failed for lab {lab.LabId}",
						ex);
				}

				// STEP 70: ClaimLevel RAW export
				stepSeq = 70;
				var step70 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Export ClaimLevel RAW CSV",
					StepCategory = "Transform",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(stagingPath),
					PathIn = stagingPath,
					FileNameOut = Path.GetFileName(claimRawPath),
					PathOut = claimRawPath
				};
				activeStep = step70;
				await _processLog.StepStartAsync(runCtx, step70, ct);
				if (useLabDatabase)
				{
					var claimRows = await ExportLabDatabaseTableAsync(lab, lab.ClaimLevelSourceTable, "ClaimLevel", claimRawPath, ct);
					step70.SourceSystem = "LabDatabase";
					step70.FileNameIn = lab.ClaimLevelSourceTable;
					step70.PathIn = lab.ClaimLevelSourceTable;
					step70.RecordsIn = claimRows;
				}
				else
				{
					await ExcelCsvExporter.ExportSingleSheetToCsvAsync(stagingPath, claimSheetCandidates, claimRawPath, ct);
				}
				step70.EndTimeIST = _processLog.NowIST();
				step70.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step70, ct);
				activeStep = null;
				_logger.LogInformation("Lab {LabId}: ClaimLevel RAW CSV export done -> {Path}", lab.LabId, claimRawPath);
				_fileLog.Info($"Lab {lab.LabId}: ClaimLevel RAW CSV export -> {claimRawPath}");

				// STEP 80: ClaimLevel STANDARD CSV
				stepSeq = 80;
				var step80 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Generate ClaimLevel STANDARD CSV",
					StepCategory = "Transform",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(claimRawPath),
					PathIn = claimRawPath,
					FileNameOut = Path.GetFileName(claimOutPath),
					PathOut = claimOutPath
				};
				activeStep = step80;
				await _processLog.StepStartAsync(runCtx, step80, ct);

				var claimAugmentation = StandardCsvExporter.BuildAugmentationContext(
							lab.LabName,
							false,
							ResolvePanelMasterFilePath(lab));

				StandardCsvExporter.Generate(
							sourceCsvPath: claimRawPath,
							headerRow: _commonClaimSchema!.HeaderRow,
							outputCsvPath: claimStagePath,
							commonSchema: _commonClaimSchema!,
							labId: lab.LabId,
							labName: lab.LabName,
							sourceFileName: claimSourceLabel,
							ingestedOnLocal: DateTime.Now,
							labSchema: labClaimSchema,
							insuranceMaster: _insuranceMaster,
							augmentation: claimAugmentation,
							log: m => { _logger.LogInformation("Lab {LabId}: {Message}", lab.LabId, m); _fileLog.Info($"Lab {lab.LabId}: {m}"); });

				StandardCsvExporter.EnrichClaimLevelWithLineLevelCptSummary(
					claimCsvPath: claimStagePath,
					lineCsvPath: lineStagePath,
					targetColumnName: ResolveClaimLevelCptSummaryColumnName(claimSchemaPath));

				if (ShouldCopyClaimStatusToLineLevel(lab))
				{
					StandardCsvExporter.CopyClaimStatusFromClaimLevelToLineLevel(
						claimCsvPath: claimStagePath,
						lineCsvPath: lineStagePath);
				}

				step80.EndTimeIST = _processLog.NowIST();
				step80.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step80, ct);
				activeStep = null;
				runRow.SplitOutputWrittenToSharePoint = "YES";

				_logger.LogInformation("Lab {LabId}: ClaimLevel STANDARD CSV generated -> {Path}", lab.LabId, claimStagePath);
				_fileLog.Info($"Lab {lab.LabId}: ClaimLevel STANDARD CSV -> {claimStagePath}");

				// All standardized outputs are complete in staging. Publish them into the watched
				// output folder via atomic moves so the downstream watcher only ever sees finished
				// files, then remove the staging folder entirely.
				if (createLineCsv)
					await MoveStagedOutputToFinalAsync(lineStagePath, lineOutPath, lab.LabId, ct);

				if (createClaimCsv)
					await MoveStagedOutputToFinalAsync(claimStagePath, claimOutPath, lab.LabId, ct);

				await MoveStagedOutputToFinalAsync(modeMedianStagePath, modeMedianOutPath, lab.LabId, ct);

				// The bulk copy loads from wherever the file actually is: the published path when it
				// was requested, otherwise the staging copy. Staging is deleted AFTER the load, not
				// before, so switching the CSV off never removes the loader's input.
				var lineLoadPath = createLineCsv ? lineOutPath : lineStagePath;
				var claimLoadPath = createClaimCsv ? claimOutPath : claimStagePath;

				sw.Stop();

				// STEP 85: Bulk copy the standardized CSVs into the lab's line/claim level tables.
				// Runs against the FINAL paths, after the atomic move, so the loader can never read a
				// half-written file. Additive: the LRN_Step_Log / LRN_Run_Log / LRN_Error_Log writes
				// around it are unchanged, and a bulk-copy failure is contained to this step so the
				// rest of the lab's run (SharePoint upload, status log) still completes.
				stepSeq = 85;
				var step85 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Bulk Copy Line/Claim Level to SQL",
					StepCategory = "Load",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					PathIn = processedOutFolder
				};
				activeStep = step85;
				await _processLog.StepStartAsync(runCtx, step85, ct);

				var bulkOutcomes = await TryImportLineClaimLevelAsync(
					lab, runCtx.RunId, selected, weekFolder, lineLoadPath, claimLoadPath, ct, sourceRunId);

				step85.EndTimeIST = _processLog.NowIST();
				step85.RecordsOut = (int)Math.Min(int.MaxValue, bulkOutcomes.Sum(o => o.RowsCopied));
				step85.Status = bulkOutcomes.All(o => o.Succeeded)
					? (bulkOutcomes.All(o => o.Skipped) ? "SKIPPED" : "SUCCESS")
					: "FAILED";
				var bulkErrors = string.Join(" | ",
					bulkOutcomes.Where(o => !o.Succeeded).Select(o => $"{o.FileType}: {o.Message}"));

				// LRN_Step_Log.ErrorMessage is nvarchar(800). A SqlException listing 19 invalid
				// columns is far longer, and an over-long value aborts the whole step-log write,
				// which previously took the entire lab run down with it. Summary goes in
				// ErrorMessage, the untruncated text in ErrorDetail (nvarchar(max)).
				step85.ErrorMessage = Truncate(bulkErrors, 780);
				step85.ErrorDetail = string.IsNullOrEmpty(bulkErrors) ? null : bulkErrors;
				await _processLog.StepEndAsync(runCtx, step85, ct);
				activeStep = null;

				// HIPAA MF-05: a level refused because the lab's connection reaches another lab's
				// database is not a contained step failure - it fails the run, which writes
				// LAB_ROUTING_MISMATCH to LRN_Error_Log and notifies Teams.
				var misrouted = bulkOutcomes.FirstOrDefault(o => o.ErrorCode == LabRoutingException.ErrorCode);
				if (misrouted is not null)
					throw new LabRoutingException(misrouted.Message ?? $"Lab {lab.LabId}: target database is not this lab's.");

				// Only now, with the rows committed, is the upstream run recorded as taken. Marking
				// earlier would let a failed load look ingested and the next poll would skip it, so
				// the data would never arrive and nothing would say so.
				//
				// Only the levels that genuinely loaded are marked: a skipped or failed level stays
				// behind and keeps the run eligible next poll.
				var ingested = bulkOutcomes
					.Where(o => o.Succeeded && !o.Skipped)
					.Select(o => (
						FileType: string.Equals(o.FileType, FileTypes.LineLevel, StringComparison.OrdinalIgnoreCase)
							? LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.FileTypes.LineLevel
							: LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.FileTypes.ClaimLevel,
						Rows: o.RowsCopied))
					.ToList();

				await TryMarkSourceRunIngestedAsync(lab, sourceRunId, runCtx.RunId, ingested, ct);

				// STEP 86: Lab-only extra sheet of the master workbook -> its own table. Analyze Pathology's
				// Production Report carries a "No Response Claim- Date (NNNNN)" sheet beside the claim and
				// line sheets; it is loaded into dbo.NoResponseClaim in the lab's database. Per lab: only
				// labs with "NoResponseClaimSheetPrefix" under MasterFileProcessor:Labs run it. Contained
				// like step 87: the claim and line levels are already committed, so a failure here is a
				// warning, and a workbook without the sheet is skipped with the table left as it was.
				var noResponseClaimSheetPrefix = GetLabConfigValue(lab, "NoResponseClaimSheetPrefix");
				if (!string.IsNullOrWhiteSpace(noResponseClaimSheetPrefix))
				{
					stepSeq = 86;
					var step86 = new StepLogRow
					{
						StepSeq = stepSeq,
						StepName = "Bulk Copy No Response Claim to SQL",
						StepCategory = "Load",
						SourceSystem = "Local",
						StartTimeIST = _processLog.NowIST(),
						Status = "IN_PROGRESS",
						PathIn = stagingPath
					};
					activeStep = step86;
					await _processLog.StepStartAsync(runCtx, step86, ct);

					var nrc = await TryImportNoResponseClaimAsync(lab, stagingPath, noResponseClaimSheetPrefix!, runCtx.RunId, ct);

					step86.EndTimeIST = _processLog.NowIST();
					step86.Status = nrc.Status;
					step86.RecordsOut = nrc.Rows;
					step86.ErrorMessage = Truncate(nrc.Message, 780);
					await _processLog.StepEndAsync(runCtx, step86, ct);
					activeStep = null;

					_fileLog.Info($"Lab {lab.LabId}: No Response Claim import {nrc.Status}: {nrc.Message}");

					if (nrc.Status == "WARNING")
					{
						await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
						{
							Severity = "WARNING",
							StepName = step86.StepName,
							ErrorCode = "NO_RESPONSE_CLAIM_LOAD_FAILED",
							ErrorSummary = Truncate(nrc.Message, 780),
							FileName = selected.Name,
							FilePath = selected.SharePointPath,
							RecommendedAction = "Run Database/LRN.MasterFileProcessorWorker/AnalyzePathology/05_AnalyzePathology_Create_NoResponseClaim.sql on the lab database, check the sheet's headers against the lab's NoResponseClaimSchemaJsonPath, then re-run the lab.",
							OwnerTeam = "LRN",
							Status = "OPEN"
						}, ct);
						runRow.TotalWarnings += 1;
					}
				}

				// STEP 87: AR Workbench (Denial Workbench) sync. With this week's line and claim level
				// rows committed, the workbench copies the latest of both, and every assigned claim
				// that is not completed or closed whose claim status changed (No Response -> Paid,
				// Adjust -> Denied, ...) moves to Status Change Verification under one of the lab's
				// RCM Managers, who is notified in the AR Workbench. Contained like step 85: a failure
				// here is a warning on a run whose files and tables are already done.
				//
				// Per lab: only labs with "ArWorkbenchEnabled": true under MasterFileProcessor:Labs run
				// it. Not every lab has the AR Workbench, and a lab without its tables must not have the
				// denial copy / fee schedule / recovery steps attempted against its database at all.
				if (IsArWorkbenchEnabledForLab(lab))
				{
					stepSeq = 87;
					var step87 = new StepLogRow
					{
						StepSeq = stepSeq,
						StepName = "Sync AR Workbench (Denial Workbench)",
						StepCategory = "Load",
						SourceSystem = "SQL",
						StartTimeIST = _processLog.NowIST(),
						Status = "IN_PROGRESS"
					};
					activeStep = step87;
					await _processLog.StepStartAsync(runCtx, step87, ct);

					var arwb = await TrySyncArWorkbenchAsync(lab, runCtx.RunId, bulkOutcomes, ct);

					step87.EndTimeIST = _processLog.NowIST();
					step87.Status = arwb.Status switch
					{
						LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncStatus.Succeeded => "SUCCESS",
						LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncStatus.Skipped => "SKIPPED",
						_ => "WARNING"
					};
					step87.RecordsOut = arwb.ClaimRows;
					step87.ErrorMessage = Truncate(arwb.Message, 780);
					await _processLog.StepEndAsync(runCtx, step87, ct);
					activeStep = null;

					_fileLog.Info($"Lab {lab.LabId}: AR Workbench sync {arwb.Status}: {arwb.Message}");

					if (arwb.Status == LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncStatus.Failed)
					{
						await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
						{
							Severity = "WARNING",
							StepName = step87.StepName,
							ErrorCode = "ARWB_SYNC_FAILED",
							ErrorSummary = Truncate(arwb.Message, 780),
							FileName = selected.Name,
							FilePath = selected.SharePointPath,
							RecommendedAction = "Check the AR Workbench scripts in the lab database, then run Data Processing > Run in the AR Workbench.",
							OwnerTeam = "LRN",
							Status = "OPEN"
						}, ct);
						runRow.TotalWarnings += 1;
					}
				}
				else
				{
					_fileLog.Info($"Lab {lab.LabId}: AR Workbench sync not run - set \"ArWorkbenchEnabled\": true for this lab under MasterFileProcessor:Labs to enable it.");
				}

				// STEP 88: Snapshot this week's master data to Parquet. The Line Level, Claim Level and
				// LIMS tables that loaded in this run are each written to one file,
				// <container>/<LabName>/<RunId>_<WeekRange>_<LINELEVEL|CLAIMLEVEL|LIMS>.parquet, and
				// indexed in LRNMaster.dbo.ReportSnapshotRun/File; then runs outside
				// MasterDataSnapshot:KeepWeeks are deleted. Contained like step 87: the tables are loaded
				// already, so a snapshot failure is a warning, never a failed run.
				//
				// Per lab: only labs with "MasterDataSnapshotEnabled": true under MasterFileProcessor:Labs.
				if (IsMasterDataSnapshotEnabledForLab(lab))
				{
					stepSeq = 88;
					var step88 = new StepLogRow
					{
						StepSeq = stepSeq,
						StepName = "Snapshot Master Data to Parquet",
						StepCategory = "Publish",
						SourceSystem = "SQL",
						StartTimeIST = _processLog.NowIST(),
						Status = "IN_PROGRESS"
					};
					activeStep = step88;
					await _processLog.StepStartAsync(runCtx, step88, ct);

					var snapshot = await TrySnapshotMasterDataAsync(lab, runCtx.RunId, weekFolder, bulkOutcomes, limsMaster.LimsRows, ct);

					step88.EndTimeIST = _processLog.NowIST();
					step88.Status = snapshot.Status switch
					{
						LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotStatus.Succeeded => "SUCCESS",
						LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotStatus.Skipped => "SKIPPED",
						_ => "WARNING"
					};
					step88.RecordsOut = (int)Math.Min(int.MaxValue, snapshot.Rows);
					step88.ErrorMessage = Truncate(snapshot.Message, 780);
					await _processLog.StepEndAsync(runCtx, step88, ct);
					activeStep = null;

					_fileLog.Info($"Lab {lab.LabId}: master data snapshot {snapshot.Status}: {snapshot.Message}");

					if (snapshot.Status == LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotStatus.Failed)
					{
						await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
						{
							Severity = "WARNING",
							StepName = step88.StepName,
							ErrorCode = "SNAPSHOT_FAILED",
							ErrorSummary = Truncate(snapshot.Message, 780),
							FileName = selected.Name,
							FilePath = selected.SharePointPath,
							RecommendedAction = "Check the Key Vault secrets MasterDataSnapshot--BlobServiceUri / MasterDataSnapshot--ContainerName, the identity's access to the container, and LRNMaster.dbo.ReportSnapshotRun, then re-run the lab from the Report Audit Log.",
							OwnerTeam = "LRN",
							Status = "OPEN"
						}, ct);
						runRow.TotalWarnings += 1;
					}
				}
				else if (_masterDataSnapshot.IsEnabled)
				{
					_fileLog.Info($"Lab {lab.LabId}: master data snapshot not taken - set \"MasterDataSnapshotEnabled\": true for this lab under MasterFileProcessor:Labs to enable it.");
				}

				// The load has finished with the staged files, so the folder can go now rather than
				// waiting for the finally - the rest of this run has no use for it.
				TryDeleteDirectory(stagingFolder);
				stagingFolder = null;

				// Cleanup RAW CSVs unless configured to keep
				if (!_opt.KeepRawCsvExports)
				{
					TryDelete(lineRawPath);
					TryDelete(claimRawPath);
				}

				// STEP 90: FileStatus CSV log (local + optional upload)
				stepSeq = 90;
				var step90 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Write File Status Log",
					StepCategory = "Publish",
					SourceSystem = "SharePoint",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS"
				};
				activeStep = step90;
				await _processLog.StepStartAsync(runCtx, step90, ct);
				await TryWriteAndUploadFileStatusLogAsync(lab, selected, siteDriveId, status: "Completed", outputLocation: processedOutFolder, logMessage: "imported", ct: ct);
				step90.EndTimeIST = _processLog.NowIST();
				step90.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step90, ct);
				activeStep = null;

				// STEP 100: Upload standardized outputs to SharePoint
				stepSeq = 100;
				var step100 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Upload Outputs to SharePoint",
					StepCategory = "Publish",
					SourceSystem = "SharePoint",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = $"{Path.GetFileName(claimOutPath)} | {Path.GetFileName(lineOutPath)} | {Path.GetFileName(modeMedianOutPath)}",
					PathIn = processedOutFolder
				};
				activeStep = step100;
				await _processLog.StepStartAsync(runCtx, step100, ct);
				var outputUploadResult = await TryUploadOutputsAsync(
												lab,
												selected,
												runLocalNow,
												claimOutPath,
												lineOutPath,
												modeMedianOutPath,
												ct);

				step100.EndTimeIST = _processLog.NowIST();
				step100.Status = outputUploadResult.Summary.StartsWith("UPLOADED", StringComparison.OrdinalIgnoreCase)
					? "SUCCESS"
					: "WARNING";
				step100.ErrorMessage = outputUploadResult.Summary;
				await _processLog.StepEndAsync(runCtx, step100, ct);
				activeStep = null;

				runRow.OutputsCopiedToSharePoint =
					outputUploadResult.Summary.StartsWith("UPLOADED", StringComparison.OrdinalIgnoreCase) ? "YES" :
					outputUploadResult.Summary.StartsWith("SKIPPED", StringComparison.OrdinalIgnoreCase) ? "SKIPPED" :
					"NO";

				if (step100.Status == "WARNING" &&
					!outputUploadResult.Summary.StartsWith("SKIPPED", StringComparison.OrdinalIgnoreCase))
				{
					await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
					{
						Severity = "WARNING",
						StepName = step100.StepName,
						ErrorCode = "OUTPUT_UPLOAD_WARNING",
						ErrorSummary = outputUploadResult.Summary,
						FileName = selected.Name,
						FilePath = selected.SharePointPath,
						RecommendedAction = "Verify SharePoint output folder path/permissions and retry upload if needed.",
						OwnerTeam = "LRN",
						Status = "OPEN"
					}, ct);

					runRow.TotalWarnings += 1;
				}

				// STEP 110: Mark status PROCESSED (SQL)
				stepSeq = 110;
				var step110 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Mark File PROCESSED",
					StepCategory = "Sync",
					SourceSystem = "SQL",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = selected.Name,
					PathIn = selected.SharePointPath
				};
				activeStep = step110;
				await _processLog.StepStartAsync(runCtx, step110, ct);

				// Mark PROCESSED
				await _status.UpsertStatusAsync(
					selected.LabId, selected.DriveId, selected.ItemId, selected.ETagKey,
					selected.Name, selected.SharePointPath, selected.LastModifiedUtc,
					status: "PROCESSED",
statusMessage: $"Saved LineLevel='{lineOutPath}', ClaimLevel='{claimOutPath}', ModeMedian='{modeMedianOutPath}'. OutputUpload={outputUploadResult.Summary}.", processedAtUtc: DateTimeOffset.UtcNow,
					ct: ct);

				step110.EndTimeIST = _processLog.NowIST();
				step110.Status = "SUCCESS";
				await _processLog.StepEndAsync(runCtx, step110, ct);
				activeStep = null;

				// Daily master processor log row (client requirement)
				MasterProcessorLogCsv.Append(
					folder: masterLogFolder,
					localNow: runLocalNow,
					labId: lab.LabId,
					labName: lab.LabName,
					sourceFileName: dbRunSourceLabel ?? selected.Name,
					sourceFileLocation: dbRunSourceLabel ?? selected.SharePointPath,
					status: "Completed",
message: $"imported; ModeMedian='{modeMedianOutPath}'; {outputUploadResult.Summary}", claimOutput: claimOutPath,
					lineOutput: lineOutPath);

				_fileLog.Info($"Lab {lab.LabId}: PROCESSED {selected.Name}.");

				// STEP 120: Archive RAW XLSX
				stepSeq = 120;
				var step120 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Archive RAW XLSX",
					StepCategory = "Publish",
					SourceSystem = "Local",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = Path.GetFileName(stagingPath),
					PathIn = stagingPath
				};
				activeStep = step120;
				await _processLog.StepStartAsync(runCtx, step120, ct);

				// Archive RAW XLSX after success:
				// D:\LRN\Automation\LRN-RAWFILE\Archive\02.February\02.06.2026 - 02.12.2026\<file>.xlsx
				try
				{
					var archiveFolder = Path.Combine(_opt.ReportOutputsRoot, "LRN-RAWFILE", "Archive", monthFolder, weekFolder);
					Directory.CreateDirectory(archiveFolder);

					var dest = Path.Combine(archiveFolder, Path.GetFileName(stagingPath));

					if (File.Exists(stagingPath))
						File.Move(stagingPath, dest, overwrite: true);

					_fileLog.Info($"Archived raw XLSX: {dest}");
					step120.FileNameOut = Path.GetFileName(dest);
					step120.PathOut = dest;
					step120.Status = "SUCCESS";
				}
				catch (Exception ex)
				{
					_fileLog.Error("Failed to archive raw XLSX.", ex);
					step120.Status = "WARNING";
					step120.ErrorCode = "ARCHIVE_FAILED";
					step120.ErrorMessage = ex.Message;

					try
					{
						await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
						{
							Severity = "WARNING",
							StepName = step120.StepName,
							ErrorCode = "ARCHIVE_FAILED",
							ErrorSummary = ex.Message,
							FileName = Path.GetFileName(stagingPath),
							FilePath = stagingPath,
							RecommendedAction = "Check disk permissions/locks for archive folder and retry.",
							OwnerTeam = "LRN",
							Status = "OPEN"
						}, ct);
						runRow.TotalWarnings += 1;
					}
					catch { }
				}
				finally
				{
					step120.EndTimeIST = _processLog.NowIST();
					await _processLog.StepEndAsync(runCtx, step120, ct);
					activeStep = null;
				}

				// STEP 130: Optional SharePoint move
				stepSeq = 130;
				var step130 = new StepLogRow
				{
					StepSeq = stepSeq,
					StepName = "Move Source File to Processed Folder",
					StepCategory = "Publish",
					SourceSystem = "SharePoint",
					StartTimeIST = _processLog.NowIST(),
					Status = "IN_PROGRESS",
					FileNameIn = selected.Name,
					PathIn = selected.SharePointPath
				};
				activeStep = step130;
				await _processLog.StepStartAsync(runCtx, step130, ct);

				// An upload has no SharePoint item to move.
				var processedFolderId = fromUpload ? null : await _sp.TryResolveProcessedFolderIdAsync(ct);
				if (!string.IsNullOrWhiteSpace(processedFolderId))
				{
					await _sp.MoveItemAsync(selected.DriveId, selected.ItemId, processedFolderId!, ct);
					_fileLog.Info($"Lab {lab.LabId}: moved SharePoint file to processed folder.");
					step130.Status = "SUCCESS";
				}
				else
				{
					step130.Status = "SKIPPED";
					step130.ErrorMessage = fromUpload
						? "Uploaded in the AR Workbench; there is no SharePoint file to move."
						: "Processed folder not configured or not resolved.";
				}
				step130.EndTimeIST = _processLog.NowIST();
				await _processLog.StepEndAsync(runCtx, step130, ct);
				activeStep = null;

				runRow.OverallStatus = "SUCCESS";
				runRow.Notes = $"Saved LineLevel='{lineOutPath}', ClaimLevel='{claimOutPath}', ModeMedian='{modeMedianOutPath}'. OutputUpload={outputUploadResult.Summary}."; await _processLog.CompleteRunAsync(runCtx, runRow, ct);
				await NotifyCompletedAsync(
							lab,
							runCtx.RunId,
							weekFolder,
							limsMaster.LimsRows,
							bulkOutcomes,
							ct);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex) when (IsFileLockException(ex))
			{
				// A required file is temporarily locked by another process (e.g. the downstream
				// watcher holding a previous output file). Treat this as transient: skip the file
				// for THIS run and let the next poll retry it. Do not mark ERROR, do not raise an
				// Error_Log row, and do not send a failure notification.
				// An upload is not retried by the next poll - its request closes below - so it says to upload again.
				var skipMsg = fromUpload
					? $"File locked by another process; the uploaded file was not loaded. Upload it again. {ex.Message}"
					: $"File locked by another process; skipping this run and retrying on the next run. {ex.Message}";

				try
				{
					if (activeStep != null && string.Equals(activeStep.Status, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
					{
						activeStep.EndTimeIST = _processLog.NowIST();
						activeStep.Status = "SKIPPED";
						activeStep.ErrorCode ??= "FILE_LOCKED_RETRY";
						activeStep.ErrorMessage ??= ex.Message;
						await _processLog.StepEndAsync(runCtx, activeStep, ct);
					}
				}
				catch { }

				_logger.LogWarning(ex, "Lab {LabId}: file locked by another process; skipping this run (will retry next run).", lab.LabId);
				_fileLog.Warn($"Lab {lab.LabId}: {skipMsg}");

				// IMPORTANT: leave the SharePoint file status unprocessed (no PROCESSED/ERROR upsert)
				// so IsProcessedAsync stays false and the file is picked up again next run.
				try
				{
					runRow.OverallStatus = "SKIPPED";
					runRow.Notes = skipMsg;
					await _processLog.CompleteRunAsync(runCtx, runRow, ct);
				}
				catch { }

				try
				{
					MasterProcessorLogCsv.Append(
						folder: masterLogFolder,
						localNow: runLocalNow,
						labId: lab.LabId,
						labName: lab.LabName,
						sourceFileName: selected?.Name ?? "",
						sourceFileLocation: selected?.SharePointPath ?? "",
						status: "Skipped",
						message: skipMsg,
						claimOutput: "",
						lineOutput: "");
				}
				catch { }

				try
				{
					await TryWriteAndUploadFileStatusLogAsync(lab, selected, siteDriveId, status: "Skipped", outputLocation: "", logMessage: skipMsg, ct: ct);
				}
				catch { }
			}
			catch (Exception ex)
			{
				// If a step was started but not ended, mark it as FAILED
				try
				{
					if (activeStep != null && string.Equals(activeStep.Status, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
					{
						activeStep.EndTimeIST = _processLog.NowIST();
						activeStep.Status = "FAILED";
						activeStep.ErrorCode ??= "STEP_FAILED";
						activeStep.ErrorMessage ??= ex.Message;
						activeStep.ErrorDetail ??= ex.ToString();
						await _processLog.StepEndAsync(runCtx, activeStep, ct);
					}
				}
				catch { }

				_logger.LogError(ex, "Lab {LabId}: error processing SharePoint file.", lab.LabId);
				_fileLog.Error($"Lab {lab.LabId}: error processing SharePoint file.", ex);

				// These failures can clear up without the file changing (a LIMS file arriving, SharePoint
				// recovering), so the file is still retried every poll - but the alert goes out once: the
				// same error on the same version of the file was already posted to Teams.
				// A re-run is an explicit request, so its outcome is always reported.
				var alreadyAlerted = rerun is null
					&& previousFileStatus is { } lastAttempt
					&& string.Equals(lastAttempt.Status, "ERROR", StringComparison.OrdinalIgnoreCase)
					&& string.Equals(lastAttempt.StatusMessage, ex.Message, StringComparison.Ordinal);

				// Before the status and log writes below: one of them failing must not lose the alert.
				if (alreadyAlerted)
					_fileLog.Info($"Lab {lab.LabId}: same error as the previous attempt on this file; Teams alert not repeated.");
				else
					await NotifyProcessingErrorAsync(lab, ex.Message, selected?.Name, selected?.SharePointPath, ct);

				if (selected != null)
				{
					await _status.UpsertStatusAsync(
						selected.LabId, selected.DriveId, selected.ItemId, selected.ETagKey,
						selected.Name, selected.SharePointPath, selected.LastModifiedUtc,
						status: "ERROR",
						statusMessage: ex.Message,
						processedAtUtc: null,
						ct: ct,
						errorLogInfo: ex.ToString());
				}

				// Error_Log entry for unexpected exceptions
				try
				{
					var misrouted = ex is LabRoutingException;

					await _processLog.LogErrorAsync(runCtx, new ErrorLogRow
					{
						Severity = "ERROR",
						StepName = stepSeq > 0 ? $"Step {stepSeq}" : "Unhandled",
						ErrorCode = misrouted ? LabRoutingException.ErrorCode : "UNHANDLED_EXCEPTION",
						ErrorSummary = ex.Message,
						FileName = selected?.Name,
						FilePath = selected?.SharePointPath,
						RecommendedAction = misrouted
							? "Nothing was written to the other database. Fix the lab's LabDbConnectionKey or its Key Vault secret so it names the lab's own database, then rerun."
							: "Check ErrorDetail and fix the underlying failure, then rerun.",
						OwnerTeam = "LRN",
						Status = "OPEN"
					}, ct);
					runRow.TotalErrors += 1;
				}
				catch { }

				try
				{
					runRow.OverallStatus = "FAILED";
					runRow.Notes = ex.Message;
					await _processLog.CompleteRunAsync(runCtx, runRow, ct);
				}
				catch { }

				await TryWriteAndUploadFileStatusLogAsync(lab, selected, siteDriveId, status: "Failed", outputLocation: _opt.ErrorFolder, logMessage: ex.Message, ct: ct);

				MasterProcessorLogCsv.Append(
					folder: masterLogFolder,
					localNow: runLocalNow,
					labId: lab.LabId,
					labName: lab.LabName,
					sourceFileName: selected?.Name ?? "",
					sourceFileLocation: selected?.SharePointPath ?? "",
					status: "Failed",
					message: ex.Message,
					claimOutput: "",
					lineOutput: "");
			}
			finally
			{
				// Whatever happened above - success, skip, lock, failure - the staging folder does
				// not outlive the run. It is set to null once the normal path has already removed
				// it, so this only fires when the run ended early and left it behind.
				if (stagingFolder != null)
				{
					_fileLog.Info($"Lab {lab.LabId}: removing staging folder left by an incomplete run -> {stagingFolder}");
					TryDeleteDirectory(stagingFolder);
				}

				// The same for the downloaded workbook and the RAW CSVs. A successful run has already
				// moved the workbook to LRN-RAWFILE\Archive and deleted the CSVs, so these only fire
				// for a run that failed or stopped early - its working copies of the lab's claims are
				// not left on disk for the next person to find (HIPAA MF-02/03). The workbook is still
				// on SharePoint; a rerun downloads it again.
				if (rawDownloadPath != null)
					TryDelete(rawDownloadPath);

				if (!_opt.KeepRawCsvExports)
				{
					if (lineRawPath != null) TryDelete(lineRawPath);
					if (claimRawPath != null) TryDelete(claimRawPath);
				}

				// The uploaded workbook does not rest in LRNMaster once its run is over, however it
				// ended: a successful run has archived its own copy, and a failed one needs the user to
				// fix and upload the file again anyway.
				if (fromUpload)
					await _uploads.PurgeContentAsync(uploadId!.Value, ct);

				// In the finally rather than on the success path because every early exit above is
				// a `continue`, which runs this block. A claimed request that never gets an outcome
				// blocks the lab from being re-run again, so it has to be closed on every path.
				if (rerun is not null)
				{
					await _rerunRequests.CompleteAsync(
						rerun.RerunRequestId,
						runCtx.RunId,
						runRow.OverallStatus ?? "UNKNOWN",
						runRow.Notes,
						ct);
				}
			}
		}

		// Only this instance's labs are claimed (ClaimPendingAsync), so every claimed request was
		// matched by the loop above and closed in its finally. Requests for labs no instance runs are
		// closed by CloseUnclaimedOrphansAsync at the start of the pass.

		// Upload the daily master processor log once per run (client requirement)
		await TryUploadMasterProcessorLogAsync(runLocalNow, masterLogFolder, ct);
	}

	/// <summary>
	/// File status for a version of a master file that failed schema validation. Unlike a plain
	/// ERROR it is not retried by the schedule: the same bytes fail the same way, so the pre-run check
	/// skips the file until it changes on SharePoint (new ETag) or a re-run clears the marker.
	/// </summary>
	private const string SchemaErrorStatus = "SCHEMA_ERROR";

	private async Task NotifyProcessingErrorAsync(LabFileMap lab, string errorMessage, string? fileName, string? filePath, CancellationToken ct)
	{
		var title = "LRN : Master File Processor";

		var parts = new List<string>
		{
			$"⚠️ Error while processing files for the **{lab.LabName}** lab."
		};

		if (!string.IsNullOrWhiteSpace(fileName))
			parts.Add($"📄 File: {fileName}");

		if (!string.IsNullOrWhiteSpace(filePath))
			parts.Add($"📁 Source: {filePath}");

		// A schema failure joins one message per level with " | "; each gets its own line so the
		// level it is about stands out.
		var errorLines = errorMessage
			.Split(" | ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(EmphasizeLevelNames);
		parts.Add("❌ Error: " + string.Join(Environment.NewLine + Environment.NewLine, errorLines));

		await TrySendTeamNotificationAsync(title, string.Join(Environment.NewLine + Environment.NewLine, parts), ct);
	}

	/// <summary>
	/// Teams card markdown: bolds the level an error message is about (Line Level / Claim Level at
	/// the start of the message) and every standalone mention of LIMS. Sheet-name candidates later in
	/// the message are left plain, so only the subject of the error is emphasized.
	/// </summary>
	private static string EmphasizeLevelNames(string message)
	{
		var text = Regex.Replace(message, @"^(LineLevel|Line Level)\b", "**Line Level**", RegexOptions.IgnoreCase);
		text = Regex.Replace(text, @"^(ClaimLevel|Claim Level)\b", "**Claim Level**", RegexOptions.IgnoreCase);
		return Regex.Replace(text, @"(?<![\w*])LIMS(?![\w*])", "**LIMS**");
	}

	/// <summary>
	/// Teams message for a finished lab run. The run loads the LIMS master and the line/claim level
	/// data into the lab's master tables (no files are handed out), so the card says which tables
	/// were copied for which week under which Run ID.
	/// </summary>
	private async Task NotifyCompletedAsync(
		LabFileMap lab,
		string runId,
		string weekFolder,
		long? limsRows,
		IReadOnlyList<LineClaimImportOutcome> bulkOutcomes,
		CancellationToken ct)
	{
		var title = "LRN : Master File Processor";

		var lims = limsRows.HasValue
			? $"✅ **LIMS Master**: copied ({limsRows.Value:N0} rows)"
			: "⚠️ **LIMS Master**: not copied";
		var claim = DescribeLoad("**Claim Level**", FileTypes.ClaimLevel, bulkOutcomes);
		var line = DescribeLoad("**Line Level**", FileTypes.LineLevel, bulkOutcomes);

		var allCopied = limsRows.HasValue
			&& bulkOutcomes.All(o => o.Succeeded && !o.Skipped);

		var headline = allCopied
			? $"🟢 **{lab.LabName}**: **LIMS** master, **claim level** and **line level** data copied to master."
			: $"🟡 **{lab.LabName}**: master copy finished with items needing attention.";

		var lines = new List<string>
		{
			headline,
			$"📅 Week: {weekFolder}",
			$"🆔 Run ID: {runId}",
			lims,
			claim,
			line
		};

		await TrySendTeamNotificationAsync(title, string.Join(Environment.NewLine + Environment.NewLine, lines), ct);
	}

	private static string DescribeLoad(string label, string fileType, IReadOnlyList<LineClaimImportOutcome> outcomes)
	{
		var o = outcomes.FirstOrDefault(x => string.Equals(x.FileType, fileType, StringComparison.OrdinalIgnoreCase));
		if (o is null)
			return $"⚠️ {label}: not copied";
		if (!o.Succeeded)
			return $"❌ {label}: failed";
		if (o.Skipped)
			return $"⏭️ {label}: skipped";
		return $"✅ {label}: copied ({o.RowsCopied:N0} rows)";
	}

	private static string CombineNotificationPath(string folderOrPath, string fileName)
	{
		if (string.IsNullOrWhiteSpace(folderOrPath))
			return fileName;

		var normalizedFolder = folderOrPath.Replace('\\', '/');
		if (normalizedFolder.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
			return normalizedFolder;

		if (normalizedFolder.Contains('/'))
			return normalizedFolder.TrimEnd('/') + "/" + fileName;

		return Path.Combine(folderOrPath, fileName);
	}

	private string ToSharePointNotificationUrl(string pathOrUrl)
	{
		if (string.IsNullOrWhiteSpace(pathOrUrl))
			return string.Empty;

		var normalized = pathOrUrl.Replace('\\', '/').Trim();

		if (Uri.TryCreate(normalized, UriKind.Absolute, out _))
			return normalized;

		if (Regex.IsMatch(normalized, @"^[a-zA-Z]:/"))
			return normalized;

		var sharePointSection = GetSharePointNotificationSection();
		var hostname = sharePointSection["Hostname"];
		var sitePath = sharePointSection["SitePath"];
		var driveName = sharePointSection["DriveName"] ?? "Shared Documents";

		if (string.IsNullOrWhiteSpace(hostname) || string.IsNullOrWhiteSpace(sitePath))
			return normalized;

		var relativePath = NormalizeDriveRelativePath(normalized, driveName);
		var host = hostname!.StartsWith("http", StringComparison.OrdinalIgnoreCase)
			? hostname.TrimEnd('/')
			: "https://" + hostname.Trim().TrimEnd('/');

		var encodedPath = JoinUrlSegments(sitePath!, driveName, relativePath);
		return host + "/" + encodedPath;
	}

	private IConfigurationSection GetSharePointNotificationSection()
	{
		var root = _configuration.GetSection("SharePoint");
		if (root.Exists())
			return root;

		return _configuration.GetSection("MasterFileProcessor:SharePoint");
	}

	private static string NormalizeDriveRelativePath(string path, string driveName)
	{
		if (string.IsNullOrWhiteSpace(path))
			return string.Empty;

		var normalized = path.Replace('\\', '/').Trim().Trim('/');
		var markers = new[]
		{
			driveName.Trim('/'),
			"Shared Documents"
		};

		foreach (var marker in markers.Where(x => !string.IsNullOrWhiteSpace(x)))
		{
			var prefix = marker + "/";
			if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				return normalized.Substring(prefix.Length).Trim('/');
		}

		return normalized;
	}

	private static string JoinUrlSegments(params string[] parts)
	{
		return string.Join(
			"/",
			parts
				.Where(p => !string.IsNullOrWhiteSpace(p))
				.SelectMany(p => p.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
				.Select(Uri.EscapeDataString));
	}

	private async Task TrySendTeamNotificationAsync(string title, string message, CancellationToken ct)
	{
		if (!IsTeamsNotificationEnabled())
		{
			_fileLog.Info($"Teams notification skipped by config. Title='{title}'");
			return;
		}

		try
		{
			await _teamsNotifier.SendAsync(new TeamsNotification
			{
				Title = title,
				Message = message
			}, ct);

			_fileLog.Info($"Teams notification sent. Title='{title}'");
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Failed to send Teams notification. Title={Title}", title);
			_fileLog.Warn($"Failed to send Teams notification. Title='{title}'. Error='{ex.Message}'");
		}
	}

	private static string ResolveNotificationOutputLocation(string outputUploadResult, string processedOutFolder)
	{
		const string uploadedPrefix = "UPLOADED -> ";

		if (!string.IsNullOrWhiteSpace(outputUploadResult) &&
			outputUploadResult.StartsWith(uploadedPrefix, StringComparison.OrdinalIgnoreCase))
		{
			return outputUploadResult.Substring(uploadedPrefix.Length).Trim();
		}

		return processedOutFolder;
	}

	private static string BuildSchemaErrorMessage(
		SchemaValidationResult lineValidation,
		SchemaValidationResult claimValidation,
		string lineCandidates,
		string claimCandidates)
	{
		var parts = new List<string>();

		if (lineValidation.SheetUsed == null)
			parts.Add($"LineLevel sheet not found. Candidates: {lineCandidates}");
		else if (lineValidation.MissingRequiredColumns.Count > 0)
			parts.Add($"LineLevel missing columns: {string.Join(", ", lineValidation.MissingRequiredColumns)} (sheet='{lineValidation.SheetUsed}')");

		if (claimValidation.SheetUsed == null)
			parts.Add($"ClaimLevel sheet not found. Candidates: {claimCandidates}");
		else if (claimValidation.MissingRequiredColumns.Count > 0)
			parts.Add($"ClaimLevel missing columns: {string.Join(", ", claimValidation.MissingRequiredColumns)} (sheet='{claimValidation.SheetUsed}')");

		return string.Join(" | ", parts);
	}

	private void MoveToErrorFolder(string stagingPath, string msg)
	{
		try
		{
			Directory.CreateDirectory(_opt.ErrorFolder);

			var name = Path.GetFileNameWithoutExtension(stagingPath);
			var ext = Path.GetExtension(stagingPath);
			var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

			var destXlsx = Path.Combine(_opt.ErrorFolder, $"{name}_{ts}{ext}");
			if (File.Exists(destXlsx)) File.Delete(destXlsx);
			File.Move(stagingPath, destXlsx);

			var destTxt = Path.Combine(_opt.ErrorFolder, $"{name}_{ts}.error.txt");
			File.WriteAllText(destTxt, msg);

			_fileLog.Warn($"Moved file to error folder: {destXlsx}");
		}
		catch (Exception ex)
		{
			_fileLog.Error("Failed to move file to error folder.", ex);
		}
	}

	private async Task TryWriteAndUploadFileStatusLogAsync(
		LabFileMap lab,
		SharePointDownloader.SelectedFile? selected,
		string? siteDriveId,
		string status,
		string outputLocation,
		string logMessage,
		CancellationToken ct)
	{
		try
		{
			var localFolder = string.IsNullOrWhiteSpace(_opt.FileStatusLogLocalFolder)
				? Path.Combine(_opt.ReportOutputsRoot, "FileStatusLogs")
				: _opt.FileStatusLogLocalFolder;

			localFolder = ResolvePath(localFolder);

			var importedLocal = DateTime.Now;
			var fileName = selected?.Name ?? "";

			var localLogPath = FileStatusLogCsv.Write(
				folder: localFolder,
				labId: lab.LabId,
				labName: lab.LabName,
				importedLocal: importedLocal,
				fileName: fileName,
				status: status,
				outputLocation: outputLocation,
				logMessage: logMessage);

			_fileLog.Info($"Lab {lab.LabId}: file status log written: {localLogPath}");

			// FIX: Upload even if selected == null; use site driveId (resolved once)
			if (IsSharePointFileUploadEnabled() && _opt.SharePoint.Enabled && _opt.SharePoint.UploadFileStatusLog
				&& !string.IsNullOrWhiteSpace(_opt.SharePoint.FileStatusLogUploadFolderPath))
			{
				var driveId = siteDriveId;
				if (string.IsNullOrWhiteSpace(driveId))
				{
					driveId = await _sp.TryGetDriveIdAsync(ct);
				}

				if (string.IsNullOrWhiteSpace(driveId))
				{
					_fileLog.Warn("File status log upload skipped: unable to resolve SharePoint driveId.");
					return;
				}

				var spFolder = _opt.SharePoint.FileStatusLogUploadFolderPath.Trim().Trim('/');

				// If configured as ImportLogs root, expand to year/month folder path
				if (spFolder.EndsWith("ImportLogs", StringComparison.OrdinalIgnoreCase))
				{
					spFolder = FileStatusLogCsv.GetSharePointFolderPath(importedLocal);
				}

				await _sp.UploadFileToFolderPathAsync(
					driveId: driveId!,
					folderPath: spFolder,
					localFilePath: localLogPath,
					uploadFileName: Path.GetFileName(localLogPath),
					ct: ct);

				_fileLog.Info($"Lab {lab.LabId}: file status log uploaded to SharePoint folder '{spFolder}'.");
			}
		}
		catch (Exception ex)
		{
			_fileLog.Error("Failed to write/upload file status log.", ex);
		}
	}

	private async Task<OutputUploadResult> TryUploadOutputsAsync(
		LabFileMap lab,
		SharePointDownloader.SelectedFile selected,
		DateTime runLocalNow,
		string claimOutPath,
		string lineOutPath,
		string modeMedianOutPath,
		CancellationToken ct)
	{
		var result = new OutputUploadResult();

		try
		{
			var sp = _opt.SharePoint;
			if (!IsSharePointFileUploadEnabled() || !sp.Enabled || !sp.UploadOutputs)
			{
				result.Summary = "SKIPPED";
				return result;
			}

			if (string.IsNullOrWhiteSpace(sp.OutputUploadFolderPath))
			{
				result.Summary = "SKIPPED (OutputUploadFolderPath empty)";
				return result;
			}

			// An AR Workbench upload carries the site drive only when it resolved this poll.
			if (string.IsNullOrWhiteSpace(selected.DriveId))
			{
				result.Summary = "SKIPPED (SharePoint drive not resolved)";
				return result;
			}

			var year = TryParseYearFromSharePointPath(selected.SharePointPath)
				?? runLocalNow.ToString("yyyy", CultureInfo.InvariantCulture);

			var (monthFolder, weekFolder) = ParseMonthAndDateFolder(selected.SharePointPath);

			var destFolder = CombineSpPath(sp.OutputUploadFolderPath, lab.LabName, year, monthFolder, weekFolder);

			result.ClaimFile = await _sp.UploadFileToFolderPathWithLinkAsync(
				driveId: selected.DriveId,
				folderPath: destFolder,
				localFilePath: claimOutPath,
				uploadFileName: Path.GetFileName(claimOutPath),
				ct: ct);

			result.LineFile = await _sp.UploadFileToFolderPathWithLinkAsync(
				driveId: selected.DriveId,
				folderPath: destFolder,
				localFilePath: lineOutPath,
				uploadFileName: Path.GetFileName(lineOutPath),
				ct: ct);

			if (File.Exists(modeMedianOutPath))
			{
				await _sp.UploadFileToFolderPathAsync(
					driveId: selected.DriveId,
					folderPath: destFolder,
					localFilePath: modeMedianOutPath,
					uploadFileName: Path.GetFileName(modeMedianOutPath),
					ct: ct);
			}

			_fileLog.Info($"Lab {lab.LabId}: output files uploaded to SharePoint folder '{destFolder}'.");
			result.Summary = $"UPLOADED -> {destFolder}";
			return result;
		}
		catch (Exception ex)
		{
			_fileLog.Error($"Lab {lab.LabId}: failed to upload output files to SharePoint.", ex);
			result.Summary = "UPLOAD_FAILED";
			return result;
		}
	}

	private async Task TryUploadMasterProcessorLogAsync(DateTime runLocalNow, string masterLogFolder, CancellationToken ct)
	{
		try
		{
			var sp = _opt.SharePoint;
			if (!IsSharePointFileUploadEnabled() || !sp.Enabled || !sp.UploadMasterProcessorLog)
				return;

			if (string.IsNullOrWhiteSpace(sp.MasterProcessorLogUploadFolderPath))
				return;

			var logFileName = MasterProcessorLogCsv.GetDailyFileName(runLocalNow);
			var localPath = Path.Combine(masterLogFolder, logFileName);

			if (!File.Exists(localPath))
				return;

			var driveId = await _sp.TryGetDriveIdAsync(ct);
			if (string.IsNullOrWhiteSpace(driveId))
				return;

			await _sp.UploadFileToFolderPathAsync(
				driveId: driveId!,
				folderPath: sp.MasterProcessorLogUploadFolderPath,
				localFilePath: localPath,
				uploadFileName: logFileName,
				ct: ct);

			_fileLog.Info($"Master processor log uploaded to SharePoint folder '{sp.MasterProcessorLogUploadFolderPath}' as '{logFileName}'.");
		}
		catch (Exception ex)
		{
			_fileLog.Error("Failed to upload master processor log to SharePoint.", ex);
		}
	}
	private static string CombineSpPath(params string[] parts)
	{
		var clean = parts
			.Where(p => !string.IsNullOrWhiteSpace(p))
			.Select(p => p.Trim().Trim('/').Trim('\\'))
			.Where(p => p.Length > 0);
		return string.Join("/", clean);
	}

	/// <summary>
	/// Describes an AR Workbench upload the way a SharePoint lookup describes the week's file, so the
	/// rest of the run needs no second path. The "SharePoint path" is synthetic and shaped like the
	/// real week-folder layout (…/&lt;yyyy&gt;/&lt;MM.Month&gt;/&lt;MM.dd.yyyy - MM.dd.yyyy&gt;/&lt;file&gt;),
	/// built from the period the user chose, so the year, month and week folders - and with them the
	/// output file names, the week folder of the bulk-load log and the snapshot week range - come out
	/// exactly as for a SharePoint file of that week. The item id keeps the file-status rows of
	/// uploads apart from SharePoint items; the drive is the site drive, for the output upload.
	/// </summary>
	private static SharePointDownloader.SelectedFile BuildUploadedSelectedFile(
		LabFileMap lab,
		LRN.MasterFileProcessorWorker.ProcessLogging.MasterFileUpload upload,
		string? siteDriveId)
	{
		var start = upload.PeriodStart.Date;
		var end = upload.PeriodEnd.Date;
		var inv = CultureInfo.InvariantCulture;

		var monthFolder = $"{start:MM}.{start.ToString("MMMM", inv)}";
		var weekFolder = $"{start.ToString("MM.dd.yyyy", inv)} - {end.ToString("MM.dd.yyyy", inv)}";
		var fileName = Path.GetFileName(upload.FileName);

		return new SharePointDownloader.SelectedFile(
			LabId: lab.LabId,
			DriveId: siteDriveId ?? "",
			ItemId: $"ARWB-UPLOAD-{upload.UploadId}",
			Name: fileName,
			ETagKey: upload.FileSha256,
			LastModifiedUtc: new DateTimeOffset(DateTime.SpecifyKind(upload.UploadedOn, DateTimeKind.Utc)),
			SharePointPath: CombineSpPath("AR Workbench Upload", lab.LabName, start.ToString("yyyy", inv), monthFolder, weekFolder, fileName));
	}

	private static (string MonthFolder, string DateFolder) ParseMonthAndDateFolder(string sharePointPath)
	{
		var parts = sharePointPath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0)
			return ("UnknownMonth", "UnknownDate");

		string monthFolder = "UnknownMonth";
		string weekFolder = "UnknownDate";

		for (int i = 0; i < parts.Length; i++)
		{
			var normalized = NormalizeFolderLabel(parts[i]);

			if (monthFolder == "UnknownMonth" && LooksLikeMonthFolder(normalized))
			{
				monthFolder = parts[i];
				if (i + 1 < parts.Length)
				{
					var nextNormalized = NormalizeFolderLabel(parts[i + 1]);
					if (LooksLikeWeekFolder(nextNormalized))
						weekFolder = parts[i + 1];
				}
				break;
			}
		}

		if (monthFolder == "UnknownMonth" && parts.Length >= 3)
			monthFolder = parts[^3];

		if (weekFolder == "UnknownDate" && parts.Length >= 2)
			weekFolder = parts[^2];

		return (monthFolder, weekFolder);
	}

	private static string? TryParseYearFromSharePointPath(string sharePointPath)
	{
		var parts = sharePointPath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		foreach (var p in parts)
		{
			var normalized = NormalizeFolderLabel(p);
			var m = Regex.Match(normalized, @"(?<!\d)(20\d{2})(?!\d)");
			if (m.Success)
				return m.Groups[1].Value;
		}
		return null;
	}

	private static string NormalizeFolderLabel(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return string.Empty;

		value = value.Trim().Trim('/');
		value = Regex.Replace(value, @"^\d+\s*\.\s*", "");
		value = Regex.Replace(value, @"\s+", " ").Trim();
		return value;
	}

	private static bool LooksLikeMonthFolder(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return false;

		if (Regex.IsMatch(value, @"^(0?[1-9]|1[0-2])\s*\.\s*[A-Za-z]+", RegexOptions.IgnoreCase))
			return true;

		if (Regex.IsMatch(value, @"^(January|February|March|April|May|June|July|August|September|October|November|December)$", RegexOptions.IgnoreCase))
			return true;

		return false;
	}

	private static bool LooksLikeWeekFolder(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return false;

		return Regex.IsMatch(value, @"\d{1,2}\.\d{1,2}\.\d{4}\s*-\s*\d{1,2}\.\d{1,2}(\.\d{4})?", RegexOptions.IgnoreCase);
	}

	// NorthWest (LabId 20) keeps line-level data in two sheets ("Webpm LineLevel" and
	// "Daq Line Level"). Both must be combined into a single line-level CSV. Spacing varies
	// between "LineLevel" and "Line Level", so all variants are listed as candidates; the
	// exporter/validator match only the sheets that actually exist.
	private const string NorthWestLineSheetCandidates =
		"Webpm LineLevel,Webpm Line Level,Daq LineLevel,Daq Line Level,Line Level,LineLevel";

	private string GetEffectiveLineSheetCandidates(LabFileMap lab)
	{
		if (!string.IsNullOrWhiteSpace(lab.LineLevelSheetNames))
			return lab.LineLevelSheetNames;

		// Fall back to the known multi-sheet layout for NorthWest even when the lab config
		// does not set LineLevelSheetNames, so both sheets are still picked up.
		if (IsNorthWestLab(lab))
			return NorthWestLineSheetCandidates;

		return _opt.SheetName;
	}

	/// <summary>
	/// Line-level sheet candidates resolved against the sheets the workbook ACTUALLY contains.
	/// <para>
	/// NorthWest deliveries are inconsistent: usually "Webpm Line Level" + "Daq Line Level", but
	/// sometimes one system's prefix is dropped and the sheet arrives as plain "Line Level" (or
	/// "LineLevel"). Matching a fixed candidate list silently skipped that unprefixed sheet, so
	/// half the data was lost. Every sheet whose name ends with Line Level / LineLevel -- with or
	/// without a system prefix -- is therefore taken from the workbook itself.
	/// </para>
	/// <para>
	/// A line level split into period sheets ("Webpm Linelevel 2026" + "Webpm Linelevel 2025") is
	/// loaded in full: every period sheet is taken (LineLevelSheetResolver). This applies to any lab -
	/// a lab that normally sends one sheet switches to discovery as soon as its workbook carries a
	/// dated line-level sheet.
	/// </para>
	/// Falls back to the static candidate list when nothing matches, so behavior is unchanged for
	/// labs and files that do not use this naming.
	/// </summary>
	private string GetEffectiveLineSheetCandidates(LabFileMap lab, string workbookPath)
	{
		var configured = GetEffectiveLineSheetCandidates(lab);
		var multiSheetLab = IsNorthWestLab(lab) || !string.IsNullOrWhiteSpace(lab.LineLevelSheetNames);

		List<string> workbookSheets;
		try
		{
			workbookSheets = ExcelCsvExporter.ListSheetNamesInOrder(workbookPath);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Lab {LabId}: could not list workbook sheets; using configured line-level candidates.", lab.LabId);
			return configured;
		}

		// Single-sheet labs keep the configured list unless this workbook splits the line level by period.
		if (!multiSheetLab && !workbookSheets.Any(LineLevelSheetResolver.HasPeriod))
			return configured;

		var selected = LineLevelSheetResolver.Select(workbookSheets, out var ignored);

		if (selected.Count == 0)
			return configured;

		// When prefixed sheets identify two or more source systems, a bare "Line Level" sheet alongside
		// them is ambiguous (likely a rollup) and is excluded rather than double-counted.
		if (ignored.Count > 0)
		{
			_logger.LogInformation(
				"Lab {LabId}: ignoring unprefixed line-level sheet(s) [{Ignored}] because prefixed sheets [{Prefixed}] are present.",
				lab.LabId,
				string.Join(", ", ignored),
				string.Join(", ", selected));
		}

		_logger.LogInformation(
			"Lab {LabId}: line-level sheets resolved from workbook -> [{Sheets}].",
			lab.LabId,
			string.Join(", ", selected));

		_fileLog.Info($"Lab {lab.LabId}: line-level sheets resolved from workbook -> [{string.Join(", ", selected)}]");

		return string.Join(",", selected);
	}

	/// <summary>
	/// Per-level CSV output switches for a lab, read from its <c>*FieldMappings.json</c>.
	/// <para>
	/// A level produces its CSV when the mapping says <c>Enabled</c> AND <c>CreateCsv</c>. The two
	/// levels are fully independent - line level on with claim level off is supported, and vice
	/// versa. When the mapping cannot be read at all, both default to true so behaviour is
	/// unchanged for any lab that has not opted in.
	/// </para>
	/// </summary>
	private (bool Line, bool Claim) ResolveCsvOutputToggles(LabFileMap lab)
	{
		// Precedence, most specific first:
		//   1. MasterFileProcessor:Labs[] -> CreateLineLevelCsv / CreateClaimLevelCsv   (this lab)
		//   2. MasterFileProcessor       -> CreateLineLevelCsv / CreateClaimLevelCsv   (all labs)
		//   3. Schemas/LabMappings/<Lab>FieldMappings.json -> <Level>.CreateCsv
		//   4. true
		// appsettings wins so the switch lives where the rest of this worker is configured.
		bool line = lab.CreateLineLevelCsv ?? _opt.CreateLineLevelCsv;
		bool claim = lab.CreateClaimLevelCsv ?? _opt.CreateClaimLevelCsv;

		var lineFromAppSettings = lab.CreateLineLevelCsv.HasValue || !_opt.CreateLineLevelCsv;
		var claimFromAppSettings = lab.CreateClaimLevelCsv.HasValue || !_opt.CreateClaimLevelCsv;

		try
		{
			var mappingFolder = ResolvePath(_lineClaimOptions.LabMappingsFolder);
			var mapping = _labRegistry.TryGetMapping(lab.LabId, mappingFolder);

			if (mapping is not null)
			{
				static bool Produces(LevelMapping? level) => level is null || (level.Enabled && level.CreateCsv);

				// Only consult the mapping where appsettings has not already made the call.
				if (!lineFromAppSettings) line = Produces(mapping.LineLevel);
				if (!claimFromAppSettings) claim = Produces(mapping.ClaimLevel);
			}
		}
		catch (Exception ex)
		{
			// A mapping problem must not stop the file being processed; appsettings still applies.
			_logger.LogWarning(ex, "Lab {LabId}: could not read the lab mapping for CSV toggles; using appsettings values.", lab.LabId);
		}

		_logger.LogInformation(
			"Lab {LabId}: CSV output -> LineLevel={Line}, ClaimLevel={Claim} " +
			"(set MasterFileProcessor:CreateLineLevelCsv / CreateClaimLevelCsv, or the same keys inside this lab's Labs[] entry).",
			lab.LabId, line, claim);

		return (line, claim);
	}

	/// <summary>
	/// Caps a value to fit a fixed-width log column, marking it so a reader knows it was cut.
	/// </summary>
	private static string? Truncate(string? value, int maxLength)
	{
		if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
			return value;

		const string suffix = "... [truncated]";
		return value[..(maxLength - suffix.Length)] + suffix;
	}

	// ======================================================================================
	// LabDatabase source (MasterDataSource = "LabDatabase")
	// ======================================================================================

	/// <summary>
	/// Asks the gate whether this lab has a new, Completed upstream run to ingest.
	/// <para>
	/// A gate failure is a SKIP, never a load. If LrnFileStatus cannot be read we do not know
	/// whether the tables are mid-refresh, and loading on that basis is exactly the case the gate
	/// exists to prevent - the destination truncates first, so a half-written source becomes a
	/// half-published week.
	/// </para>
	/// </summary>
	private async Task<LRN.MasterFileProcessorWorker.Database.SourceRunDecision> EvaluateLabDatabaseGateAsync(
		LabFileMap lab, CancellationToken ct, bool ignoreAlreadyIngested = false)
	{
		try
		{
			var connectionString = ResolveLabConnectionStringOrThrow(lab);

			// Readiness is all three, always: the processor starts on a RunID only once LIS,
			// LINELEVEL and CLAIMLEVEL have all completed for it. Which tables THIS lab happens to
			// read does not change when the upstream run is finished.
			var requiredFileTypes = LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.AllFileTypes;

			// Progress is tracked only for what this lab actually loads. Marking a file type it
			// never loads would leave that marker permanently behind and re-trigger every poll.
			var ingestFileTypes = new List<string>();
			if (!string.IsNullOrWhiteSpace(lab.LineLevelSourceTable))
				ingestFileTypes.Add(LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.FileTypes.LineLevel);
			if (!string.IsNullOrWhiteSpace(lab.ClaimLevelSourceTable))
				ingestFileTypes.Add(LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.FileTypes.ClaimLevel);
			if (!string.IsNullOrWhiteSpace(lab.LimsSourceTable))
				ingestFileTypes.Add(LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.FileTypes.Lis);

			if (ingestFileTypes.Count == 0)
			{
				return LRN.MasterFileProcessorWorker.Database.SourceRunDecision.Skip(
					$"MasterDataSource is LabDatabase but no source tables are configured for lab {lab.LabId}.");
			}

			return await _labRunGate.DecideAsync(
				lab.LabId, connectionString, requiredFileTypes, ingestFileTypes, ct, ignoreAlreadyIngested);
		}
		// A connection to another lab's database is not "try again next poll": it fails the run (MF-05).
		catch (Exception ex) when (ex is not LabRoutingException)
		{
			_logger.LogError(ex, "Lab {LabId}: could not read the source run status; skipping this poll.", lab.LabId);
			_fileLog.Error($"Lab {lab.LabId}: could not read the source run status; skipping this poll.", ex);

			return LRN.MasterFileProcessorWorker.Database.SourceRunDecision.Skip(
				$"could not read LrnFileStatus: {ex.Message}");
		}
	}

	/// <summary>
	/// Records the upstream run as ingested, once its rows are committed.
	/// <para>
	/// Never throws. The data is already in by this point; failing the run over a marker write
	/// would turn a successful load into a reported failure. The cost of losing the marker is one
	/// repeated load on the next poll, which the truncate makes harmless.
	/// </para>
	/// </summary>
	private async Task TryMarkSourceRunIngestedAsync(
		LabFileMap lab, string? sourceRunId, string? workerRunId,
		IReadOnlyList<(string FileType, long Rows)> loaded, CancellationToken ct)
	{
		if (!lab.UsesLabDatabaseSource || string.IsNullOrWhiteSpace(sourceRunId))
			return;

		try
		{
			var connectionString = ResolveLabConnectionStringOrThrow(lab);

			foreach (var (fileType, rows) in loaded)
			{
				await _labRunGate.MarkIngestedAsync(
					connectionString, lab.LabId, fileType, sourceRunId!, workerRunId, rows, ct);
			}
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex,
				"Lab {LabId}: loaded source run {RunId} but could not record it as ingested; " +
				"the next poll will load it again.", lab.LabId, sourceRunId);

			_fileLog.Warn($"Lab {lab.LabId}: loaded source run {sourceRunId} but could not record it as ingested.");
		}
	}

	/// <summary>
	/// The ONE place a lab's own database connection is resolved: the lab's LabDbConnectionKey names
	/// the Key Vault secret ConnectionStrings--&lt;key&gt;. Every step (LIMS import, line/claim bulk
	/// copy, AR Workbench sync, snapshots) goes through here, so the tables are always read from the
	/// same database the rows were written to - two different resolutions would be a silent
	/// cross-lab data leak. Null when the key or its secret is missing; there is deliberately no
	/// fallback to DefaultConnection (LRNMaster).
	/// </summary>
	private string? GetLabConnectionString(LabFileMap lab)
	{
		var key = GetLabConfigValue(lab, "LabDbConnectionKey");
		if (string.IsNullOrWhiteSpace(key))
			return null;

		var connectionString = _configuration.GetConnectionString(key);
		return string.IsNullOrWhiteSpace(connectionString) ? null : connectionString;
	}

	/// <summary>The message for a lab whose connection could not be resolved: names the vault secret to add.</summary>
	private string MissingLabConnectionMessage(LabFileMap lab)
	{
		var key = GetLabConfigValue(lab, "LabDbConnectionKey");
		return string.IsNullOrWhiteSpace(key)
			? $"Lab {lab.LabId} ({lab.LabName}): no LabDbConnectionKey on its MasterFileProcessor:Labs entry."
			: $"Lab {lab.LabId} ({lab.LabName}): Key Vault secret 'ConnectionStrings--{key}' is missing or empty " +
			  $"in {_configuration["KeyVault:VaultUri"]} (or the service identity lacks 'Key Vault Secrets User').";
	}

	/// <summary>
	/// The lab's connection, confirmed to reach the lab's own database (HIPAA MF-05) - every LIMS
	/// load and every lab-database read comes through here. Throws when it is missing or points at a
	/// database other than the DatabaseName in the lab's *FieldMappings.json.
	/// </summary>
	private string ResolveLabConnectionStringOrThrow(LabFileMap lab)
	{
		var connectionString = GetLabConnectionString(lab) ?? throw new InvalidOperationException(MissingLabConnectionMessage(lab));

		var mapping = _labRegistry.TryGetMapping(lab.LabId, ResolvePath(_lineClaimOptions.LabMappingsFolder));
		LabDatabaseGuard.EnsureConnectionTargetsLab(lab.LabId, mapping?.DatabaseName, connectionString);

		return connectionString;
	}

	/// <summary>
	/// Validates both source tables against the same schema JSONs the workbook would be validated
	/// against, and reports the result through the existing <see cref="SchemaValidationResult"/> so
	/// the caller's failure path, error message and file-status handling are untouched.
	/// </summary>
	private async Task<(SchemaValidationResult Line, SchemaValidationResult Claim)>
		ValidateLabDatabaseSourceTablesAsync(LabFileMap lab, string lineSchemaPath, string claimSchemaPath, CancellationToken ct)
	{
		var connectionString = ResolveLabConnectionStringOrThrow(lab);

		if (string.IsNullOrWhiteSpace(lab.LineLevelSourceTable) || string.IsNullOrWhiteSpace(lab.ClaimLevelSourceTable))
		{
			throw new InvalidOperationException(
				$"Lab {lab.LabId} ({lab.LabName}) has MasterDataSource=LabDatabase but is missing " +
				"LineLevelSourceTable and/or ClaimLevelSourceTable on its Labs[] entry.");
		}

		var line = await _labDbReader.ValidateTableAsync(connectionString, lab.LineLevelSourceTable!, lineSchemaPath, ct);
		var claim = await _labDbReader.ValidateTableAsync(connectionString, lab.ClaimLevelSourceTable!, claimSchemaPath, ct);

		LogTableValidation(lab, "LineLevel", line);
		LogTableValidation(lab, "ClaimLevel", claim);

		// SheetUsed doubles as "the source was found" in SchemaValidationResult.IsValid. For a table
		// there is no sheet, so it carries the table name - which is also what the caller's error
		// message prints when something is missing.
		return (ToSchemaValidationResult(line), ToSchemaValidationResult(claim));
	}

	private void LogTableValidation(LabFileMap lab, string level, LRN.MasterFileProcessorWorker.Database.TableSchemaValidationResult result)
	{
		_logger.LogInformation(
			"Lab {LabId} [{Level}]: source table {Table} has {Count} columns; schema '{Schema}' -> {Verdict}.",
			lab.LabId, level, result.TableName, result.FoundColumns.Count, result.SchemaName,
			result.IsValid ? "OK" : "MISSING REQUIRED COLUMNS");

		_fileLog.Info($"Lab {lab.LabId} [{level}]: source table {result.TableName}, {result.FoundColumns.Count} columns, "
					+ (result.IsValid ? "schema OK." : $"missing required: {string.Join(", ", result.MissingRequiredColumns)}"));

		// Spacing/case differences are matched away by the shared normalisation, but a reader
		// comparing the schema JSON to the table by eye would otherwise think a column was absent.
		foreach (var (schemaColumn, tableColumn) in result.LooseMatches)
		{
			_logger.LogInformation(
				"Lab {LabId} [{Level}]: schema column '{SchemaColumn}' matched table column '{TableColumn}'.",
				lab.LabId, level, schemaColumn, tableColumn);
		}

		if (result.MissingOptionalColumns.Count > 0)
		{
			_logger.LogInformation(
				"Lab {LabId} [{Level}]: optional schema columns not in {Table}: {Columns}",
				lab.LabId, level, result.TableName, string.Join(", ", result.MissingOptionalColumns));
		}
	}

	private static SchemaValidationResult ToSchemaValidationResult(LRN.MasterFileProcessorWorker.Database.TableSchemaValidationResult source)
	{
		var result = new SchemaValidationResult
		{
			SheetUsed = source.FoundColumns.Count > 0 ? source.TableName : null,
			FoundHeaders = source.FoundColumns.ToList()
		};
		result.MissingRequiredColumns.AddRange(source.MissingRequiredColumns);
		return result;
	}

	/// <summary>
	/// Exports one source table to the raw CSV the workbook sheet would have produced, and returns
	/// the row count. An empty table throws: the destination is truncated before the load, so
	/// letting zero rows through would quietly wipe the lab's data for the week.
	/// </summary>
	private async Task<int> ExportLabDatabaseTableAsync(
		LabFileMap lab, string? tableName, string level, string rawCsvPath, CancellationToken ct)
	{
		if (string.IsNullOrWhiteSpace(tableName))
		{
			throw new InvalidOperationException(
				$"Lab {lab.LabId} ({lab.LabName}): {level}SourceTable is not configured, but MasterDataSource is LabDatabase.");
		}

		var connectionString = ResolveLabConnectionStringOrThrow(lab);

		_logger.LogInformation("Lab {LabId} [{Level}]: reading {Table} -> {Path}", lab.LabId, level, tableName, rawCsvPath);
		_fileLog.Info($"Lab {lab.LabId} [{level}]: reading {tableName} -> {rawCsvPath}");

		var rows = await _labDbReader.ExportTableToCsvAsync(connectionString, tableName!, rawCsvPath, ct);

		if (rows == 0)
		{
			throw new InvalidOperationException(
				$"Lab {lab.LabId} ({lab.LabName}): source table {tableName} returned no rows. " +
				"The load truncates before inserting, so an empty source would clear this lab's data.");
		}

		_logger.LogInformation("Lab {LabId} [{Level}]: {Rows:N0} rows read from {Table}.", lab.LabId, level, rows, tableName);
		_fileLog.Info($"Lab {lab.LabId} [{level}]: {rows:N0} rows read from {tableName}.");

		return rows > int.MaxValue ? int.MaxValue : (int)rows;
	}

	/// <summary>
	/// Bulk copies this lab's standardized line-level and claim-level CSVs into its database.
	/// <para>
	/// Never throws. The import is an addition to an established pipeline: if it fails, the lab's
	/// files are already published and the rest of the run must still finish. Every failure is
	/// recorded in ReportRunIdInfoLog, ReportsWorkflowTracker and LineClaimFileLogs by the service
	/// itself, and surfaced to LRN_Step_Log by the caller.
	/// </para>
	/// </summary>
	private async Task<IReadOnlyList<LineClaimImportOutcome>> TryImportLineClaimLevelAsync(
		LabFileMap lab,
		string runId,
		SharePointDownloader.SelectedFile? selected,
		string? weekFolder,
		string lineCsvPath,
		string claimCsvPath,
		CancellationToken ct,
		string? sourceRunId = null)
	{
		var empty = Array.Empty<LineClaimImportOutcome>();

		if (!_lineClaimOptions.Enabled)
		{
			// Logged every run, and deliberately not Debug: silence here is what makes a
			// "nothing happened and nothing was logged" run impossible to diagnose.
			_logger.LogWarning(
				"Lab {LabId}: LineClaimImport:Enabled is false, so no line/claim rows are being copied to SQL. " +
				"Set LineClaimImport:Enabled to true in appsettings.json to turn the bulk copy on.",
				lab.LabId);
			_fileLog.Info($"Lab {lab.LabId}: LineClaimImport:Enabled=false, bulk copy skipped.");
			return empty;
		}

		try
		{
			var mappingFolder = ResolvePath(_lineClaimOptions.LabMappingsFolder);

			// The lab's own connection (Key Vault, via LabDbConnectionKey) wins. LabMaster is
			// consulted for whether the lab is active, and as the fallback source of the connection.
			var labConnectionString = GetLabConnectionString(lab);

			var resolved = await _labRegistry.TryResolveLabAsync(lab.LabId, labConnectionString, mappingFolder, ct);

			if (resolved is null)
				return empty;   // TryResolveLabAsync has already logged the specific reason

			// Null for a workbook-sourced level, which leaves the SharePoint path and file name in
			// the logs exactly as before.
			var lineSource = LRN.MasterFileProcessorWorker.Database.LabSourceRunGate
				.SourceLabel(sourceRunId, lab.LineLevelSourceTable);
			var claimSource = LRN.MasterFileProcessorWorker.Database.LabSourceRunGate
				.SourceLabel(sourceRunId, lab.ClaimLevelSourceTable);

			var request = new LineClaimImportRequest(
				RunId: runId,
				WeekFolder: weekFolder,
				SourceFullPath: selected?.SharePointPath,
				SourceFileName: selected?.Name,
				FileCreatedDateTime: selected?.LastModifiedUtc?.LocalDateTime,
				LineLevelCsvPath: lineCsvPath,
				ClaimLevelCsvPath: claimCsvPath,
				LineLevelSource: lineSource,
				ClaimLevelSource: claimSource);

			return await _lineClaimImport.ImportLabAsync(resolved, request, ct);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Lab {LabId}: line/claim level bulk copy failed.", lab.LabId);
			_fileLog.Error($"Lab {lab.LabId}: line/claim level bulk copy failed. {ex.Message}");

			return new[]
			{
				new LineClaimImportOutcome(FileTypes.LineLevel, false, false, 0, ex.Message),
				new LineClaimImportOutcome(FileTypes.ClaimLevel, false, false, 0, ex.Message)
			};
		}
	}

	/// <summary>
	/// Step 87: the AR Workbench sync, against the SAME database the bulk copy just wrote to (resolved
	/// the same way as <see cref="TryImportLineClaimLevelAsync"/>). Runs only when this run committed
	/// the claim level and no level failed: syncing a half-loaded week would flag claims as dropped
	/// out and raise verifications from stale statuses. Never throws.
	/// </summary>
	private async Task<LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncOutcome> TrySyncArWorkbenchAsync(
		LabFileMap lab,
		string runId,
		IReadOnlyList<LineClaimImportOutcome> bulkOutcomes,
		CancellationToken ct)
	{
		var claimLoaded = bulkOutcomes.Any(o =>
			string.Equals(o.FileType, FileTypes.ClaimLevel, StringComparison.OrdinalIgnoreCase) && o.Succeeded && !o.Skipped);

		if (!claimLoaded || bulkOutcomes.Any(o => !o.Succeeded))
		{
			return new(LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncStatus.Skipped,
				"Line/claim level data did not fully load in this run; the AR Workbench keeps its previous sync.");
		}

		try
		{
			var labConnectionString = GetLabConnectionString(lab);

			var resolved = await _labRegistry.TryResolveLabAsync(
				lab.LabId, labConnectionString, ResolvePath(_lineClaimOptions.LabMappingsFolder), ct);

			if (resolved is null)
			{
				return new(LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncStatus.Skipped,
					"The lab database connection could not be resolved.");
			}

			return await _arWorkbenchSync.SyncLabAsync(lab.LabId, resolved.ConnectionString, runId, ct);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Lab {LabId}: AR Workbench sync failed.", lab.LabId);
			return new(LRN.MasterFileProcessorWorker.ArWorkbench.ArWorkbenchSyncStatus.Failed, ex.Message);
		}
	}

	/// <summary>
	/// Step 88: snapshots the master tables that genuinely loaded in this run - a skipped or failed
	/// level still holds last week's rows, and snapshotting it would file old data under this week.
	/// Tables and connections are resolved exactly as the loads resolved them. Never throws.
	/// </summary>
	/// <param name="limsRows">Rows the LIMS import loaded in this run, or null when it did not load.</param>
	private async Task<LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotOutcome> TrySnapshotMasterDataAsync(
		LabFileMap lab,
		string runId,
		string weekFolder,
		IReadOnlyList<LineClaimImportOutcome> bulkOutcomes,
		long? limsRows,
		CancellationToken ct)
	{
		var options = _masterDataSnapshot.Options;
		var datasets = new List<LRN.MasterFileProcessorWorker.Snapshots.SnapshotDataset>();
		var notLoaded = new List<string>();

		try
		{
			LineClaimImportOutcome? Loaded(string fileType) => bulkOutcomes.FirstOrDefault(o =>
				string.Equals(o.FileType, fileType, StringComparison.OrdinalIgnoreCase) && o.Succeeded && !o.Skipped);

			var line = options.IncludeLineLevel ? Loaded(FileTypes.LineLevel) : null;
			var claim = options.IncludeClaimLevel ? Loaded(FileTypes.ClaimLevel) : null;

			if (options.IncludeLineLevel && line is null) notLoaded.Add("Line Level");
			if (options.IncludeClaimLevel && claim is null) notLoaded.Add("Claim Level");

			if (line is not null || claim is not null)
			{
				var labConnectionString = GetLabConnectionString(lab);

				var resolved = await _labRegistry.TryResolveLabAsync(
					lab.LabId, labConnectionString, ResolvePath(_lineClaimOptions.LabMappingsFolder), ct);

				if (resolved is null)
				{
					notLoaded.Add("Line/Claim Level (lab database could not be resolved)");
				}
				else
				{
					if (line is not null && resolved.Mapping.LineLevel is { } lineMap)
						datasets.Add(new(LRN.MasterFileProcessorWorker.Snapshots.MasterDataReportCodes.LineLevel,
							resolved.ConnectionString, lineMap.SqlTableName, line.RowsCopied));

					if (claim is not null && resolved.Mapping.ClaimLevel is { } claimMap)
						datasets.Add(new(LRN.MasterFileProcessorWorker.Snapshots.MasterDataReportCodes.ClaimLevel,
							resolved.ConnectionString, claimMap.SqlTableName, claim.RowsCopied));
				}
			}

			if (options.IncludeLims)
			{
				// Same connection as TryImportLimsMasterAsync, so the snapshot reads the table the import wrote.
				var limsConnectionString = GetLabConnectionString(lab);

				if (limsRows is null || string.IsNullOrWhiteSpace(limsConnectionString))
					notLoaded.Add("LIMS");
				else
					datasets.Add(new(LRN.MasterFileProcessorWorker.Snapshots.MasterDataReportCodes.Lims,
						limsConnectionString, _configuration["MasterFileProcessor:LimsDestinationTable"] ?? "dbo.LIMSMaster", limsRows));
			}

			var outcome = await _masterDataSnapshot.SnapshotLabAsync(new LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotRequest(
				lab.LabId, lab.LabName, GetLabOutputPrefix(lab), runId, weekFolder, datasets), ct);

			return notLoaded.Count == 0
				? outcome
				: outcome with { Message = $"{outcome.Message} Not snapshotted (did not load in this run): {string.Join(", ", notLoaded)}." };
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Lab {LabId}: master data snapshot failed.", lab.LabId);
			return new(LRN.MasterFileProcessorWorker.Snapshots.MasterDataSnapshotStatus.Failed, ex.Message);
		}
	}

	private static bool IsNorthWestLab(LabFileMap lab)
	{
		if (lab == null) return false;

		var labName = lab.LabName ?? string.Empty;

		return lab.LabId == 20
			|| labName.Contains("NorthWest", StringComparison.OrdinalIgnoreCase)
			|| labName.Contains("North West", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Pairs each line-level sheet with the Source value its rows get.
	/// <para>
	/// A sheet that arrives without its system prefix (plain "Line Level") is labelled with the
	/// configured system that is NOT otherwise present in the workbook: with "Daq Line Level" +
	/// "Line Level", the unprefixed sheet is the Webpm delivery, so its rows are tagged "Webpm"
	/// rather than left blank. When no sheet carries a prefix there is nothing to infer from, so
	/// the Source stays blank.
	/// </para>
	/// </summary>
	private (string SheetName, string SourceValue)[] BuildLineSheetSourcePairs(LabFileMap lab, IReadOnlyList<string> sheetNames)
	{
		var pairs = sheetNames
			.Select(s => (SheetName: s, SourceValue: ExtractSourceLabel(s)))
			.ToArray();

		// Nothing missing, or nothing to infer from (every sheet unprefixed) -> leave as-is.
		if (pairs.All(p => !string.IsNullOrWhiteSpace(p.SourceValue)) ||
			pairs.All(p => string.IsNullOrWhiteSpace(p.SourceValue)))
			return pairs;

		// Only labs with a known multi-system layout have systems to infer.
		if (!IsNorthWestLab(lab) && string.IsNullOrWhiteSpace(lab.LineLevelSheetNames))
			return pairs;

		var knownSources = GetEffectiveLineSheetCandidates(lab)
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(ExtractSourceLabel)
			.Where(x => !string.IsNullOrWhiteSpace(x))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		var present = new HashSet<string>(
			pairs.Where(p => !string.IsNullOrWhiteSpace(p.SourceValue)).Select(p => p.SourceValue),
			StringComparer.OrdinalIgnoreCase);

		var missingSources = new Queue<string>(knownSources.Where(k => !present.Contains(k)));

		// One system missing: every unprefixed sheet is that system's delivery, even when it is split
		// by period ("Line Level 2025" + "Line Level 2026" beside "Daq Line Level" are both Webpm).
		var onlyMissing = missingSources.Count == 1 ? missingSources.Peek() : null;

		for (int i = 0; i < pairs.Length; i++)
		{
			if (!string.IsNullOrWhiteSpace(pairs[i].SourceValue))
				continue;

			if (onlyMissing is null && missingSources.Count == 0)
				break;

			var inferred = onlyMissing ?? missingSources.Dequeue();

			_logger.LogInformation(
				"Lab {LabId}: sheet '{Sheet}' has no system prefix; tagging its rows Source='{Source}' (the configured system missing from this workbook).",
				lab.LabId,
				pairs[i].SheetName,
				inferred);

			_fileLog.Info($"Lab {lab.LabId}: sheet '{pairs[i].SheetName}' has no system prefix; Source set to '{inferred}'");

			pairs[i] = (pairs[i].SheetName, inferred);
		}

		return pairs;
	}

	// "Webpm Line Level"/"Webpm Linelevel 2026" -> "Webpm", "Daq Line Level" -> "Daq".
	// An unprefixed sheet ("Line Level"/"Line Level 2025") carries no system name, so it yields
	// "" and its rows get a blank Source rather than the literal sheet name. The period is never
	// part of the Source: both years of a split sheet load as the same system.
	private static string ExtractSourceLabel(string sheetName) => LineLevelSheetResolver.SystemLabel(sheetName);

	private static bool ShouldCopyClaimStatusToLineLevel(LabFileMap lab)
	{
		if (lab == null) return false;

		var labName = lab.LabName ?? string.Empty;

		return lab.LabId == 19
			|| IsNorthWestLab(lab)
			|| labName.Contains("Augustus", StringComparison.OrdinalIgnoreCase)
			|| labName.Contains("Certus", StringComparison.OrdinalIgnoreCase)
			// Analyze Pathology's Line Level sheet has no Claim Status; it is on the claim sheet only.
			// Configured as "Analyze_Pathology" (the name becomes file and folder names), so match either spelling.
			|| labName.Replace('_', ' ').Contains("Analyze Pathology", StringComparison.OrdinalIgnoreCase)
			// Well Health's Line Level sheet has no Claim Status either. Configured as "WellHealth".
			|| labName.Replace(" ", "").Contains("WellHealth", StringComparison.OrdinalIgnoreCase)
			// CoreBio's "Line Level File" sheet has no Claim Status either. Configured as "CoreBio".
			|| labName.Replace(" ", "").Contains("CoreBio", StringComparison.OrdinalIgnoreCase)
			// Texas Diagnostic's "Line Level" sheet has no Claim Status either. Configured as "TexasDiagnostic".
			|| labName.Replace(" ", "").Contains("TexasDiagnostic", StringComparison.OrdinalIgnoreCase)
			// PNC's "Line Level" sheet has no Claim Status either (its "Status" is the billing system's own).
			|| labName.Trim().Equals("PNC", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Seeds dbo.LabInsuranceMaster with any PayerName_Raw from this lab's LineLevel CSV that is not
	/// already registered against the lab's LabInsuranceMaster LabName + LabId. Never fails the run:
	/// the master file outputs are already written by this point, so a DB problem is logged and skipped.
	/// </summary>
	private async Task TrySyncLabInsuranceMasterPayersAsync(LabFileMap lab, string lineLevelCsvPath, CancellationToken ct)
	{
		var insuranceMasterLabName = LabInsuranceMasterRepository.ResolveInsuranceMasterLabName(lab.LabName);

		if (string.IsNullOrWhiteSpace(insuranceMasterLabName))
		{
			_logger.LogWarning(
				"Lab {LabId}: no LabInsuranceMaster LabName mapped for '{LabName}'. Skipping payer sync.",
				lab.LabId,
				lab.LabName);

			_fileLog.Info($"Lab {lab.LabId}: no LabInsuranceMaster LabName for '{lab.LabName}'. Payer sync skipped.");
			return;
		}

		try
		{
			var result = await _labInsuranceMaster.SyncPayersFromLineLevelCsvAsync(
				lineLevelCsvPath,
				insuranceMasterLabName,
				lab.LabId,
				ct);

			_logger.LogInformation(
				"Lab {LabId} ({InsuranceMasterLabName}): LabInsuranceMaster payer sync -> {Summary}",
				lab.LabId,
				insuranceMasterLabName,
				result.Summary);

			_fileLog.Info($"Lab {lab.LabId} ({insuranceMasterLabName}): LabInsuranceMaster payer sync -> {result.Summary}");
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "LabInsuranceMaster payer sync failed for lab {LabId}", lab.LabId);
			_fileLog.Error($"LabInsuranceMaster payer sync failed for lab {lab.LabId}", ex);
		}
	}

	private static string ResolveClaimLevelCptSummaryColumnName(string? claimSchemaPath)
	{
		const string fallback = "CPT Code X Units X Modifier";
		if (string.IsNullOrWhiteSpace(claimSchemaPath) || !File.Exists(claimSchemaPath))
			return fallback;

		try
		{
			using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(claimSchemaPath));
			if (!doc.RootElement.TryGetProperty("Columns", out var columns) || columns.ValueKind != System.Text.Json.JsonValueKind.Array)
				return fallback;

			foreach (var col in columns.EnumerateArray())
			{
				if (!col.TryGetProperty("Name", out var nameProp))
					continue;
				var name = nameProp.GetString() ?? string.Empty;
				var normalized = Regex.Replace(name, @"[^A-Za-z0-9]", "").ToLowerInvariant();
				if (normalized.Contains("cpt") && normalized.Contains("units") && normalized.Contains("modifier"))
					return name;
			}
		}
		catch { }

		return fallback;
	}

	private async Task DownloadSharePointFileWithRetryAsync(
		string driveId,
		string itemId,
		string localPath,
		CancellationToken ct)
	{
		const int maxAttempts = 4;
		var tempPath = localPath + ".download";

		Directory.CreateDirectory(Path.GetDirectoryName(localPath) ?? AppContext.BaseDirectory);

		for (var attempt = 1; attempt <= maxAttempts; attempt++)
		{
			try
			{
				ct.ThrowIfCancellationRequested();

				if (File.Exists(tempPath))
					File.Delete(tempPath);

				await _sp.DownloadFileAsync(driveId, itemId, tempPath, ct);

				if (File.Exists(localPath))
					File.Delete(localPath);

				File.Move(tempPath, localPath);
				return;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex) when (IsTransientDownloadException(ex) && attempt < maxAttempts)
			{
				var delay = TimeSpan.FromSeconds(Math.Min(60, attempt * attempt * 5));
				_logger.LogWarning(ex, "SharePoint download failed. Attempt {Attempt}/{MaxAttempts}. Retrying in {DelaySeconds}s. Target={LocalPath}", attempt, maxAttempts, delay.TotalSeconds, localPath);
				_fileLog.Warn($"SharePoint download failed. Attempt {attempt}/{maxAttempts}. Retrying in {delay.TotalSeconds:n0}s. Target={localPath}. Error={ex.Message}");
				await Task.Delay(delay, ct);
			}
		}
	}

	private static bool IsTransientDownloadException(Exception ex)
	{
		for (var current = ex; current != null; current = current.InnerException)
		{
			if (current is IOException || current is HttpRequestException || current is TaskCanceledException || current is TimeoutException)
				return true;
		}

		return false;
	}

	// Single switch for Teams, matching the one TeamsWebhookNotifier itself checks. Off unless
	// the key says otherwise.
	private bool IsTeamsNotificationEnabled()
		=> _configuration.GetValue<bool?>("Notifications:Teams:Enabled") ?? false;

	private bool IsSharePointFileUploadEnabled()
	{
		return _configuration.GetValue<bool?>("MasterFileProcessor:UploadFilesToSharePoint")
			?? _configuration.GetValue<bool?>("MasterFileProcessor:SharePoint:UploadFilesToSharePoint")
			?? true;
	}

	/// <param name="sourceRunId">
	/// The upstream LrnFileStatus RunID being ingested, for a LabDatabase lab. Null elsewhere.
	/// </param>
	/// <returns>
	/// Available: whether the LIMS master was found. LimsRows: rows loaded into the LIMS table in
	/// this run, or null when the import was skipped or failed (step 88 snapshots LIMS only when set).
	/// </returns>
	private async Task<(bool Available, long? LimsRows)> TryDownloadSiblingRawMasterAsync(
		LabFileMap lab,
		SharePointDownloader.SelectedFile selected,
		string rawMasterFolder,
		string? runId,
		string? weekFolder,
		CancellationToken ct,
		string? sourceRunId = null)
	{
		// A LabDatabase lab takes its LIMS master from a table, so there is no sibling workbook to
		// look for. Returning true is the point: the caller treats false as "the required LIMS
		// master was not available" and aborts the run.
		if (lab.UsesLabDatabaseSource && !string.IsNullOrWhiteSpace(lab.LimsSourceTable))
		{
			return (true, await TryImportLimsMasterAsync(lab, limsRawMasterPath: null, runId, weekFolder, ct, sourceRunId));
		}

		var limsPattern = GetLabConfigValue(lab, "LimsMasterFilePattern");

		if (string.IsNullOrWhiteSpace(limsPattern))
			return (false, null);

		try
		{
			var sibling = await TryFindSiblingFileByPatternAsync(selected, limsPattern!, ct);

			if (sibling == null)
			{
				_logger.LogWarning(
					"Lab {LabId}: no LIMS master file matched pattern '{Pattern}' in the same SharePoint folder.",
					lab.LabId,
					limsPattern);

				_fileLog.Warn($"Lab {lab.LabId}: no LIMS master file matched pattern '{limsPattern}' in the same SharePoint folder.");
				return (false, null);
			}

			var limsRawMasterPath = Path.Combine(rawMasterFolder, SanitizeFileName(sibling.Name));
			await DownloadSharePointFileWithRetryAsync(sibling.DriveId, sibling.ItemId, limsRawMasterPath, ct);

			_logger.LogInformation(
				"Lab {LabId}: LIMS raw master downloaded -> {Path}",
				lab.LabId,
				limsRawMasterPath);

			_fileLog.Info($"Lab {lab.LabId}: LIMS raw master downloaded -> {limsRawMasterPath}");

			return (true, await TryImportLimsMasterAsync(lab, limsRawMasterPath, runId, weekFolder, ct, sourceRunId));
		}
		catch (Exception ex) when (ex is not LabRoutingException)
		{
			_logger.LogWarning(ex, "Lab {LabId}: failed to download LIMS raw master file.", lab.LabId);
			_fileLog.Error($"Lab {lab.LabId}: failed to download LIMS raw master file.", ex);
			return (false, null);
		}
	}

	private async Task TrySyncClientPaidFileAsync(
		LabFileMap lab,
		SharePointDownloader.SelectedFile selected,
		string outputFolder,
		string runId,
		CancellationToken ct)
	{
		var clientPaidPattern = lab.ClientPaidFileNamePattern ?? GetLabConfigValue(lab, "ClientPaidFileNamePattern");

		if (string.IsNullOrWhiteSpace(clientPaidPattern))
			return;

		try
		{
			var sibling = await TryFindSiblingFileByPatternAsync(selected, clientPaidPattern!, ct);

			if (sibling == null)
			{
				_logger.LogWarning(
					"Lab {LabId}: no Client Paid file matched pattern '{Pattern}' in the same SharePoint folder.",
					lab.LabId,
					clientPaidPattern);

				_fileLog.Warn($"Lab {lab.LabId}: no Client Paid file matched pattern '{clientPaidPattern}' in the same SharePoint folder.");
				return;
			}

			Directory.CreateDirectory(outputFolder);

			var clientPaidOutPath = Path.Combine(
				outputFolder,
				BuildRunPrefixedFileName(runId, sibling.Name));

			await DownloadSharePointFileWithRetryAsync(sibling.DriveId, sibling.ItemId, clientPaidOutPath, ct);

			_logger.LogInformation(
				"Lab {LabId}: Client Paid file synchronized -> {Path}",
				lab.LabId,
				clientPaidOutPath);

			_fileLog.Info($"Lab {lab.LabId}: Client Paid file synchronized -> {clientPaidOutPath}");
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Lab {LabId}: failed to synchronize Client Paid file.", lab.LabId);
			_fileLog.Error($"Lab {lab.LabId}: failed to synchronize Client Paid file.", ex);
		}
	}

	/// <summary>
	/// Loads the lab's LIMS master workbook into its LIMSMaster table and records the outcome as the
	/// "LIS Summary" report for this run.
	/// <para>
	/// The workflow tracker and ReportRunIdInfoLog entries are written here rather than inside the
	/// importer so that a run which never reaches the import - no sibling file, import switched off -
	/// still leaves a Skipped row instead of a silent gap. Both log writers swallow their own
	/// failures, so tracking can never be what breaks a load.
	/// </para>
	/// </summary>
	/// <param name="limsRawMasterPath">
	/// The downloaded LIMS workbook, or null for a lab that reads its LIMS master from a table
	/// (MasterDataSource = "LabDatabase" with LimsSourceTable set).
	/// </param>
	/// <returns>Rows copied when the LIMS master loaded in this run; null when it was skipped or failed.</returns>
	private async Task<long?> TryImportLimsMasterAsync(
		LabFileMap lab,
		string? limsRawMasterPath,
		string? runId,
		string? weekFolder,
		CancellationToken ct,
		string? sourceRunIdForLims = null)
	{
		var startedOn = ReportRunIdInfoLogger.IstNow();
		var useSqlSource = lab.UsesLabDatabaseSource && !string.IsNullOrWhiteSpace(lab.LimsSourceTable);

		// Whatever the run is reading FROM is what the logs should name, so a reader can tell at a
		// glance which source a lab's LIS Summary was built on.
		// Paired with the upstream RunID: the table is truncated and refilled in place, so its name
		// alone reads identically on every run and would not say which pull of the data this was.
		var sourceFileName = useSqlSource
			? LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.SourceLabel(sourceRunIdForLims, lab.LimsSourceTable)!
			: Path.GetFileName(limsRawMasterPath ?? string.Empty);

		// ReportsWorkflowTracker has no source column; Remarks is the only field that can carry it.
		var sourceRemark = useSqlSource ? $"Source: {sourceFileName}" : null;
		var enabled = _configuration.GetValue<bool?>("MasterFileProcessor:LimsSqlImportEnabled") ?? true;

		if (!enabled)
		{
			const string reason = "MasterFileProcessor:LimsSqlImportEnabled is false";
			_logger.LogInformation("Lab {LabId}: LIMS SQL import disabled by MasterFileProcessor:LimsSqlImportEnabled.", lab.LabId);

			await _runInfo.InfoAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
				$"LIS Summary skipped for lab {lab.LabName} ({lab.LabId}): {reason}.", ct, sourceFileName);

			await _workflowTracker.UpsertAsync(runId ?? string.Empty, lab.LabId, lab.LabName, weekFolder,
				WorkflowReportNames.LisSummary, WorkflowReportNames.LisSummary, WorkflowStatus.Skipped,
				null, startedOn, ReportRunIdInfoLogger.IstNow(),
				sourceRemark is null ? reason : $"{reason}. {sourceRemark}", ct);

			return null;
		}

		try
		{
			await _runInfo.StartAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
				$"LIMS master import started for lab {lab.LabName} ({lab.LabId}). Source: {sourceFileName}", ct, sourceFileName);

			await _workflowTracker.UpsertAsync(runId ?? string.Empty, lab.LabId, lab.LabName, weekFolder,
				WorkflowReportNames.LisSummary, WorkflowReportNames.LisSummary, WorkflowStatus.InProgress,
				null, startedOn, null, sourceRemark, ct);

			// Deliberately NO fallback to DefaultConnection. That fallback used to sit at the end of
			// this chain, which meant a lab with a missing or misspelt connection key silently
			// loaded its LIMS master into LRNMaster instead of failing. A lab's data must land in
			// that lab's database or nowhere at all.
			var connectionString = ResolveLabConnectionStringOrThrow(lab);

			var schemaPath = GetLabConfigValue(lab, "LIMSSchemaJsonPath");
			if (!string.IsNullOrWhiteSpace(schemaPath))
				schemaPath = ResolvePath(schemaPath);

			var importer = new LimsMasterBulkImporter(_logger);

			var result = await importer.ImportAsync(new LimsImportRequest
			{
				ExcelPath = limsRawMasterPath ?? string.Empty,
				SourceTable = useSqlSource ? lab.LimsSourceTable : null,
				SourceLabel = useSqlSource ? sourceFileName : null,
				ConnectionString = connectionString,
				DestinationTable = _configuration["MasterFileProcessor:LimsDestinationTable"] ?? "dbo.LIMSMaster",
				SchemaJsonPath = schemaPath,
				PreferredSheetName = _configuration["MasterFileProcessor:LimsSheetName"] ?? "Masterfile",
				BatchSize = _configuration.GetValue<int?>("MasterFileProcessor:LimsBulkCopyBatchSize") ?? 50000,
				TruncateBeforeLoad = _configuration.GetValue<bool?>("MasterFileProcessor:LimsTruncateBeforeLoad") ?? true,
				DisableNonClusteredIndexesDuringLoad = _configuration.GetValue<bool?>("MasterFileProcessor:LimsDisableNonClusteredIndexesDuringLoad") ?? true,
				DisableTriggersDuringLoad = _configuration.GetValue<bool?>("MasterFileProcessor:LimsDisableTriggersDuringLoad") ?? true,
				CreatedOn = DateTime.Now,
				LabId = lab.LabId,
				LabName = lab.LabName,
				RunId = runId,
				CaptureAdditionalFields = _configuration.GetValue<bool?>("MasterFileProcessor:LimsCaptureAdditionalFields") ?? true,
				AdditionalFieldsColumn = _configuration["MasterFileProcessor:LimsAdditionalFieldsColumn"] ?? "AdditionalFields"
			}, ct);

			_logger.LogInformation(
				"Lab {LabId}: LIMS SQL import completed. Sheet={Sheet}, RowsCopied={Rows}, CreatedOn={CreatedOn}",
				lab.LabId,
				result.SheetName,
				result.TotalRowsCopied,
				result.CreatedOn);

			_fileLog.Info($"Lab {lab.LabId}: LIMS SQL import completed. Sheet={result.SheetName}, RowsCopied={result.TotalRowsCopied}, CreatedOn={result.CreatedOn:yyyy-MM-dd HH:mm:ss.fffffff}");

			// LIS is gated on the same upstream run as the two billing levels, so it records its
			// own progress against that run once its rows are committed.
			if (useSqlSource)
			{
				await TryMarkSourceRunIngestedAsync(
					lab, sourceRunIdForLims, runId,
					new[] { (LRN.MasterFileProcessorWorker.Database.LabSourceRunGate.FileTypes.Lis, (long)result.TotalRowsCopied) },
					ct);
			}

			await _runInfo.InfoAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
				$"LIMS master import completed. Sheet={result.SheetName}, RowsRead={result.TotalRowsRead}, " +
				$"RowsCopied={result.TotalRowsCopied}, Table={result.DestinationTable}.", ct, sourceFileName);

			if (result.ExcludedSensitiveColumns.Count > 0)
			{
				// Logged so an audit can see the pipeline met the column and refused it, rather than
				// having to prove a negative from the absence of data.
				await _runInfo.WarningAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
					$"{result.ExcludedSensitiveColumns.Count} column(s) present in the LIMS file were NOT captured, per the sensitive-column policy: " +
					$"[{string.Join("; ", result.ExcludedSensitiveColumns)}].", ct, sourceFileName);
			}

			if (result.AdditionalFieldNames.Count > 0)
			{
				// Named rather than counted: this is the list someone needs to decide which of the
				// lab's new columns deserves a real column of its own.
				await _runInfo.WarningAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
					$"{result.AdditionalFieldNames.Count} column(s) are absent from the LIMS schema JSON and were stored in AdditionalFields: " +
					$"[{string.Join("; ", result.AdditionalFieldNames)}].", ct, sourceFileName);
			}

			await _workflowTracker.UpsertAsync(runId ?? string.Empty, lab.LabId, lab.LabName, weekFolder,
				WorkflowReportNames.LisSummary, WorkflowReportNames.LisSummary, WorkflowStatus.Success,
				result.TotalRowsCopied, startedOn, ReportRunIdInfoLogger.IstNow(), sourceRemark, ct);

			await _runInfo.EndAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
				$"LIS Summary processing ended for lab {lab.LabName} ({lab.LabId}).", ct, sourceFileName);

			return result.TotalRowsCopied;
		}
		// Contained like any LIMS failure, except a load aimed at another lab's database: that fails the run (MF-05).
		catch (Exception ex) when (ex is not LabRoutingException)
		{
			_logger.LogError(ex, "Lab {LabId}: LIMS SQL import failed for {Path}", lab.LabId, limsRawMasterPath);
			_fileLog.Error($"Lab {lab.LabId}: LIMS SQL import failed for {limsRawMasterPath}", ex);

			// Full exception into ReportRunIdInfoLog, the short message into the tracker's Remarks.
			await _runInfo.ErrorAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName, ex, ct, sourceFileName);

			await _workflowTracker.UpsertAsync(runId ?? string.Empty, lab.LabId, lab.LabName, weekFolder,
				WorkflowReportNames.LisSummary, WorkflowReportNames.LisSummary, WorkflowStatus.Failed,
				null, startedOn, ReportRunIdInfoLogger.IstNow(),
				sourceRemark is null ? ex.Message : $"{ex.Message} {sourceRemark}", ct);

			await _runInfo.EndAsync(runId ?? string.Empty, WorkflowReportNames.LisSummary, lab.LabName,
				$"LIS Summary processing ended with failure for lab {lab.LabName} ({lab.LabId}).", ct, sourceFileName);

			return null;
		}
	}

	/// <summary>
	/// Step 86: loads the lab's "No Response Claim" sheet of the master workbook into its own table
	/// (default dbo.NoResponseClaim; per lab "NoResponseClaimDestinationTable"), TRUNCATE + bulk copy,
	/// through the LIMS importer in sheet-prefix mode with the lab's "NoResponseClaimSchemaJsonPath".
	/// <para>
	/// The sheet name carries the row count ("No Response Claim- Date (10206)"), so it is found by
	/// prefix. A workbook without the sheet - an upload, or a week the lab left it out - is SKIPPED
	/// before anything is truncated, so the table keeps the last week's rows rather than emptying.
	/// </para>
	/// </summary>
	/// <returns>Step status (SUCCESS / SKIPPED / WARNING), rows copied and a one-line message.</returns>
	private async Task<(string Status, int Rows, string Message)> TryImportNoResponseClaimAsync(
		LabFileMap lab,
		string workbookPath,
		string sheetPrefix,
		string? runId,
		CancellationToken ct)
	{
		try
		{
			var sheetName = LimsMasterBulkImporter.FindSheetNameByPrefix(workbookPath, sheetPrefix);
			if (sheetName is null)
				return ("SKIPPED", 0, $"No sheet starting with '{sheetPrefix}' in {Path.GetFileName(workbookPath)}; table left unchanged.");

			var connectionString = ResolveLabConnectionStringOrThrow(lab);

			var schemaPath = GetLabConfigValue(lab, "NoResponseClaimSchemaJsonPath");
			if (!string.IsNullOrWhiteSpace(schemaPath))
				schemaPath = ResolvePath(schemaPath);

			var destinationTable = GetLabConfigValue(lab, "NoResponseClaimDestinationTable");
			if (string.IsNullOrWhiteSpace(destinationTable))
				destinationTable = "dbo.NoResponseClaim";

			var result = await new LimsMasterBulkImporter(_logger).ImportAsync(new LimsImportRequest
			{
				ExcelPath = workbookPath,
				ConnectionString = connectionString,
				DestinationTable = destinationTable,
				SchemaJsonPath = schemaPath,
				SheetNamePrefix = sheetPrefix,
				BatchSize = _configuration.GetValue<int?>("MasterFileProcessor:LimsBulkCopyBatchSize") ?? 50000,
				TruncateBeforeLoad = true,
				DisableNonClusteredIndexesDuringLoad = true,
				DisableTriggersDuringLoad = true,
				CreatedOn = DateTime.Now,
				LabId = lab.LabId,
				LabName = lab.LabName,
				RunId = runId,
				CaptureAdditionalFields = true
			}, ct);

			var message = $"Sheet='{result.SheetName}', RowsRead={result.TotalRowsRead}, RowsCopied={result.TotalRowsCopied}, Table={result.DestinationTable}.";
			if (result.AdditionalFieldNames.Count > 0)
				message += $" Not in schema, stored in AdditionalFields: [{string.Join("; ", result.AdditionalFieldNames)}].";

			_logger.LogInformation("Lab {LabId}: No Response Claim import completed. {Message}", lab.LabId, message);
			return ("SUCCESS", result.TotalRowsCopied, message);
		}
		// Contained, except a load aimed at another lab's database: that fails the run (MF-05).
		catch (Exception ex) when (ex is not LabRoutingException and not OperationCanceledException)
		{
			_logger.LogError(ex, "Lab {LabId}: No Response Claim import failed for {Path}", lab.LabId, workbookPath);
			_fileLog.Error($"Lab {lab.LabId}: No Response Claim import failed for {workbookPath}", ex);
			return ("WARNING", 0, $"No Response Claim import failed: {ex.Message}");
		}
	}

	private static int ParseInt(string? value, int defaultValue)
	{
		return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : defaultValue;
	}

	private static bool ParseBool(string? value, bool defaultValue)
	{
		return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
	}

	private async Task<SharePointDownloader.SelectedFile?> TryFindSiblingFileByPatternAsync(
		SharePointDownloader.SelectedFile selected,
		string filePattern,
		CancellationToken ct)
	{
		var downloaderType = _sp.GetType();
		var folderPath = GetFolderPath(selected.SharePointPath);
		if (string.IsNullOrWhiteSpace(folderPath))
			return null;

		_logger.LogInformation(
			"Lab {LabId}: finding sibling raw master. DriveId={DriveId}, FolderPath={FolderPath}, Pattern={Pattern}",
			selected.LabId,
			selected.DriveId,
			folderPath,
			filePattern);

		// 1) Preferred: direct helper on SharePointDownloader if available.
		var directMethod = downloaderType.GetMethod(
			"TryGetSiblingFileByPatternAsync",
			System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

		if (directMethod != null)
		{
			try
			{
				var directArgs = BuildMethodArgs(directMethod, selected, filePattern, ct);
				var directResult = await InvokeMethodAsync(_sp, directMethod, directArgs);
				var directSelected = ConvertToSelectedFile(directResult);
				if (directSelected != null)
				{
					_logger.LogInformation("Lab {LabId}: sibling file found by direct helper -> {Name}", selected.LabId, directSelected.Name);
					return directSelected;
				}
			}
			catch (Exception ex)
			{
				_logger.LogDebug(ex, "Lab {LabId}: direct sibling lookup failed; falling back to folder listing.", selected.LabId);
			}
		}

		// 2) Fallback: try several likely list methods and argument orders.
		var listMethodCandidates = new[]
		{
			"ListFolderItemsByPathAsync",
			"ListChildrenByPathAsync",
			"ListFolderChildrenByPathAsync",
			"ListItemsByFolderPathAsync",
			"GetChildrenByPathAsync",
			"GetFolderChildrenAsync"
		};

		var attempted = new List<string>();
		foreach (var methodName in listMethodCandidates)
		{
			var methods = downloaderType
				.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
				.Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal))
				.ToArray();

			foreach (var method in methods)
			{
				var candidateArgSets = new[]
				{
					BuildMethodArgs(method, selected.DriveId, folderPath, ct),
					BuildMethodArgs(method, folderPath, selected.DriveId, ct),
					BuildMethodArgs(method, folderPath, ct),
					BuildMethodArgs(method, selected.DriveId, ct),
					BuildMethodArgs(method, selected, folderPath, ct)
				};

				for (var i = 0; i < candidateArgSets.Length; i++)
				{
					try
					{
						attempted.Add($"{method.Name}#{i + 1}");
						var invokeResult = await InvokeMethodAsync(_sp, method, candidateArgSets[i]);
						var sibling = FindBestPatternMatchFromEnumerable(invokeResult as System.Collections.IEnumerable, selected, filePattern);
						if (sibling != null)
						{
							_logger.LogInformation("Lab {LabId}: sibling file found by {Method} -> {Name}", selected.LabId, method.Name, sibling.Name);
							return sibling;
						}
					}
					catch (Exception ex)
					{
						_logger.LogDebug(ex, "Lab {LabId}: sibling lookup attempt failed. Method={Method}, Attempt={Attempt}", selected.LabId, method.Name, i + 1);
					}
				}
			}
		}

		_logger.LogWarning(
			"Lab {LabId}: sibling file not found. DriveId={DriveId}, FolderPath={FolderPath}, Pattern={Pattern}, Attempts={Attempts}",
			selected.LabId,
			selected.DriveId,
			folderPath,
			filePattern,
			string.Join(", ", attempted));

		return null;
	}

	private static object?[] BuildMethodArgs(System.Reflection.MethodInfo method, params object?[] suppliedValues)
	{
		var parameters = method.GetParameters();
		var args = new object?[parameters.Length];
		var used = new bool[suppliedValues.Length];

		for (var i = 0; i < parameters.Length; i++)
		{
			var parameter = parameters[i];
			var parameterType = parameter.ParameterType;
			var matched = false;

			for (var j = 0; j < suppliedValues.Length; j++)
			{
				if (used[j])
					continue;

				var supplied = suppliedValues[j];
				if (supplied == null)
					continue;

				if (parameterType.IsInstanceOfType(supplied))
				{
					args[i] = supplied;
					used[j] = true;
					matched = true;
					break;
				}

				if (parameterType == typeof(string) && supplied is string s)
				{
					args[i] = s;
					used[j] = true;
					matched = true;
					break;
				}
			}

			if (!matched)
				args[i] = parameter.HasDefaultValue ? parameter.DefaultValue : GetDefault(parameterType);
		}

		return args;
	}

	private static async Task<object?> InvokeMethodAsync(object target, System.Reflection.MethodInfo method, object?[] args)
	{
		var raw = method.Invoke(method.IsStatic ? null : target, args);

		if (raw is Task task)
		{
			await task.ConfigureAwait(false);
			var taskType = task.GetType();
			if (taskType.IsGenericType)
				return taskType.GetProperty("Result")?.GetValue(task);
			return null;
		}

		return raw;
	}

	private static SharePointDownloader.SelectedFile? FindBestPatternMatchFromEnumerable(
		System.Collections.IEnumerable? items,
		SharePointDownloader.SelectedFile selected,
		string filePattern)
	{
		if (items == null)
			return null;

		var regex = WildcardToRegex(filePattern);
		SharePointDownloader.SelectedFile? best = null;
		DateTimeOffset? bestModified = null;

		foreach (var item in items)
		{
			if (item == null)
				continue;

			var name = GetPropertyValue<string>(item, "Name");
			if (string.IsNullOrWhiteSpace(name))
				continue;

			var isFolder = GetPropertyValue<bool?>(item, "IsFolder") ?? false;
			if (isFolder)
				continue;

			if (string.Equals(name, selected.Name, StringComparison.OrdinalIgnoreCase))
				continue;

			if (!regex.IsMatch(name))
				continue;

			var candidate = ConvertToSelectedFile(item, selected.DriveId, CombinePath(GetFolderPath(selected.SharePointPath), name));
			if (candidate == null)
				continue;

			var modified = candidate.LastModifiedUtc;
			if (best == null || CompareNullableDateTimeOffset(modified, bestModified) > 0)
			{
				best = candidate;
				bestModified = modified;
			}
		}

		return best;
	}

	private string? ResolvePanelMasterFilePath(LabFileMap lab)
	{
		// Prefer lab-level PanelMasterFilePath from appsettings.json.
		// This is required because Augustus and NorthWest use different mapping workbooks.
		var labPanelPath = GetLabConfigValue(lab, "PanelMasterFilePath");

		if (!string.IsNullOrWhiteSpace(labPanelPath))
			return labPanelPath;

		return _opt.PanelMasterFilePath;
	}

	/// <summary>
	/// Step 87 runs only when the worker-wide ArWorkbenchSync switch allows the lab AND the lab's own
	/// entry under MasterFileProcessor:Labs says "ArWorkbenchEnabled": true. Labs without the AR
	/// Workbench (no ARWB_* tables) leave the key out and are never touched by the denial copy, the
	/// fee schedule copy or the recovery calculation.
	/// </summary>
	private bool IsArWorkbenchEnabledForLab(LabFileMap lab)
		=> _arWorkbenchSync.IsEnabledFor(lab.LabId) && ParseBool(GetLabConfigValue(lab, "ArWorkbenchEnabled"), false);

	/// <summary>
	/// Step 88 runs only when the worker-wide MasterDataSnapshot:Enabled switch is on AND the lab's own
	/// entry under MasterFileProcessor:Labs says "MasterDataSnapshotEnabled": true. Missing key = off.
	/// </summary>
	private bool IsMasterDataSnapshotEnabledForLab(LabFileMap lab)
		=> _masterDataSnapshot.IsEnabled && ParseBool(GetLabConfigValue(lab, "MasterDataSnapshotEnabled"), false);

	private string? GetLabConfigValue(LabFileMap lab, string key)
	{
		var labsSection = _configuration.GetSection("MasterFileProcessor:Labs");
		foreach (var section in labsSection.GetChildren())
		{
			var sectionLabId = section.GetValue<int?>("LabId");
			var sectionLabName = section.GetValue<string>("LabName");

			if (sectionLabId == lab.LabId ||
				string.Equals(sectionLabName, lab.LabName, StringComparison.OrdinalIgnoreCase))
			{
				return section.GetValue<string>(key);
			}
		}

		return null;
	}

	private static SharePointDownloader.SelectedFile? ConvertToSelectedFile(object? source, string? fallbackDriveId = null, string? fallbackSharePointPath = null)
	{
		if (source == null)
			return null;

		if (source is SharePointDownloader.SelectedFile selected)
			return selected;

		var name = GetPropertyValue<string>(source, "Name");
		var itemId = GetPropertyValue<string>(source, "ItemId") ?? GetPropertyValue<string>(source, "Id");
		var driveId = GetPropertyValue<string>(source, "DriveId") ?? fallbackDriveId ?? string.Empty;
		var sharePointPath = GetPropertyValue<string>(source, "SharePointPath") ?? fallbackSharePointPath ?? string.Empty;
		var etag = GetPropertyValue<string>(source, "ETagKey") ?? GetPropertyValue<string>(source, "ETag") ?? string.Empty;
		var lastModified = GetPropertyValue<DateTimeOffset?>(source, "LastModifiedUtc")
			?? GetPropertyValue<DateTimeOffset?>(source, "LastModifiedDateTime")
			?? GetPropertyValue<DateTimeOffset?>(source, "ModifiedUtc");

		if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(itemId))
			return null;

		return new SharePointDownloader.SelectedFile(
			LabId: GetPropertyValue<int?>(source, "LabId") ?? 0,
			DriveId: driveId,
			ItemId: itemId,
			Name: name,
			ETagKey: etag,
			LastModifiedUtc: lastModified,
			SharePointPath: sharePointPath);
	}

	private static T? GetPropertyValue<T>(object source, string propertyName)
	{
		var prop = source.GetType().GetProperty(propertyName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		if (prop == null)
			return default;

		var value = prop.GetValue(source);
		if (value == null)
			return default;

		if (value is T typed)
			return typed;

		try
		{
			return (T?)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
		}
		catch
		{
			return default;
		}
	}

	private static object? GetDefault(Type type)
	{
		if (!type.IsValueType || Nullable.GetUnderlyingType(type) != null)
			return null;

		return Activator.CreateInstance(type);
	}

	private static int CompareNullableDateTimeOffset(DateTimeOffset? left, DateTimeOffset? right)
	{
		if (left.HasValue && right.HasValue)
			return left.Value.CompareTo(right.Value);

		if (left.HasValue)
			return 1;

		if (right.HasValue)
			return -1;

		return 0;
	}

	private static string GetFolderPath(string filePath)
	{
		if (string.IsNullOrWhiteSpace(filePath))
			return string.Empty;

		var normalized = filePath.Replace("\\", "/").Trim('/');
		var idx = normalized.LastIndexOf('/');
		return idx <= 0 ? string.Empty : normalized.Substring(0, idx);
	}

	private static string CombinePath(string folder, string fileName)
	{
		folder = (folder ?? string.Empty).Trim().Trim('/');
		fileName = (fileName ?? string.Empty).Trim().Trim('/');
		return string.IsNullOrWhiteSpace(folder) ? fileName : $"{folder}/{fileName}";
	}

	private static Regex WildcardToRegex(string pattern)
	{
		var escaped = Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".");
		return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
	}

	private static string GetLabFolderName(LabFileMap lab)
	{
		if (!string.IsNullOrWhiteSpace(lab.LabName))
			return SanitizePathSegment(lab.LabName);

		return SanitizePathSegment(lab.LabId.ToString(CultureInfo.InvariantCulture));
	}

	private static string GetLabOutputPrefix(LabFileMap lab)
	{
		// Required file name style: Beech_Tree_ClaimLevel.csv / Beech_Tree_LineLevel.csv
		var name = !string.IsNullOrWhiteSpace(lab.LabName)
			? lab.LabName.Trim()
			: lab.LabId.ToString(CultureInfo.InvariantCulture);

		name = name.Replace(' ', '_');
		return SanitizeFileName(name);
	}


	private static string BuildProcessedOutputFileName(string runId, string? labName, string levelLabel, string sourceDateLabel)
	{
		var labPart = string.IsNullOrWhiteSpace(labName) ? "UnknownLab" : labName.Trim();
		var levelPart = string.IsNullOrWhiteSpace(levelLabel) ? "Output" : levelLabel.Trim();
		var datePart = string.IsNullOrWhiteSpace(sourceDateLabel) ? "UnknownDate" : sourceDateLabel.Trim();

		var fileName = $"{runId}_{labPart}_{levelPart}_{datePart}.csv";
		return SanitizeFileNameKeepSpaces(fileName);
	}

	private static string BuildModeMedianOutputFileName(string runId, string? labName, string sourceDateLabel)
	{
		var labPart = string.IsNullOrWhiteSpace(labName) ? "UnknownLab" : labName.Trim();
		var datePart = string.IsNullOrWhiteSpace(sourceDateLabel) ? "UnknownDate" : sourceDateLabel.Trim();

		var fileName = $"{runId}_{labPart}_Mode Median_{datePart}.xlsx";
		return SanitizeFileNameKeepSpaces(fileName);
	}

	private static string BuildRunPrefixedFileName(string runId, string originalFileName)
	{
		var prefix = string.IsNullOrWhiteSpace(runId) ? "UnknownRun" : runId.Trim();
		var fileName = $"{prefix}_{originalFileName}";
		return SanitizeFileNameKeepSpaces(fileName);
	}

	private static void ArchiveExistingWeekOutputFiles(string processedOutFolder, string? labName, string sourceDateLabel)
	{
		if (string.IsNullOrWhiteSpace(processedOutFolder))
			return;

		Directory.CreateDirectory(processedOutFolder);

		var obsoleteFolder = Path.Combine(processedOutFolder, "Obsolete");
		Directory.CreateDirectory(obsoleteFolder);

		var labPart = string.IsNullOrWhiteSpace(labName) ? "UnknownLab" : labName.Trim();
		var datePart = string.IsNullOrWhiteSpace(sourceDateLabel) ? "UnknownDate" : sourceDateLabel.Trim();

		var markers = new[]
		{
		$"_{labPart}_Claim Level_{datePart}",
		$"_{labPart}_Line Level_{datePart}",
		$"_{labPart}_Mode_{datePart}",
		$"_{labPart}_Median_{datePart}",
		$"_{labPart}_Mode Median_{datePart}"
	};

		foreach (var filePath in Directory.EnumerateFiles(processedOutFolder, "*.*", SearchOption.TopDirectoryOnly))
		{
			var fileName = Path.GetFileName(filePath);

			var isMatch = markers.Any(marker =>
				fileName.Contains(marker, StringComparison.OrdinalIgnoreCase));

			if (!isMatch)
				continue;

			var destName =
				$"{Path.GetFileNameWithoutExtension(fileName)}_Obsolete_{DateTime.Now:yyyyMMddHHmmss}{Path.GetExtension(fileName)}";

			var destPath = Path.Combine(obsoleteFolder, destName);

			if (File.Exists(destPath))
			{
				destPath = Path.Combine(
					obsoleteFolder,
					$"{Path.GetFileNameWithoutExtension(fileName)}_Obsolete_{DateTime.Now:yyyyMMddHHmmssfff}{Path.GetExtension(fileName)}");
			}

			// Retry briefly to ride out a transient lock; if the file is still held (e.g. the
			// downstream watcher has it open), the lock exception propagates and the caller skips
			// this file for the current run and retries it on the next run.
			MoveFileWithLockRetry(filePath, destPath);
		}
	}

	private static void MoveFileWithLockRetry(string sourcePath, string destPath)
	{
		const int maxAttempts = 5;
		for (int attempt = 1; ; attempt++)
		{
			try
			{
				File.Move(sourcePath, destPath);
				return;
			}
			catch (Exception ex) when (attempt < maxAttempts && IsFileLockException(ex))
			{
				Thread.Sleep(Math.Min(3000, attempt * attempt * 250));
			}
		}
	}

	private static string NormalizeWeekFolderForFileName(string? weekFolder)
	{
		if (string.IsNullOrWhiteSpace(weekFolder)) return "UnknownDate";

		var value = weekFolder.Trim();
		value = Regex.Replace(value, @"\s*-\s*", " to ");
		return value;
	}

	private static string SanitizeFileNameKeepSpaces(string input)
	{
		foreach (var c in Path.GetInvalidFileNameChars())
			input = input.Replace(c, '_');
		return input.Trim();
	}

	private static string SanitizePathSegment(string input)
	{
		foreach (var c in Path.GetInvalidFileNameChars())
			input = input.Replace(c, '_');
		return input.Trim();
	}

	private static string SanitizeFileName(string input)
	{
		foreach (var c in Path.GetInvalidFileNameChars())
			input = input.Replace(c, '_');
		return input.Trim();
	}

	private static void TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch { }
	}

	// True when an exception indicates a file is temporarily locked / in use by another process
	// (Windows sharing violation 32 / lock violation 33). These are transient: we skip the file
	// for the current run and let the next poll retry it, instead of marking a hard error.
	private static bool IsFileLockException(Exception ex)
	{
		for (var e = ex; e != null; e = e.InnerException)
		{
			var code = e.HResult & 0xFFFF;
			if (code == 32 || code == 33) // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
				return true;

			if (e is IOException)
			{
				var msg = e.Message ?? string.Empty;
				if (msg.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
					|| msg.Contains("locked a portion of the file", StringComparison.OrdinalIgnoreCase))
					return true;
			}
		}

		return false;
	}

	// Moves a completed output file from the staging folder into its final (watched) location.
	// The move is a rename on the same volume, so the watcher only ever sees a fully-written file.
	// Retries a few times to ride out transient locks (antivirus/indexer/late handle release),
	// which is why a plain write into the watched folder sometimes failed even with no obvious reader.
	private async Task MoveStagedOutputToFinalAsync(string stagePath, string finalPath, int labId, CancellationToken ct)
	{
		if (!File.Exists(stagePath))
			return;

		const int maxAttempts = 6;
		for (int attempt = 1; ; attempt++)
		{
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
				if (File.Exists(finalPath))
					File.Delete(finalPath);

				File.Move(stagePath, finalPath);
				_fileLog.Info($"Lab {labId}: published output to watched folder -> {finalPath}");
				return;
			}
			catch (IOException ex) when (attempt < maxAttempts)
			{
				var delay = TimeSpan.FromMilliseconds(Math.Min(5000, attempt * attempt * 250));
				_logger.LogWarning(ex, "Lab {LabId}: move to output folder failed (attempt {Attempt}/{MaxAttempts}) for {Path}. Retrying in {DelayMs}ms.", labId, attempt, maxAttempts, finalPath, delay.TotalMilliseconds);
				_fileLog.Warn($"Lab {labId}: move to output folder failed (attempt {attempt}/{maxAttempts}) for {finalPath}: {ex.Message}. Retrying in {delay.TotalMilliseconds:n0}ms.");
				await Task.Delay(delay, ct);
			}
			catch (UnauthorizedAccessException ex) when (attempt < maxAttempts)
			{
				var delay = TimeSpan.FromMilliseconds(Math.Min(5000, attempt * attempt * 250));
				_fileLog.Warn($"Lab {labId}: move to output folder blocked (attempt {attempt}/{maxAttempts}) for {finalPath}: {ex.Message}. Retrying in {delay.TotalMilliseconds:n0}ms.");
				await Task.Delay(delay, ct);
			}
		}
	}

	private void TryDeleteDirectory(string folder)
	{
		try
		{
			if (Directory.Exists(folder))
				Directory.Delete(folder, recursive: true);
		}
		catch (Exception ex)
		{
			_fileLog.Warn($"Failed to delete staging folder '{folder}': {ex.Message}");
		}
	}

	// Removes any leftover "~staging_*" temp folders directly under the given folder. These can
	// remain if a prior run was skipped mid-flight because a file was locked; sweeping them keeps
	// the folder clean and avoids stale partial files lingering on disk.
	//
	// Called for the lab base folder (where staging lives now) and for the week folder (where it
	// used to live), so an upgrade leaves nothing behind.
	private void CleanupStaleStagingFolders(string parentFolder)
	{
		try
		{
			if (!Directory.Exists(parentFolder))
				return;

			foreach (var dir in Directory.EnumerateDirectories(parentFolder, "~staging_*", SearchOption.TopDirectoryOnly))
				TryDeleteDirectory(dir);
		}
		catch (Exception ex)
		{
			_fileLog.Warn($"Failed to sweep stale staging folders under '{parentFolder}': {ex.Message}");
		}
	}

	/// <summary>
	/// Applies mapping changes saved in LRN Metrics (Admin &gt; Lab Mapping Manager) to the lab's own
	/// schema files. A problem is logged and the run goes on with the files as they are.
	/// </summary>
	private async Task SyncLabMappingFilesAsync(LabFileMap lab, CancellationToken ct)
	{
		// Only the lab's own files: a lab without one uses the shared schema, which no lab may change.
		var files = new (string SchemaType, string? Path)[]
			{
				("ClaimLevel", lab.ClaimLevelSchemaJsonPath),
				("LineLevel", lab.LineLevelSchemaJsonPath),
				("LIS", GetLabConfigValue(lab, "LIMSSchemaJsonPath"))
			}
			.Where(f => !string.IsNullOrWhiteSpace(f.Path))
			.Select(f => (f.SchemaType, ResolvePath(f.Path!)))
			.ToList();

		try
		{
			foreach (var r in await _mappingSync.SyncAsync(lab.LabId, files, ct))
			{
				var file = Path.GetFileName(r.FilePath);
				var what = $"Lab {lab.LabId}: {r.SchemaType} mapping version {r.VersionNo}";
				switch (r.Outcome)
				{
					case LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.UpToDate:
						break;
					case LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.Updated:
						_logger.LogInformation("{What} applied to {File}; previous file kept as {Archive}.", what, file, r.ArchivedTo);
						_fileLog.Info($"{what} applied to {file}; previous file kept as {r.ArchivedTo}.");
						break;
					default:
						var reason = r.Outcome switch
						{
							LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.FileChangedByHand =>
								"the file was edited by hand and matches no saved version, so it was not replaced",
							LRN.MasterFileProcessorWorker.Database.LabMappingSyncOutcome.FileMissing => "the file does not exist",
							_ => r.Detail
						};
						_logger.LogWarning("{What} NOT applied to {File}: {Reason}.", what, file, reason);
						_fileLog.Warn($"{what} NOT applied to {file}: {reason}.");
						break;
				}
			}
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			_logger.LogWarning(ex, "Lab {LabId}: saved mapping changes could not be checked; using the schema files as they are.", lab.LabId);
			_fileLog.Warn($"Lab {lab.LabId}: saved mapping changes could not be checked; using the schema files as they are. {ex.Message}");
		}
	}

	private static string ResolvePath(string path)	{
		if (string.IsNullOrWhiteSpace(path)) return path;
		if (Path.IsPathRooted(path)) return path;

		var normalized = path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
		return Path.Combine(AppContext.BaseDirectory, normalized);
	}
}
