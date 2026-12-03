using Anthropic;
using Microsoft.Data.SqlClient;
using QUALITY_GATES.Cir;
using QUALITY_GATES.Models;
using SqlDataLayer.Models;
using static SqlDataLayer.SqlDbAccess;
using System.Data;
using System.Diagnostics;
using System.Net;
using System.Text;
using static QUALITY_GATES.Tools.Static_Local_Functions;

namespace QUALITY_GATES.Classes;

// =====================================================================================
//  CIR automatic processing (queue + Claude API)
// -------------------------------------------------------------------------------------
//  1. The accountable approves the CIR (deliverable 10 of PCA / PCA_1). The SQL trigger
//     TR_CIR_QUEUE_ON_APPROVAL inserts a PENDING row in CIR_PROCESS_QUEUE (Docs\CIR_PROCESS_QUEUE.sql).
//     Old CIRs or re-processing: CIR_RequestProcessing(oppLineId) inserts the row by hand.
//  2. The program that uses this library (app background service, MCP tool...) calls
//     CIR_ProcessQueue(). For each PENDING row:
//       spec file (DMS) → download (Microsoft Graph) → CirSpecParser (Claude API, one call)
//       → CIR<OppLineId>.json → CIR_ImportFromJsonFolder (creates the FORM_CIR deliverable).
//  3. The row ends DONE / SKIPPED / ERROR, or back to PENDING for a retry (max CIR_QUEUE_MAX_ATTEMPTS).
//  The UI can show "Processing CIR..." while CIR_GetQueue returns an active row (PENDING / PROCESSING).
//
//  Configuration (machine environment variables of the process, never in code or repo):
//    ANTHROPIC_API_KEY                                       Claude API
//    QG_GRAPH_TENANT_ID / QG_GRAPH_CLIENT_ID / QG_GRAPH_CLIENT_SECRET   SharePoint (Graph)
//    QG_CIR_WORK_FOLDER (optional)                           work folder; default %TEMP%\QualityGates_CIR
// =====================================================================================

/// <summary>One row of CIR_PROCESS_QUEUE.</summary>
public class CIR_QUEUE_ITEM
{
    public int       QueueId           { get; set; }
    public string    OpportunityLineId { get; set; } = string.Empty;
    public string    Status            { get; set; } = string.Empty;   // PENDING · PROCESSING · DONE · ERROR · SKIPPED
    public string    RequestSource     { get; set; } = string.Empty;   // APPROVAL · MANUAL
    public string    RequestedBy       { get; set; } = string.Empty;
    public DateTime  RequestedDate     { get; set; }
    public int       Attempts          { get; set; }
    public DateTime? StartedDate       { get; set; }
    public DateTime? FinishedDate      { get; set; }
    public string    FileName          { get; set; } = string.Empty;
    public string    ResultMessage     { get; set; } = string.Empty;
    public int?      InputTokens       { get; set; }
    public int?      OutputTokens      { get; set; }
    public int?      CacheReadTokens   { get; set; }
    public int?      CacheWriteTokens  { get; set; }
    public decimal?  CostUsd           { get; set; }

    /// <summary>True while the CIR is waiting or being processed — the UI shows "Processing CIR...".</summary>
    public bool IsActive => Status is CIR_QUEUE_STATUS.PENDING or CIR_QUEUE_STATUS.PROCESSING;
}

/// <summary>Status values of CIR_PROCESS_QUEUE.STATUS.</summary>
public static class CIR_QUEUE_STATUS
{
    public const string PENDING    = "PENDING";
    public const string PROCESSING = "PROCESSING";
    public const string DONE       = "DONE";
    public const string ERROR      = "ERROR";
    public const string SKIPPED    = "SKIPPED";
}

/// <summary>Result of processing one CIR.</summary>
public class CIR_PROCESS_RESULT
{
    public string            OpportunityLineId { get; set; } = string.Empty;
    public int?              QueueId           { get; set; }
    /// <summary>DONE · SKIPPED · ERROR (final) or RETRY (transient error: the queue row goes back to PENDING).</summary>
    public string            Outcome           { get; set; } = string.Empty;
    public string            Message           { get; set; } = string.Empty;
    public string            FileName          { get; set; } = string.Empty;
    public List<string>      ParseErrors       { get; set; } = [];   // "E0x: message" from CirSpecParser
    public int               WarningCount      { get; set; }
    public CIR_IMPORT_RESULT? Import           { get; set; }
    public long              InputTokens       { get; set; }
    public long              OutputTokens      { get; set; }
    public long              CacheReadTokens   { get; set; }
    public long              CacheWriteTokens  { get; set; }
    public decimal           CostUsd           { get; set; }
    public double            Seconds           { get; set; }
}

/// <summary>Result of CIR_DownloadFile.</summary>
public sealed class CIR_DOWNLOAD_RESULT
{
    public bool    Success    { get; init; }
    public string? LocalPath  { get; init; }
    public long    Bytes      { get; init; }
    public string? Message    { get; init; }
    public bool    IsNotFound { get; init; }   // the file does not exist in SharePoint (not transient)

    internal static CIR_DOWNLOAD_RESULT Ok(string path, long bytes, string? msg = null) =>
        new() { Success = true, LocalPath = path, Bytes = bytes, Message = msg };
    internal static CIR_DOWNLOAD_RESULT Fail(string msg, bool notFound = false) =>
        new() { Success = false, Message = msg, IsNotFound = notFound };
}

public partial class Class_Projects_Quality_Gates
{
    /// <summary>Attempts per queue row before it stays in ERROR (each attempt may call the paid API).</summary>
    public const int CIR_QUEUE_MAX_ATTEMPTS = 3;

    /// <summary>A PROCESSING row older than this is considered abandoned (process killed) and released.</summary>
    private const int CIR_QUEUE_STALE_MINUTES = 30;

    /// <summary>Minutes a row waits after a failed attempt (RETRY) before it can be claimed again.</summary>
    private const int CIR_QUEUE_RETRY_DELAY_MINUTES = 5;

    /// <summary>Days the per-run work folders are kept for diagnosis.</summary>
    private const int CIR_WORK_KEEP_DAYS = 7;

    /// <summary>Claude model used by CirSpecParser.</summary>
    private const string CIR_CLAUDE_MODEL = "claude-opus-5-5";

    // Opus 5.5 prices, USD per million tokens (input, output, cache read, cache write)
    private const decimal CIR_PRICE_IN = 4m, CIR_PRICE_OUT = 20m, CIR_PRICE_CACHE_READ = 0.4m, CIR_PRICE_CACHE_WRITE = 5m;

    private const string CIR_OUTCOME_RETRY = "RETRY";

    // ── Queue ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Queues a CIR for automatic processing (REQUEST_SOURCE = 'MANUAL'). Used for CIRs approved before the
    /// trigger existed, or to retry one that ended in ERROR. The CIR must be approved (deliverable 10 of
    /// PCA / PCA_1 with ACCOUNTABLE_STATUS_ID = 'APPROVED') and not processed yet (no MAS_SPEC_CIR_HEADER).
    /// Does nothing (Success=true, RecordsAffected=0) if it is already queued.
    /// To re-process a CIR that already has a header, its CIR rows and FORM_CIR deliverable must be deleted first.
    /// </summary>
    public async Task<SqlActionResult> CIR_RequestProcessing(
                                                                string OPPORTUNITY_LINE_ID,
                                                                string userRequester = "System",
                                                                CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(OPPORTUNITY_LINE_ID))
            return CIR_Fail("OPPORTUNITY_LINE_ID is required.");
        var oppLineId = OPPORTUNITY_LINE_ID.Trim();

        try
        {
            var approved = await CIR_LoadApprovedAsync(oppLineId, onlyPending: false, cancellationToken);
            if (!approved.Success) return CIR_Fail(approved.ErrorMessage);
            if (approved.Data is not { Count: > 0 })
                return CIR_Fail($"CIR '{oppLineId}' is not approved (deliverable 10 of PCA_1), or the project is abandoned or not found.");

            var header = await CIR_LoadHeaderAsync(oppLineId, cancellationToken);
            if (header.Error != null) return CIR_Fail(header.Error);
            if (header.Header != null)
                return CIR_Fail($"CIR '{oppLineId}' is already processed (CIR header exists). Delete it first to re-process.");

            const string sql = @"
                INSERT INTO dbo.CIR_PROCESS_QUEUE (OPPORTUNITY_LINE_ID, STATUS, REQUEST_SOURCE, REQUESTED_BY)
                SELECT @oppLineId, 'PENDING', 'MANUAL', @user
                WHERE  NOT EXISTS (SELECT 1 FROM dbo.CIR_PROCESS_QUEUE WITH (UPDLOCK, HOLDLOCK)
                                   WHERE OPPORTUNITY_LINE_ID = @oppLineId AND STATUS IN ('PENDING','PROCESSING'))";

            var r = await _db.NonQueryAsync(sql,
                new[] { new SqlParameter("@oppLineId", oppLineId), new SqlParameter("@user", CIR_User(userRequester)) },
                ct: cancellationToken);
            if (!r.Success) return CIR_Fail($"Error queuing CIR: {r.Message}");

            r.Message = r.RecordsAffected == 1 ? $"CIR '{oppLineId}' queued." : $"CIR '{oppLineId}' was already queued.";
            return r;
        }
        catch (Exception ex)
        {
            return CIR_Fail($"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Rows of CIR_PROCESS_QUEUE, newest first. <paramref name="OPPORTUNITY_LINE_ID"/> = only that CIR;
    /// <paramref name="onlyActive"/> = only PENDING / PROCESSING (what the UI needs for "Processing CIR...").
    /// </summary>
    public async Task<OperationResult<List<CIR_QUEUE_ITEM>>> CIR_GetQueue(
                                                                            string? OPPORTUNITY_LINE_ID = null,
                                                                            bool onlyActive = false,
                                                                            int top = 100,
                                                                            CancellationToken cancellationToken = default)
    {
        const string sql = @"
            SELECT TOP (@top) QUEUE_ID, OPPORTUNITY_LINE_ID, STATUS, REQUEST_SOURCE, REQUESTED_BY, REQUESTED_DATE,
                   ATTEMPTS, STARTED_DATE, FINISHED_DATE, FILE_NAME, RESULT_MESSAGE,
                   INPUT_TOKENS, OUTPUT_TOKENS, CACHE_READ_TOKENS, CACHE_WRITE_TOKENS, COST_USD
            FROM   dbo.CIR_PROCESS_QUEUE
            WHERE  (@oppLineId IS NULL OR OPPORTUNITY_LINE_ID = @oppLineId)
              AND  (@onlyActive = 0 OR STATUS IN ('PENDING','PROCESSING'))
            ORDER BY QUEUE_ID DESC";

        try
        {
            var q = await _db.SelectAsync(sql,
                new[]
                {
                    new SqlParameter("@top", SqlDbType.Int) { Value = Math.Clamp(top, 1, 10000) },
                    new SqlParameter("@oppLineId", SqlDbType.NVarChar, 50)
                        { Value = string.IsNullOrWhiteSpace(OPPORTUNITY_LINE_ID) ? DBNull.Value : OPPORTUNITY_LINE_ID.Trim() },
                    new SqlParameter("@onlyActive", SqlDbType.Bit) { Value = onlyActive }
                }, cancellationToken);

            if (!q.Success || q.DTResults == null)
                return OperationResult<List<CIR_QUEUE_ITEM>>.Fail($"Error: {q.Message}");

            return OperationResult<List<CIR_QUEUE_ITEM>>.Ok(q.DTResults.Rows.Cast<DataRow>().Select(CIR_MapQueueRow).ToList());
        }
        catch (Exception ex)
        {
            return OperationResult<List<CIR_QUEUE_ITEM>>.Fail($"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Processes the PENDING rows of CIR_PROCESS_QUEUE (oldest first, one at a time, at most
    /// <paramref name="maxItems"/>). Safe to run from several processes: each row is claimed with
    /// READPAST locks. Each CIR takes 40–90 s and costs about 0.12–0.30 USD.
    /// Rows stuck in PROCESSING for more than 30 min are released first.
    /// Fails without touching the queue if the configuration is missing (API key, Graph settings, catalog).
    /// </summary>
    /// <param name="maxItems">Maximum number of CIRs processed in this call.</param>
    /// <param name="userRequester">User recorded as creator of the CIR header and FORM_CIR deliverable.</param>
    /// <param name="workFolder">Work folder (downloads + JSON). null = QG_CIR_WORK_FOLDER or %TEMP%\QualityGates_CIR.</param>
    public async Task<OperationResult<List<CIR_PROCESS_RESULT>>> CIR_ProcessQueue(
                                                                                    int maxItems = 10,
                                                                                    string userRequester = "System",
                                                                                    string? workFolder = null,
                                                                                    CancellationToken cancellationToken = default)
    {
        var results = new List<CIR_PROCESS_RESULT>();
        try
        {
            var released = await CIR_ReleaseStaleQueueRowsAsync(cancellationToken);
            if (!released.Success) return OperationResult<List<CIR_PROCESS_RESULT>>.Fail(released.Message);

            CirRunContext? run = null;
            for (int i = 0; i < Math.Max(1, maxItems); i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Prepare once, and only if there is work (reads the catalog, checks the configuration)
                if (run == null)
                {
                    var pending = await CIR_GetQueue(null, onlyActive: true, top: 1, cancellationToken: cancellationToken);
                    if (!pending.Success) return OperationResult<List<CIR_PROCESS_RESULT>>.Fail(pending.ErrorMessage);
                    if (pending.Data is not { Count: > 0 }) break;

                    var prepared = await CIR_PrepareRunAsync(workFolder, cancellationToken);
                    if (!prepared.Success) return OperationResult<List<CIR_PROCESS_RESULT>>.Fail(prepared.ErrorMessage);
                    run = prepared.Data!;
                }

                var item = await CIR_ClaimNextQueueRowAsync(cancellationToken);
                if (item == null) break;

                var result = await CIR_ProcessCoreAsync(item.OpportunityLineId, run, userRequester, cancellationToken);
                result.QueueId = item.QueueId;

                if (result.Outcome == CIR_OUTCOME_RETRY && item.Attempts >= CIR_QUEUE_MAX_ATTEMPTS)
                {
                    result.Outcome = CIR_QUEUE_STATUS.ERROR;
                    result.Message = $"{result.Message} (gave up after {item.Attempts} attempts)";
                }

                await CIR_FinishQueueRowAsync(item.QueueId, result, cancellationToken);
                results.Add(result);
            }

            CIR_CleanOldWorkFolders(run?.Root);
            return OperationResult<List<CIR_PROCESS_RESULT>>.Ok(results);
        }
        catch (Exception ex)
        {
            return OperationResult<List<CIR_PROCESS_RESULT>>.Fail($"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Processes one approved CIR right now, WITHOUT using the queue (no CIR_PROCESS_QUEUE row is written).
    /// For tests and diagnosis; production callers should use CIR_RequestProcessing + CIR_ProcessQueue,
    /// which keep track of attempts and cost.
    /// </summary>
    public async Task<OperationResult<CIR_PROCESS_RESULT>> CIR_ProcessOne(
                                                                            string OPPORTUNITY_LINE_ID,
                                                                            string userRequester = "System",
                                                                            string? workFolder = null,
                                                                            CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(OPPORTUNITY_LINE_ID))
            return OperationResult<CIR_PROCESS_RESULT>.Fail("OPPORTUNITY_LINE_ID is required.");
        try
        {
            var prepared = await CIR_PrepareRunAsync(workFolder, cancellationToken);
            if (!prepared.Success) return OperationResult<CIR_PROCESS_RESULT>.Fail(prepared.ErrorMessage);

            var result = await CIR_ProcessCoreAsync(OPPORTUNITY_LINE_ID.Trim(), prepared.Data!, userRequester, cancellationToken);
            CIR_CleanOldWorkFolders(prepared.Data!.Root);
            return OperationResult<CIR_PROCESS_RESULT>.Ok(result);
        }
        catch (Exception ex)
        {
            return OperationResult<CIR_PROCESS_RESULT>.Fail($"Error: {ex.Message}");
        }
    }

    // ── SharePoint download ───────────────────────────────────────────────────────

    /// <summary>
    /// Downloads a CIR spec from SharePoint (library OpportunitiesSFDocs of GlobalProjectManagement) to a
    /// local / UNC folder. Tries by <paramref name="fileUniqueId"/> (the driveItem id that GetPendingCIR returns
    /// in Files[].FileUniqueID) and, if not found, by path OppLineId/FileName.
    /// Saved as destFolder\cir_&lt;OppLineId&gt;_&lt;FileName&gt;. Needs QG_GRAPH_* environment variables.
    /// </summary>
    public async Task<CIR_DOWNLOAD_RESULT> CIR_DownloadFile(
                                                            string fileUniqueId,
                                                            string oppLineId,
                                                            string fileName,
                                                            string destFolder,
                                                            bool overwrite = true,
                                                            CancellationToken cancellationToken = default)
    {
        // DMS fields come as padded NCHAR → always trim
        fileUniqueId = (fileUniqueId ?? "").Trim();
        oppLineId    = (oppLineId    ?? "").Trim();
        fileName     = (fileName     ?? "").Trim();

        if (fileUniqueId.Length == 0 && (oppLineId.Length == 0 || fileName.Length == 0))
            return CIR_DOWNLOAD_RESULT.Fail("FileUniqueID (or OppLineId + FileName) is required.");
        if (string.IsNullOrWhiteSpace(destFolder))
            return CIR_DOWNLOAD_RESULT.Fail("destFolder is required.");

        var safeName  = string.Join("_", fileName.Split(Path.GetInvalidFileNameChars()));
        var localPath = Path.Combine(destFolder, $"cir_{oppLineId}_{safeName}");

        try
        {
            Directory.CreateDirectory(destFolder);
            if (!overwrite && File.Exists(localPath))
                return CIR_DOWNLOAD_RESULT.Ok(localPath, new FileInfo(localPath).Length, "already existed");

            var settings = CirGraphSettings.FromEnvironment();
            var http     = CirGraph.Http;
            var driveId  = await CirGraph.GetDriveIdAsync(http, settings, cancellationToken);

            // 1) by id
            HttpResponseMessage? resp = null;
            if (fileUniqueId.Length > 0)
                resp = await CirGraph.GetAsync(http, settings,
                    $"drives/{driveId}/items/{Uri.EscapeDataString(fileUniqueId)}/content", cancellationToken);

            // 2) fallback by path
            if ((resp == null || resp.StatusCode == HttpStatusCode.NotFound) && oppLineId.Length > 0 && fileName.Length > 0)
            {
                resp?.Dispose();
                var path = $"{Uri.EscapeDataString(oppLineId)}/{Uri.EscapeDataString(fileName)}";
                resp = await CirGraph.GetAsync(http, settings, $"drives/{driveId}/root:/{path}:/content", cancellationToken);
            }

            using (resp)
            {
                if (resp == null || !resp.IsSuccessStatusCode)
                {
                    var body = resp == null ? "" : await resp.Content.ReadAsStringAsync(cancellationToken);
                    return CIR_DOWNLOAD_RESULT.Fail($"Graph {(int?)resp?.StatusCode}: {CIR_Trunc(body, 500)}",
                                                    notFound: resp?.StatusCode == HttpStatusCode.NotFound);
                }

                var tmp = localPath + ".part";
                await using (var fs = File.Create(tmp))
                    await resp.Content.CopyToAsync(fs, cancellationToken);
                File.Move(tmp, localPath, overwrite: true);
            }

            var size = new FileInfo(localPath).Length;
            return size == 0 ? CIR_DOWNLOAD_RESULT.Fail("Downloaded file is empty.")
                             : CIR_DOWNLOAD_RESULT.Ok(localPath, size);
        }
        catch (Exception ex)
        {
            return CIR_DOWNLOAD_RESULT.Fail(ex.Message);
        }
    }

    // ── Core ──────────────────────────────────────────────────────────────────────

    /// <summary>What a processing run needs once: parser (catalog + prompt) and work folders.</summary>
    private sealed class CirRunContext
    {
        public required CirSpecParser Parser { get; init; }
        public required string        Root   { get; init; }   // work root (old runs cleaned here)
        public required string        RunDir { get; init; }   // folder of this run
    }

    /// <summary>Checks the configuration and builds the parser. Nothing is queued or paid here.</summary>
    private async Task<OperationResult<CirRunContext>> CIR_PrepareRunAsync(string? workFolder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
            return OperationResult<CirRunContext>.Fail("Missing environment variable ANTHROPIC_API_KEY.");
        try { CirGraphSettings.FromEnvironment(); }
        catch (Exception ex) { return OperationResult<CirRunContext>.Fail(ex.Message); }

        var catalog = await Specs_ExportFamilyParametersJson(cancellationToken: ct);
        if (!catalog.Success) return OperationResult<CirRunContext>.Fail(catalog.ErrorMessage);

        var root = !string.IsNullOrWhiteSpace(workFolder) ? workFolder
                 : Environment.GetEnvironmentVariable("QG_CIR_WORK_FOLDER") is { Length: > 0 } env ? env
                 : Path.Combine(Path.GetTempPath(), "QualityGates_CIR");
        var runDir = Path.Combine(root, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(runDir);

        // One parser per run: the fixed instructions are cached by the API between CIRs
        var parser = new CirSpecParser(new AnthropicClient(), catalog.Data!, CIR_LoadPrompt(), CIR_CLAUDE_MODEL);
        return OperationResult<CirRunContext>.Ok(new CirRunContext { Parser = parser, Root = root, RunDir = runDir });
    }

    /// <summary>
    /// Processes one CIR. Never throws for business errors: the outcome says what happened.
    /// DONE / SKIPPED / ERROR are final; RETRY = transient error (download, API) worth another attempt.
    /// </summary>
    private async Task<CIR_PROCESS_RESULT> CIR_ProcessCoreAsync(
                                                                string oppLineId,
                                                                CirRunContext run,
                                                                string userRequester,
                                                                CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var res = new CIR_PROCESS_RESULT { OpportunityLineId = oppLineId };
        CIR_PROCESS_RESULT End(string outcome, string message)
        {
            res.Outcome = outcome;
            res.Message = message;
            res.Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            return res;
        }

        try
        {
            // 1 — already processed?
            var header = await CIR_LoadHeaderAsync(oppLineId, ct);
            if (header.Error != null)  return End(CIR_OUTCOME_RETRY, header.Error);
            if (header.Header != null) return End(CIR_QUEUE_STATUS.SKIPPED, "Already processed (CIR header exists).");

            // 2 — still approved? (and its files)
            var approved = await CIR_LoadApprovedAsync(oppLineId, onlyPending: false, ct);
            if (!approved.Success) return End(CIR_OUTCOME_RETRY, approved.ErrorMessage);
            var cir = approved.Data?.FirstOrDefault();
            if (cir == null)
                return End(CIR_QUEUE_STATUS.SKIPPED, "CIR not approved, project abandoned or not found.");

            // 3 — spec file
            var file = CIR_PickSpecFile(cir);
            if (file == null)
                return End(CIR_QUEUE_STATUS.ERROR, "No file attached to the CIR deliverable. Attach the customer spec and queue it again.");
            res.FileName = file.FileName.Trim();

            // 4 — download (each CIR in its own folder: the importer reads every CIR*.json of a folder)
            var cirDir = Path.Combine(run.RunDir, oppLineId);
            var dl = await CIR_DownloadFile(file.FileUniqueID, oppLineId, file.FileName, cirDir, cancellationToken: ct);
            if (!dl.Success)
                return End(dl.IsNotFound ? CIR_QUEUE_STATUS.ERROR : CIR_OUTCOME_RETRY, $"Download failed: {dl.Message}");

            // 5 — protection against two runs at the same time: check again right before paying
            header = await CIR_LoadHeaderAsync(oppLineId, ct);
            if (header.Error != null)  return End(CIR_OUTCOME_RETRY, header.Error);
            if (header.Header != null) return End(CIR_QUEUE_STATUS.SKIPPED, "Already processed (CIR header exists).");

            // 6 — Claude API
            CirParseResult parsed;
            try
            {
                parsed = await run.Parser.ParseAsync(dl.LocalPath!, oppLineId,
                                                     CIR_NormText(cir.ProductFamily), CIR_NormText(cir.OpportunityLineName), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return End(CIR_OUTCOME_RETRY, $"Claude API error: {ex.Message}");
            }

            res.InputTokens      = parsed.Usage.InputTokens;
            res.OutputTokens     = parsed.Usage.OutputTokens;
            res.CacheReadTokens  = parsed.Usage.CacheReadTokens;
            res.CacheWriteTokens = parsed.Usage.CacheWriteTokens;
            res.CostUsd          = CIR_Cost(parsed.Usage);
            res.WarningCount     = parsed.Warnings.Count;
            res.ParseErrors      = parsed.Errors.Select(e => $"{e.Code}: {e.Message}").ToList();

            var cirJsonPath = Path.Combine(cirDir, $"CIR{oppLineId}.json");
            await File.WriteAllTextAsync(cirJsonPath, parsed.CirJson, new UTF8Encoding(false), ct);

            // 7 — extraction errors: nothing is imported (E01/E02 have no family; the importer needs one)
            if (!parsed.Success)
            {
                var msg = string.Join(" | ", parsed.Errors.Select(e => $"{e.Code}: {e.Message} {e.HowToFix}".Trim()));
                var retry = parsed.Errors.Any(e => e.Code == "E08");   // model returned nothing: worth another try
                return End(retry ? CIR_OUTCOME_RETRY : CIR_QUEUE_STATUS.ERROR, msg);
            }

            // 8 — import (creates header, parameters, warnings and the FORM_CIR deliverable)
            var import = await CIR_ImportFromJsonFolder(cirDir, CIR_User(userRequester), ct);
            if (!import.Success) return End(CIR_OUTCOME_RETRY, $"Import error: {import.ErrorMessage}");
            var ir = import.Data?.FirstOrDefault();
            res.Import = ir;
            if (ir == null)      return End(CIR_QUEUE_STATUS.ERROR, "Import did not process the CIR JSON.");
            if (ir.Skipped)      return End(CIR_QUEUE_STATUS.SKIPPED, string.Join(" | ", ir.Warnings));
            if (!ir.Success)     return End(CIR_QUEUE_STATUS.ERROR, $"Import error: {ir.ErrorMessage}");

            return End(CIR_QUEUE_STATUS.DONE,
                $"Imported: {ir.ParametersUpdated} parameters with value, {ir.Warnings.Count} warnings" +
                (ir.DeliverableCreated ? ", FORM_CIR deliverable created" : "") +
                (ir.CirClosed ? ", CIR closed (all mandatory informed)" : "") + ".");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return End(CIR_OUTCOME_RETRY, $"Unexpected error: {ex.Message}");
        }
    }

    /// <summary>
    /// Chooses the customer spec among the files of the CIR deliverable:
    /// +3 name contains words of the opportunity line name · +2 PDF/DOCX/XLSX ·
    /// +1 spec/datasheet/requirement/customer/RFQ/CIR/drawing · −1 photo/foto/image/img/picture.
    /// Tie: PDF > DOCX > XLSX, then the most recent upload.
    /// </summary>
    private static DELIVERABLE_FILE? CIR_PickSpecFile(PENDING_CIR cir)
    {
        var files = (cir.Files ?? []).Where(f => !string.IsNullOrWhiteSpace(f.FileName)).ToList();
        if (files.Count == 0) return null;
        if (files.Count == 1) return files[0];

        var lineWords = (cir.OpportunityLineName ?? "")
            .Split([' ', '-', '_', '.', ',', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3).Select(w => w.ToLowerInvariant()).ToList();
        string[] good = ["spec", "datasheet", "requirement", "customer", "rfq", "cir", "drawing"];
        string[] bad  = ["photo", "foto", "image", "img", "picture"];

        static int ExtRank(string ext) => ext switch { ".pdf" => 3, ".docx" => 2, ".xlsx" => 1, _ => 0 };

        return files
            .Select(f =>
            {
                var name = f.FileName.Trim().ToLowerInvariant();
                var ext  = Path.GetExtension(name);
                int score = 0;
                if (lineWords.Any(name.Contains)) score += 3;
                if (ExtRank(ext) > 0)             score += 2;
                if (good.Any(name.Contains))      score += 1;
                if (bad.Any(name.Contains))       score -= 1;
                return (f, score, rank: ExtRank(ext));
            })
            .OrderByDescending(x => x.score).ThenByDescending(x => x.rank).ThenByDescending(x => x.f.UploadDate)
            .First().f;
    }

    // ── Queue helpers (raw connection: UPDATE ... OUTPUT with READPAST) ─────────────

    /// <summary>Takes the oldest PENDING row and marks it PROCESSING (ATTEMPTS + 1). null = nothing to do.</summary>
    private async Task<CIR_QUEUE_ITEM?> CIR_ClaimNextQueueRowAsync(CancellationToken ct)
    {
        const string sql = @"
            WITH nextRow AS (
                SELECT TOP (1) *
                FROM   dbo.CIR_PROCESS_QUEUE WITH (ROWLOCK, UPDLOCK, READPAST)
                WHERE  STATUS = 'PENDING'
                  -- a failed attempt waits a few minutes before the next one (also stops a run
                  -- from retrying the same row in a loop)
                  AND  (FINISHED_DATE IS NULL OR FINISHED_DATE < DATEADD(MINUTE, -@retryDelayMinutes, SYSDATETIME()))
                ORDER BY QUEUE_ID)
            UPDATE nextRow
            SET    STATUS = 'PROCESSING', ATTEMPTS = ATTEMPTS + 1, STARTED_DATE = SYSDATETIME(), FINISHED_DATE = NULL
            OUTPUT inserted.QUEUE_ID, inserted.OPPORTUNITY_LINE_ID, inserted.STATUS, inserted.REQUEST_SOURCE,
                   inserted.REQUESTED_BY, inserted.REQUESTED_DATE, inserted.ATTEMPTS, inserted.STARTED_DATE,
                   inserted.FINISHED_DATE, inserted.FILE_NAME, inserted.RESULT_MESSAGE, inserted.INPUT_TOKENS,
                   inserted.OUTPUT_TOKENS, inserted.CACHE_READ_TOKENS, inserted.CACHE_WRITE_TOKENS, inserted.COST_USD;";

        await using var conn = new SqlConnection(_db.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add(new SqlParameter("@retryDelayMinutes", CIR_QUEUE_RETRY_DELAY_MINUTES));
        var dt = new DataTable();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            dt.Load(reader);
        return dt.Rows.Count == 0 ? null : CIR_MapQueueRow(dt.Rows[0]);
    }

    /// <summary>Writes the outcome of an attempt. RETRY → back to PENDING. Tokens and cost are accumulated.</summary>
    private async Task CIR_FinishQueueRowAsync(int queueId, CIR_PROCESS_RESULT r, CancellationToken ct)
    {
        const string sql = @"
            UPDATE dbo.CIR_PROCESS_QUEUE
            SET    STATUS             = @status,
                   FINISHED_DATE      = SYSDATETIME(),
                   FILE_NAME          = COALESCE(@fileName, FILE_NAME),
                   RESULT_MESSAGE     = @message,
                   INPUT_TOKENS       = ISNULL(INPUT_TOKENS, 0)       + @in,
                   OUTPUT_TOKENS      = ISNULL(OUTPUT_TOKENS, 0)      + @out,
                   CACHE_READ_TOKENS  = ISNULL(CACHE_READ_TOKENS, 0)  + @cr,
                   CACHE_WRITE_TOKENS = ISNULL(CACHE_WRITE_TOKENS, 0) + @cw,
                   COST_USD           = ISNULL(COST_USD, 0)           + @cost
            WHERE  QUEUE_ID = @queueId";

        var status = r.Outcome == CIR_OUTCOME_RETRY ? CIR_QUEUE_STATUS.PENDING : r.Outcome;
        var message = r.Outcome == CIR_OUTCOME_RETRY ? $"Retry pending: {r.Message}" : r.Message;

        // CancellationToken.None: the result of a paid call must be recorded even if the caller is cancelling
        var u = await _db.NonQueryAsync(sql,
            new[]
            {
                new SqlParameter("@status",  status),
                new SqlParameter("@fileName", SqlDbType.NVarChar, 260) { Value = string.IsNullOrWhiteSpace(r.FileName) ? DBNull.Value : CIR_Trunc(r.FileName, 260) },
                new SqlParameter("@message", SqlDbType.NVarChar, -1) { Value = message },
                new SqlParameter("@in",   SqlDbType.Int) { Value = (int)r.InputTokens },
                new SqlParameter("@out",  SqlDbType.Int) { Value = (int)r.OutputTokens },
                new SqlParameter("@cr",   SqlDbType.Int) { Value = (int)r.CacheReadTokens },
                new SqlParameter("@cw",   SqlDbType.Int) { Value = (int)r.CacheWriteTokens },
                new SqlParameter("@cost", SqlDbType.Decimal) { Precision = 10, Scale = 4, Value = r.CostUsd },
                new SqlParameter("@queueId", queueId)
            }, ct: CancellationToken.None);

        if (!u.Success)
            throw new InvalidOperationException($"Error updating CIR_PROCESS_QUEUE {queueId}: {u.Message}");
    }

    /// <summary>PROCESSING rows older than CIR_QUEUE_STALE_MINUTES (killed process) → PENDING, or ERROR if out of attempts.</summary>
    private async Task<SqlActionResult> CIR_ReleaseStaleQueueRowsAsync(CancellationToken ct)
    {
        const string sql = @"
            UPDATE dbo.CIR_PROCESS_QUEUE
            SET    STATUS         = CASE WHEN ATTEMPTS >= @maxAttempts THEN 'ERROR' ELSE 'PENDING' END,
                   FINISHED_DATE  = SYSDATETIME(),
                   RESULT_MESSAGE = 'Processing interrupted (no result after ' + CAST(@staleMinutes AS varchar(10)) + ' min).'
            WHERE  STATUS = 'PROCESSING' AND STARTED_DATE < DATEADD(MINUTE, -@staleMinutes, SYSDATETIME())";

        return await _db.NonQueryAsync(sql,
            new[] { new SqlParameter("@maxAttempts", CIR_QUEUE_MAX_ATTEMPTS), new SqlParameter("@staleMinutes", CIR_QUEUE_STALE_MINUTES) },
            ct: ct);
    }

    private static CIR_QUEUE_ITEM CIR_MapQueueRow(DataRow row)
    {
        static int? IntN(DataRow r, string c) => r[c] == DBNull.Value ? null : Convert.ToInt32(r[c]);
        return new CIR_QUEUE_ITEM
        {
            QueueId           = GetInt(row, "QUEUE_ID"),
            OpportunityLineId = GetString(row, "OPPORTUNITY_LINE_ID").Trim(),
            Status            = GetString(row, "STATUS").Trim(),
            RequestSource     = GetString(row, "REQUEST_SOURCE").Trim(),
            RequestedBy       = GetString(row, "REQUESTED_BY").Trim(),
            RequestedDate     = GetDateTime(row, "REQUESTED_DATE"),
            Attempts          = GetInt(row, "ATTEMPTS"),
            StartedDate       = row["STARTED_DATE"]  is DateTime s ? s : null,
            FinishedDate      = row["FINISHED_DATE"] is DateTime f ? f : null,
            FileName          = GetString(row, "FILE_NAME"),
            ResultMessage     = GetString(row, "RESULT_MESSAGE"),
            InputTokens       = IntN(row, "INPUT_TOKENS"),
            OutputTokens      = IntN(row, "OUTPUT_TOKENS"),
            CacheReadTokens   = IntN(row, "CACHE_READ_TOKENS"),
            CacheWriteTokens  = IntN(row, "CACHE_WRITE_TOKENS"),
            CostUsd           = GetDecimalNullable(row, "COST_USD")
        };
    }

    // ── Small helpers ─────────────────────────────────────────────────────────────

    private static decimal CIR_Cost(CirUsage u) => Math.Round(
        (u.InputTokens * CIR_PRICE_IN + u.OutputTokens * CIR_PRICE_OUT
         + u.CacheReadTokens * CIR_PRICE_CACHE_READ + u.CacheWriteTokens * CIR_PRICE_CACHE_WRITE) / 1_000_000m, 4);

    private static string CIR_User(string? user) =>
        string.IsNullOrWhiteSpace(user) ? "System" : CIR_Trunc(user.Trim(), 50);

    private static string CIR_Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>cir_extraction_prompt.md, embedded in the assembly.</summary>
    private static string CIR_LoadPrompt()
    {
        var asm  = typeof(CirSpecParser).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("cir_extraction_prompt.md", StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException("Embedded resource cir_extraction_prompt.md not found.");
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Deletes run folders older than CIR_WORK_KEEP_DAYS. Never fails.</summary>
    private static void CIR_CleanOldWorkFolders(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            var limit = DateTime.Now.AddDays(-CIR_WORK_KEEP_DAYS);
            foreach (var dir in Directory.GetDirectories(root))
                if (Directory.GetCreationTime(dir) < limit)
                    try { Directory.Delete(dir, recursive: true); } catch { /* in use: next time */ }
        }
        catch { /* cleaning is best effort */ }
    }
}
