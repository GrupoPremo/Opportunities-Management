/* =====================================================================================
   CIR automatic processing — queue table + approval trigger
   -------------------------------------------------------------------------------------
   Apply first in SCPDPRDDB01 (TEST) / SRM, then in production. Idempotent (re-runnable).

   Flow:
     1. The accountable approves the CIR (deliverable 10 of PCA / PCA_1:
        ACCOUNTABLE_STATUS_ID changes to 'APPROVED').
     2. TR_CIR_QUEUE_ON_APPROVAL inserts one PENDING row in CIR_PROCESS_QUEUE.
        It does NOTHING else: no HTTP, no SharePoint, no Claude API. A trigger runs inside the
        approval UPDATE — any slow or failing work here would block or roll back the approval.
     3. The program that uses the QualityGates library (app background service or the MCP tool)
        calls Class_Projects_Quality_Gates.CIR_ProcessQueue(), which downloads the spec, calls
        the Claude API, imports the CIR (FORM_CIR deliverable) and sets the row to DONE / ERROR.
     The UI can show "Processing CIR..." while the row is PENDING or PROCESSING (CIR_GetQueue).

   Manual requests (old CIRs, re-process after an error) are inserted by
   CIR_RequestProcessing(oppLineId) with REQUEST_SOURCE = 'MANUAL'.
   ===================================================================================== */

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ── 1. Queue table ──────────────────────────────────────────────────────────────────
IF OBJECT_ID('dbo.CIR_PROCESS_QUEUE', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.CIR_PROCESS_QUEUE
    (
        QUEUE_ID             int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CIR_PROCESS_QUEUE PRIMARY KEY,
        OPPORTUNITY_LINE_ID  nvarchar(50)   NOT NULL,
        STATUS               nvarchar(20)   NOT NULL CONSTRAINT DF_CIR_PQ_STATUS DEFAULT ('PENDING'),
                             -- PENDING · PROCESSING · DONE · ERROR · SKIPPED
        REQUEST_SOURCE       nvarchar(20)   NOT NULL CONSTRAINT DF_CIR_PQ_SOURCE DEFAULT ('MANUAL'),
                             -- APPROVAL (trigger) · MANUAL (CIR_RequestProcessing)
        REQUESTED_BY         nvarchar(50)   NOT NULL,
        REQUESTED_DATE       datetime2(0)   NOT NULL CONSTRAINT DF_CIR_PQ_REQ_DATE DEFAULT (SYSDATETIME()),
        ATTEMPTS             int            NOT NULL CONSTRAINT DF_CIR_PQ_ATTEMPTS DEFAULT (0),
        STARTED_DATE         datetime2(0)   NULL,     -- start of the last attempt
        FINISHED_DATE        datetime2(0)   NULL,     -- end of the last attempt
        FILE_NAME            nvarchar(260)  NULL,     -- spec file used
        RESULT_MESSAGE       nvarchar(max)  NULL,     -- error / summary of the last attempt
        INPUT_TOKENS         int            NULL,
        OUTPUT_TOKENS        int            NULL,
        CACHE_READ_TOKENS    int            NULL,
        CACHE_WRITE_TOKENS   int            NULL,
        COST_USD             decimal(10,4)  NULL,     -- accumulated over all attempts
        CONSTRAINT CK_CIR_PQ_STATUS CHECK (STATUS IN ('PENDING','PROCESSING','DONE','ERROR','SKIPPED')),
        CONSTRAINT CK_CIR_PQ_SOURCE CHECK (REQUEST_SOURCE IN ('APPROVAL','MANUAL'))
    );

    -- At most one active request per CIR
    CREATE UNIQUE INDEX UX_CIR_PQ_ACTIVE
        ON dbo.CIR_PROCESS_QUEUE (OPPORTUNITY_LINE_ID)
        WHERE STATUS IN ('PENDING','PROCESSING');

    -- Worker reads PENDING rows in FIFO order
    CREATE INDEX IX_CIR_PQ_STATUS ON dbo.CIR_PROCESS_QUEUE (STATUS, QUEUE_ID);
END
GO

-- ── 2. Trigger: CIR approved → enqueue ─────────────────────────────────────────────
CREATE OR ALTER TRIGGER dbo.TR_CIR_QUEUE_ON_APPROVAL
ON dbo.TRA_PROJECTS_DELIVERABLES
AFTER INSERT, UPDATE
AS
BEGIN
    -- NOCOUNT: the approval UPDATE must keep reporting its own row count to the library
    SET NOCOUNT ON;

    IF NOT UPDATE(ACCOUNTABLE_STATUS_ID) RETURN;

    INSERT INTO dbo.CIR_PROCESS_QUEUE (OPPORTUNITY_LINE_ID, STATUS, REQUEST_SOURCE, REQUESTED_BY)
    -- RTRIM: some OPP_LINE_ID values carry trailing spaces
    SELECT DISTINCT RTRIM(i.OPP_LINE_ID), 'PENDING', 'APPROVAL', LEFT(ISNULL(NULLIF(i.MODIFIED_BY, ''), 'TRIGGER'), 50)
    FROM   inserted i
    LEFT JOIN deleted d
           ON d.OPP_LINE_ID = i.OPP_LINE_ID AND d.STATUS_ID = i.STATUS_ID
          AND d.SGATE_ID = i.SGATE_ID AND d.DELIVERABLE_ID = i.DELIVERABLE_ID
    WHERE  i.STATUS_ID = 'PCA' AND i.SGATE_ID = 'PCA_1' AND i.DELIVERABLE_ID = 10
      AND  i.ACCOUNTABLE_STATUS_ID = 'APPROVED'
      AND  (d.OPP_LINE_ID IS NULL OR d.ACCOUNTABLE_STATUS_ID <> 'APPROVED')   -- only on the change to APPROVED
      -- already processed (CIR header exists) → nothing to do
      AND  NOT EXISTS (SELECT 1 FROM dbo.MAS_SPEC_CIR_HEADER h WHERE h.OPPORTUNITY_LINE_ID = i.OPP_LINE_ID)
      -- already queued → nothing to do (also protects UX_CIR_PQ_ACTIVE)
      AND  NOT EXISTS (SELECT 1 FROM dbo.CIR_PROCESS_QUEUE q
                       WHERE q.OPPORTUNITY_LINE_ID = i.OPP_LINE_ID AND q.STATUS IN ('PENDING','PROCESSING'));
END
GO

-- ── 3. (Optional) Enqueue the approved CIRs still pending today ─────────────────────
-- Same criterion as GetPendingCIR. Review the list before running it: each CIR costs
-- about 0.12–0.30 USD when processed. Left commented on purpose.
/*
INSERT INTO dbo.CIR_PROCESS_QUEUE (OPPORTUNITY_LINE_ID, STATUS, REQUEST_SOURCE, REQUESTED_BY)
SELECT RTRIM(a.OPP_LINE_ID), 'PENDING', 'MANUAL', 'BACKFILL'
FROM   dbo.TRA_PROJECTS_DELIVERABLES a
JOIN   dbo.TRA_PROJECTS b ON b.OPPORTUNITY_LINE_ID = a.OPP_LINE_ID
WHERE  a.STATUS_ID = 'PCA' AND a.SGATE_ID = 'PCA_1' AND a.DELIVERABLE_ID = 10
  AND  a.ACCOUNTABLE_STATUS_ID = 'APPROVED'
  AND  (a.USER_TEXT = '' OR a.USER_TEXT IS NULL) AND b.IsAbandoned = 0
  AND  NOT EXISTS (SELECT 1 FROM dbo.MAS_SPEC_CIR_HEADER h WHERE h.OPPORTUNITY_LINE_ID = a.OPP_LINE_ID)
  AND  NOT EXISTS (SELECT 1 FROM dbo.CIR_PROCESS_QUEUE q
                   WHERE q.OPPORTUNITY_LINE_ID = a.OPP_LINE_ID AND q.STATUS IN ('PENDING','PROCESSING'));
*/
