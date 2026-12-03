

using GrupoPremo.Intranet.Library.Models;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using QUALITY_GATES.Models;
using SqlDataLayer;
using SqlDataLayer.Models;
using static SqlDataLayer.SqlDbAccess;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UtilidadesFichero;
using static QUALITY_GATES.Tools.Static_Local_Functions;
using  QUALITY_GATES.Classes;
namespace QUALITY_GATES.Classes;
public partial class Class_Projects_Quality_Gates // Reader provide functions to display in UI current staus of projects and quality gates
{
    /// <summary>
    /// CIRs pending of automatic processing: CIR form (deliverable 10 of PCA / PCA_1) approved by the
    /// accountable (ACCOUNTABLE_STATUS_ID = 'APPROVED'), project not abandoned, and
    ///   - no CIR header yet in MAS_SPEC_CIR_HEADER (not processed by CIR_ImportFromJsonFolder), and
    ///   - USER_TEXT empty (the old Claude Code flow wrote its HTML result there; most of those CIRs
    ///     have no header, so without this condition they would be processed again).
    /// Each item comes with the files attached to the deliverable (DMS).
    /// </summary>
    public Task<OperationResult<List<PENDING_CIR>>> GetPendingCIR(CancellationToken cancellationToken = default)
        => CIR_LoadApprovedAsync(filterOppLineId: null, onlyPending: true, cancellationToken);

    /// <summary>
    /// Approved CIRs (deliverable 10 of PCA / PCA_1, ACCOUNTABLE_STATUS_ID = 'APPROVED', project not abandoned).
    /// <paramref name="filterOppLineId"/> = only that opportunity line. <paramref name="onlyPending"/> = apply the
    /// GetPendingCIR conditions (no CIR header and empty USER_TEXT).
    /// </summary>
    private async Task<OperationResult<List<PENDING_CIR>>> CIR_LoadApprovedAsync(
                                                                                    string? filterOppLineId,
                                                                                    bool onlyPending,
                                                                                    CancellationToken cancellationToken = default)
    {
        const string sql = @"
      SELECT a.OPP_LINE_ID, a.STATUS_ID, a.SGATE_ID, a.DELIVERABLE_ID,
             b.OPPORTUNITY_NAME, b.OPPORTUNITY_LNE_NAME, b.MATNR, b.DESCRIPTION, b.PRODUCT_CATEGORY, b.PRODUCT_FAMILY,
             a.DELIVERABLE_STATUS_ID, a.ACCOUNTABLE_STATUS_ID, a.USER_TEXT
      FROM dbo.TRA_PROJECTS_DELIVERABLES a
      JOIN dbo.TRA_PROJECTS b ON b.OPPORTUNITY_LINE_ID = a.OPP_LINE_ID
      WHERE a.STATUS_ID = @StatusId AND a.SGATE_ID = @SGateId AND a.DELIVERABLE_ID = @DelivId
        AND a.ACCOUNTABLE_STATUS_ID = 'APPROVED'
        AND b.IsAbandoned = 0
        AND (@OppLineId IS NULL OR a.OPP_LINE_ID = @OppLineId)
        AND (@OnlyPending = 0 OR (
                 (a.USER_TEXT = '' OR a.USER_TEXT IS NULL)
             AND NOT EXISTS (SELECT 1 FROM dbo.MAS_SPEC_CIR_HEADER h WHERE h.OPPORTUNITY_LINE_ID = a.OPP_LINE_ID)))";

        var parameters = new[]
        {
            new SqlParameter("@StatusId", "PCA"),
            new SqlParameter("@SGateId",  "PCA_1"),
            new SqlParameter("@DelivId",  10),
            new SqlParameter("@OppLineId", SqlDbType.NVarChar, 50) { Value = string.IsNullOrWhiteSpace(filterOppLineId) ? DBNull.Value : filterOppLineId.Trim() },
            new SqlParameter("@OnlyPending", SqlDbType.Bit) { Value = onlyPending }
        };

        var queryResult = await _db.SelectAsync(sql, parameters, cancellationToken);
        if (!queryResult.Success || queryResult.DTResults == null)
            return OperationResult<List<PENDING_CIR>>.Fail($"Error: {queryResult.Message}");

        try
        {
            var resultList = new List<PENDING_CIR>();
            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                string oppLineId = GetString(row, "OPP_LINE_ID");
                string statusId = GetString(row, "STATUS_ID");
                string sgateId = GetString(row, "SGATE_ID");
                int delivId = GetInt(row, "DELIVERABLE_ID");

                var filesResult = await Get_DMS_Files_Per_Deliverable(
                    oppLineId, statusId, sgateId, delivId.ToString());

                var files = filesResult.Success ? filesResult.Data ?? new List<DELIVERABLE_FILE>()
                                                : new List<DELIVERABLE_FILE>();

                resultList.Add(new PENDING_CIR
                {
                    OppLineId           = oppLineId,
                    StatusId            = statusId,
                    SGateId             = sgateId,
                    DeliverableId       = delivId,
                    OpportunityName     = GetString(row, "OPPORTUNITY_NAME"),
                    OpportunityLineName = GetString(row, "OPPORTUNITY_LNE_NAME"),
                    Matnr               = GetString(row, "MATNR"),
                    Description         = GetString(row, "DESCRIPTION"),
                    ProductCategory     = GetString(row, "PRODUCT_CATEGORY"),
                    ProductFamily       = GetString(row, "PRODUCT_FAMILY"),
                    DeliverableStatusId = GetString(row, "DELIVERABLE_STATUS_ID"),
                    AccountableStatusId = GetString(row, "ACCOUNTABLE_STATUS_ID"),
                    UserText            = GetString(row, "USER_TEXT"),
                    HasFiles            = files.Count > 0,
                    Files               = files
                });
            }
            return OperationResult<List<PENDING_CIR>>.Ok(resultList);
        }
        catch (Exception ex)
        {
            return OperationResult<List<PENDING_CIR>>.Fail($"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Get enumeration of a given status for understanding state of current status
    /// </summary>
    /// <param name="STATUS_TO_CHECK">Unique Sales Forve ID of the project to display data</param>
    /// <param name="Role">Role to apply responsible or Accountant</param>
    /// <returns>Enumeration that indicates nature of status for generating standard icons</returns>
    /// 

    public async Task<OperationResult<StatusState>> Get_Deliverable_Status_Current_Enumeration(string STATUS_TO_CHECK,DeliverableRolesEstructure Role)
    {
        const string sqlStatus = @"
                     SELECT IS_FINAL_STATE,IS_PENDING_REVIEW,IS_INITIAL_STATE,IS_IN_PROGRESS,IS_REJECTED
                     FROM dbo.MAS_GATE_STATUS
                     WHERE MODULE_ID=@Module AND KEY_PROCESS=@Keyprocess AND GATE_STATUS_ID=@Status_To_Check";
        string RoleQuery = string.Empty;
        switch (Role)
        {
            case  DeliverableRolesEstructure.Responsible:
                RoleQuery = "DEL_RESP";
                break;
            case DeliverableRolesEstructure.Accountable:
                RoleQuery = "DEL_ACC";
                break;
            default:
                return OperationResult<StatusState>.Fail("Error: Invalid role specified.");
        }

        CancellationToken cancellationToken = default;
        var parameters = new[]
        {
            new SqlParameter("@Module",         _MODULE_ID),
            new SqlParameter("@Keyprocess",     RoleQuery),
            new SqlParameter("@Status_To_Check", STATUS_TO_CHECK)
        };

        var queryResult = await _db.SelectAsync(sqlStatus, parameters, cancellationToken);
        if (!queryResult.Success || queryResult.DTResults == null)
            return OperationResult<StatusState>.Fail($"Error: {queryResult.Message}");

        if (queryResult.DTResults.Rows.Count == 0)
            return OperationResult<StatusState>.Fail($"Error: Status '{STATUS_TO_CHECK}' not found.");

        if (queryResult.DTResults.Rows.Count > 1)
            return OperationResult<StatusState>.Fail($"Error: Multiple records found for status '{STATUS_TO_CHECK}'.");

        var row = queryResult.DTResults.Rows[0];

        if (GetBoolean(row, "IS_FINAL_STATE"))   return OperationResult<StatusState>.Ok(StatusState.Completed);
        if (GetBoolean(row, "IS_PENDING_REVIEW")) return OperationResult<StatusState>.Ok(StatusState.Pendingreview);
        if (GetBoolean(row, "IS_INITIAL_STATE"))  return OperationResult<StatusState>.Ok(StatusState.NotStarted);
        if (GetBoolean(row, "IS_IN_PROGRESS"))    return OperationResult<StatusState>.Ok(StatusState.InProgress);
        if (GetBoolean(row, "IS_REJECTED")) return OperationResult<StatusState>.Ok(StatusState.Rejected);

        return OperationResult<StatusState>.Fail($"Error: No valid state flag found for status '{STATUS_TO_CHECK}'.");
    }

    private static string SQL_Get_Accountant_Pending_Approval_MyTasks(Module_ID CurrentModule)
    {
        switch (CurrentModule)
        {
            case Module_ID.Q_GATES:
                return @"
            SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,'' AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_ACC' AND T2.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T2.IS_PENDING_REVIEW=1
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP'  AND T8.MODULE_ID=@ModuleId 
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC' AND T9.MODULE_ID=@ModuleId 
            WHERE T1.ACCOUNTABLE_USER_ID=@UserId AND  T3.Is_Q_GATES=1 AND IsAbandoned=0";
            case Module_ID.Q_GATES_PR:
                return @"
            SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,'' AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_ACC' AND T2.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T2.IS_PENDING_REVIEW=1
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP'  AND T8.MODULE_ID=@ModuleId 
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC' AND T9.MODULE_ID=@ModuleId 
            WHERE T1.ACCOUNTABLE_USER_ID=@UserId AND  T3.Is_Q_GATES_PR=1 AND IsAbandoned=0";
            default:
                return string.Empty;
        }
    }

    private static string SQL_Get_Accountant_Pending_Allocate_User_ID(Module_ID CurrentModule)
    {
        switch (CurrentModule)
        {
            case Module_ID.Q_GATES:
                return $@"SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,'' AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_ACC' AND T2.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T2.IS_FINAL_STATE <> 1
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID AND T4.STATUS_MODULE=@ModuleId
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID 
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP' AND T8.MODULE_ID=@ModuleId 
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC'  AND T9.MODULE_ID=@ModuleId 
            WHERE T1.ACCOUNTABLE_USER_ID=@UserId AND T3.Is_Q_GATES=1 AND IsAbandoned=0 ";
            case Module_ID.Q_GATES_PR:
                return $@"SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,'' AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_ACC' AND T2.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T2.IS_FINAL_STATE <> 1
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID AND T4.STATUS_MODULE=@ModuleId
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID 
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP' AND T8.MODULE_ID=@ModuleId 
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC'  AND T9.MODULE_ID=@ModuleId 
            WHERE T1.ACCOUNTABLE_USER_ID=@UserId AND T3.Is_Q_GATES_PR=1 AND IsAbandoned=0";

            default:
                return string.Empty;
        }
    }


    // Pending Tasks as accountable = 
    private static string SQL_Get_Responsible_Pending_Approval_MyTasks(Module_ID CurrentModule)
    {
        switch (CurrentModule)
        {
            case Module_ID.Q_GATES:
                return $@"SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,'' AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_RESP' AND T2.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T2.IS_FINAL_STATE <> 1
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID AND T4.STATUS_MODULE=@ModuleId
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP' AND T8.MODULE_ID=@ModuleId 
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC' AND T9.MODULE_ID=@ModuleId 
            WHERE T1.RESPONSIBLE_USER_ID=@UserId AND T3.Is_Q_GATES=1 AND IsAbandoned=0";
            case Module_ID.Q_GATES_PR:
                return $@"SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,'' AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_RESP' AND T2.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T2.IS_FINAL_STATE <> 1
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID AND T4.STATUS_MODULE=@ModuleId
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP' AND T8.MODULE_ID=@ModuleId 
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC' AND T9.MODULE_ID=@ModuleId 
            WHERE T1.RESPONSIBLE_USER_ID=@UserId AND T3.Is_Q_GATES_PR=1 AND IsAbandoned=0";

            default:
                return string.Empty;
        }
    }
        
    // Pending Tasks of responsible are not final_state


    private static string SQL_Get_CollaboratorR_Pending_Approval_MyTasks(Module_ID CurrentModule)
    {
        switch (CurrentModule)
        {
            case Module_ID.Q_GATES:
                return $@"SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                          T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                          T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                          T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                          T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                          ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                          T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,T10.RESP_COMMENT AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
                  FROM dbo.TRA_PROJECTS_DELIVERABLES T1
                  JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId   AND T2.KEY_PROCESS='DEL_RESP' AND T2.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T2.IS_FINAL_STATE <> 1
                  JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
                  JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId  AND T4.STATUS_ID=T1.STATUS_ID
                  JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID 
                  JOIN dbo.TRA_PROJECTS_DELIVERABLE_COOPERATION T10 ON T1.OPP_LINE_ID=T10.OPP_LINE_ID AND T1.STATUS_ID=T10.STATUS_ID AND T1.SGATE_ID=T10.SGATE_ID AND T1.DELIVERABLE_ID=T10.DELIVERABLE_ID
                  LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
                  LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
                  LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP' AND T8.MODULE_ID=@ModuleId  
                  LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC'  AND T9.MODULE_ID=@ModuleId  
                  WHERE T10.User_ID=@UserId AND T3.Is_Q_GATES=1 AND IsAbandoned=0";
            case Module_ID.Q_GATES_PR:
                return $@"SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                          T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                          T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                          T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,
                          T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                          ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                          T3.SALES_ORGANIZATION,T3.OWNER_SF,T3.PRODUCT_CATEGORY,T3.BUSINESS_UNIT,T10.RESP_COMMENT AS COMMENT,T3.[MATNR],T3.[DESCRIPTION]
                  FROM dbo.TRA_PROJECTS_DELIVERABLES T1
                  JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId   AND T2.KEY_PROCESS='DEL_RESP' AND T2.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T2.IS_FINAL_STATE <> 1
                  JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
                  JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId  AND T4.STATUS_ID=T1.STATUS_ID
                  JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID 
                  JOIN dbo.TRA_PROJECTS_DELIVERABLE_COOPERATION T10 ON T1.OPP_LINE_ID=T10.OPP_LINE_ID AND T1.STATUS_ID=T10.STATUS_ID AND T1.SGATE_ID=T10.SGATE_ID AND T1.DELIVERABLE_ID=T10.DELIVERABLE_ID
                  LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
                  LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
                  LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP'  AND T8.MODULE_ID=@ModuleId  
                  LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC'  AND T9.MODULE_ID=@ModuleId  

                  WHERE T10.User_ID=@UserId AND T3.Is_Q_GATES_PR=1 AND IsAbandoned=0";
            default:
                return string.Empty;
        }
    }

    private static string SQL_Get_Deliverable() => @$"
            SELECT T1.OPP_LINE_ID,T1.STATUS_ID,T1.SGATE_ID,T1.DELIVERABLE_ID,T1.DELIVERABLE_STATUS_ID,T1.ACCOUNTABLE_STATUS_ID,T1.DELIVERABLE_CREATION_TYPE,
                    T1.DELIVERABLE_NAME,T1.DELIVERABLE_ACEPTANCE_CRITERIA,T1.PLANNED_START_DATE,T1.PLANNED_END_DATE,T1.ACTUAL_START_DATE,T1.ACTUAL_END_DATE,T1.USER_START_DATE,
                    T1.USER_FINISH_DATE,T1.RESPONSIBLE_JOB_ID,T1.ACCOUNTABLE_JOB_ID,T1.RESPONSIBLE_USER_ID,T1.ACCOUNTABLE_USER_ID,T1.CREATED_BY,T1.CREATED_DATE,T1.MODIFIED_BY,
                    T1.MODIFIED_DATE,T1.USER_TEXT,T1.NEXT_GATE_TRIGGERS,T1.PATH_TO_SAVE,T5.GATE_TEXT_EXPLANATION,T4.STATUS_DESCRIPTION,ISNULL(T3.PDCC_LINK,'') PDCC_LINK,
                    T3.OPPORTUNITY_ID,ISNULL(T6.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_RESP,ISNULL(T7.JOB_TITLE_DESCRIPTION,'') AS JOB_DESCRIP_ACC,
                    ISNULL(T8.GATE_STATUS_DESC,'') AS DEL_STATUS_DESC,ISNULL(T9.GATE_STATUS_DESC,'') AS ACC_STATUS_DESC,T3.Priority,T3.OPPORTUNITY_NAME,T3.OPPORTUNITY_LNE_NAME,
                    T3.SALES_ORGANIZATION,ISNULL(T10.INSTRUCTION_LINK,'') INSTRUCTION_LINK,ISNULL(T10.SAMPLE_LINK,'') SAMPLE_LINK
            FROM dbo.TRA_PROJECTS_DELIVERABLES T1
            JOIN dbo.MAS_GATE_STATUS T2 ON T2.MODULE_ID=@ModuleId AND T2.KEY_PROCESS='DEL_RESP' AND T2.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID 
            JOIN dbo.TRA_PROJECTS T3 ON T3.OPPORTUNITY_LINE_ID=T1.OPP_LINE_ID
            JOIN dbo.MAS_STATUS T4 ON T4.STATUS_MODULE=@ModuleId AND T4.STATUS_ID=T1.STATUS_ID
            JOIN dbo.TRA_PROJECTS_GATES T5 ON T5.OPP_LINE_ID=T1.OPP_LINE_ID  AND T5.STATUS_ID=T1.STATUS_ID AND T5.SGATE_ID=T1.SGATE_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T6 ON T6.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
            LEFT JOIN dbo.MAS_JOB_TITLES T7 ON T7.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
            LEFT JOIN dbo.MAS_GATE_STATUS T8 ON T8.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T8.KEY_PROCESS='DEL_RESP'  
            LEFT JOIN dbo.MAS_GATE_STATUS T9 ON T9.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T9.KEY_PROCESS='DEL_ACC' 
            LEFT JOIN dbo.MAS_DELIVERABLES T10 ON T10.MODULE_ID=@ModuleId AND T10.STATUS_ID=T1.STATUS_ID AND T10.SGATE_ID=T1.SGATE_ID AND T10.SEQUENCE=T1.DELIVERABLE_ID
            WHERE T1.OPP_LINE_ID=@OppLineId AND T1.STATUS_ID = @GateId AND T1.SGATE_ID = @StatusId AND T1.DELIVERABLE_ID= @DelivID";

    public async Task<OperationResult<GATES_DELIVERABLES>> Get_Deliverable(string OPP_LINE_ID, string STATUS_ID, string GATE_ID, int DELIVERABLE_ID)
    {
        CancellationToken cancellationToken = default;
        GATES_DELIVERABLES resultDel= new GATES_DELIVERABLES();
        var paramsCommentsDeliverable = new[]
                {
                    new SqlParameter("@OppLineId", OPP_LINE_ID),
                    new SqlParameter("@GateId",    STATUS_ID),
                    new SqlParameter("@StatusId",  GATE_ID),
                    new SqlParameter("@DelivID",   DELIVERABLE_ID)
                };
        var paramsCommentsAcc = new[]
{
                    new SqlParameter("@OppLineId",  OPP_LINE_ID),
                    new SqlParameter("@GateId",    STATUS_ID),
                    new SqlParameter("@StatusId",  GATE_ID),
                    new SqlParameter("@DelivID",    DELIVERABLE_ID)
                };
        var paramsDeliverable = new[]
{                   new SqlParameter("@ModuleId",  _MODULE_ID),
                    new SqlParameter("@OppLineId",  OPP_LINE_ID),
                    new SqlParameter("@GateId",    STATUS_ID),
                    new SqlParameter("@StatusId",  GATE_ID),
                    new SqlParameter("@DelivID",    DELIVERABLE_ID)
                };
        // Responsible comments (KEY_PROCESS='DELIV')
        var delivCommentsResult = await _db.SelectAsync(SQL_Projects_Deliverable_Comments_Per_Deliverable(), paramsCommentsDeliverable, cancellationToken);
        var delivComments = new List<DELIVERABLES_COMMENTS>();
        if (delivCommentsResult.Success && delivCommentsResult.DTResults != null)
        {
            foreach (DataRow cr in delivCommentsResult.DTResults.Rows)
                delivComments.Add(new DELIVERABLES_COMMENTS
                {
                    OppLineId = OPP_LINE_ID,
                    Gate_Id = STATUS_ID,
                    StatusiD = GATE_ID,
                    DeliverableID = DELIVERABLE_ID,
                    Id = new Guid(GetString(cr, "COMMENT_ID")),
                    COMMENT_TEXT = GetString(cr, "COMMENT_TEXT"),
                    USER = GetString(cr, "COMMENT_BY"),
                    COMMENT_DATE = GetDateTime(cr, "COMMENT_DATE"),
                });
        }

        // Accountant comments (KEY_PROCESS='ACC')
        var accCommentsResult = await _db.SelectAsync(SQL_Projects_Deliverable_Comments_Accountant_Per_Deliverable(), paramsCommentsAcc, cancellationToken);
        var accComments = new List<DELIVERABLES_COMMENTS>();
        if (accCommentsResult.Success && accCommentsResult.DTResults != null)
        {
            foreach (DataRow cr in accCommentsResult.DTResults.Rows)
                accComments.Add(new DELIVERABLES_COMMENTS
                {
                    OppLineId = OPP_LINE_ID,
                    Gate_Id = STATUS_ID,
                    StatusiD = GATE_ID,
                    DeliverableID = DELIVERABLE_ID,
                    Id = new Guid(GetString(cr, "COMMENT_ID")),
                    COMMENT_TEXT = GetString(cr, "COMMENT_TEXT"),
                    USER = GetString(cr, "COMMENT_BY"),
                    COMMENT_DATE = GetDateTime(cr, "COMMENT_DATE"),
                });
        }

        // Files from DMS for this deliverable
        var filesResult = await Get_DMS_Files_Per_Deliverable(OPP_LINE_ID, STATUS_ID, GATE_ID, DELIVERABLE_ID.ToString());
        var delivFiles = filesResult.Success ? filesResult.Data : new List<DELIVERABLE_FILE>();

        // Recovery of deliverable
        var queryResult = await _db.SelectAsync(SQL_Get_Deliverable(), paramsDeliverable , cancellationToken);
        if (!queryResult.Success || queryResult.DTResults == null)
            return OperationResult<GATES_DELIVERABLES>.Fail($"Error: {queryResult.Message}");
        try
        {
            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                resultDel = new GATES_DELIVERABLES
                {
                    OPP_LINE_ID = OPP_LINE_ID,
                    STATUS_ID = STATUS_ID,
                    ACTION_ID = GATE_ID,
                    DELIVERABLE_SEQUENCE = DELIVERABLE_ID,
                    DELIVERABLE_DESCRIPTION = GetString(row, "DELIVERABLE_NAME"),
                    DELIVERABLE_TYPE_GENERATION = GetString(row, "DELIVERABLE_CREATION_TYPE"),
                    DELIVERABLE_TYPE = GetString(row, "DELIVERABLE_CREATION_TYPE"),
                    DELIVERABLE_ACCEPTANCE_CRITERIA = GetString(row, "DELIVERABLE_ACEPTANCE_CRITERIA"),
                    PATH_TO_SAVE_FILES = GetString(row, "PATH_TO_SAVE"),
                    DELIVERABLE_STATUS_ID = GetString(row, "DELIVERABLE_STATUS_ID"),
                    ACCOUNTED_STATUS_ID = GetString(row, "ACCOUNTABLE_STATUS_ID"),
                    RESPONSIBLE_JOB_ID = GetString(row, "RESPONSIBLE_JOB_ID"),
                    ACCOUNTABLE_JOB_ID = GetString(row, "ACCOUNTABLE_JOB_ID"),
                    RESPONSIBLE_JOB_NAME = GetString(row, "JOB_DESCRIP_RESP"),
                    ACCOUNTABLE_JOB_NAME = GetString(row, "JOB_DESCRIP_ACC"),
                    RESPONSIBLE_USER_ID = GetString(row, "RESPONSIBLE_USER_ID"),
                    ACCOUNTABLE_USER_ID = GetString(row, "ACCOUNTABLE_USER_ID"),
                    RESPONSIBLE_USER_NAME="",
                    ACCOUNTABLE_USER_NAME="",
                    PLANNED_START_DATE = GetDateOnly(row, "PLANNED_START_DATE"),
                    PLANNED_END_DATE = GetDateOnly(row, "PLANNED_END_DATE"),
                    ACTUAL_START_DATE = GetDateOnly(row, "ACTUAL_START_DATE"),
                    ACTUAL_END_DATE = GetDateOnly(row, "ACTUAL_END_DATE"),
                    USER_START_DATE = GetDateOnly(row, "USER_START_DATE"),
                    USER_END_DATE = GetDateOnly(row, "USER_FINISH_DATE"),
                    DELIVERABLE_USER_TEXT = GetString(row, "USER_TEXT"),
                    ACCOUNTED_STATUS_DESCRIPTION = GetString(row, "ACC_STATUS_DESC"),
                    DELIVERABLE_STATUS_DESCRIPTION = GetString(row, "DEL_STATUS_DESC"),
                    LINK_TO_INSTRUCTION_TO_FOLLOW = GetString(row, "INSTRUCTION_LINK"),
                    LINK_TO_TEMPLATE = GetString(row, "SAMPLE_LINK"),
                    LINK_TO_PDCC = GetString(row, "PDCC_LINK"),
                    DeliverableFiles = delivFiles,
                    DeliverableComments = delivComments,
                    AccountantComments = accComments
                };
                break;
            }
            return OperationResult<GATES_DELIVERABLES>.Ok(resultDel);
        }
        
        catch (Exception ex)
        {
            return OperationResult<GATES_DELIVERABLES>.Fail($"Error: {ex.Message}");
        }
     

        }

    public async Task<OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>> Get_Tasks_Pending_To_Allocate(DeliverableRolesEstructure Role, string USER_THAT_REQUEST)
    {
       // Check if user can execute this function with keyprocess
        
        var paramsAcc = new[] { new SqlParameter("@ModuleId", _MODULE_ID),
                                new SqlParameter("@UserId", string.Empty) }; // No user allocated means empty string
        CancellationToken cancellationToken = default;
        string SqlString = string.Empty;
        switch (Role)
        {
            case DeliverableRolesEstructure.Responsible:
                SqlString = SQL_Get_Responsible_Pending_Approval_MyTasks(_MODULE_ID_ENUM);
                break;
            case DeliverableRolesEstructure.Accountable:
                SqlString = SQL_Get_Accountant_Pending_Allocate_User_ID(_MODULE_ID_ENUM);
                break;
            default:
                return OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>.Fail($"Error: Invalid role specified.");
        }
        var queryResult = await _db.SelectAsync(SqlString, paramsAcc, cancellationToken);
        if (!queryResult.Success || queryResult.DTResults == null)
            return OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>.Fail($"Error: {queryResult.Message}");
        try
        {
            var resultList = new List<TASKS_PENDING_TO_ALLOCATE>();
            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                string _Status_ID = string.Empty;
                switch (Role)
                {
                    case DeliverableRolesEstructure.Responsible:
                        _Status_ID = GetString(row, "DELIVERABLE_STATUS_ID");
                        break;
                    case DeliverableRolesEstructure.Accountable:
                        _Status_ID = GetString(row, "ACCOUNTABLE_STATUS_ID");
                        break;
                    default:
                        return OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>.Fail($"Error: Invalid role specified.");
                }
                var result = await Get_Deliverable_Status_Current_Enumeration(_Status_ID, Role);
                if (!result.Success)
                {
                    return OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>.Fail($"Error: {result.ErrorMessage}");
                }
                string _JT_ID = string.Empty;
                string _JT_DES_ID = string.Empty;
                if (Role == DeliverableRolesEstructure.Responsible)
                {
                    _JT_DES_ID = GetString(row, "JOB_DESCRIP_RESP");
                    _JT_ID= GetString(row, "RESPONSIBLE_JOB_ID");
                }
                else
                {
                    _JT_DES_ID = GetString(row, "JOB_DESCRIP_ACC");
                    _JT_ID = GetString(row, "ACCOUNTABLE_JOB_ID");
                }
           
                resultList.Add(new TASKS_PENDING_TO_ALLOCATE
                {
                    OPP_ID = GetString(row, "OPPORTUNITY_ID"),
                    OPP_LINE_ID = GetString(row, "OPP_LINE_ID"),
                    STATUS_ID = GetString(row, "STATUS_ID"),
                    ACTION_ID = GetString(row, "SGATE_ID"),
                    DELIVERABLE_ID = GetInt(row, "DELIVERABLE_ID"),
                    STATUS_NAME = GetString(row, "STATUS_DESCRIPTION"),
                    ACTION_NAME = GetString(row, "GATE_TEXT_EXPLANATION"),
                    OPP_LINE_PRIORITY = PriorityExtensions.FromValue(GetInt(row, "PRIORITY")),
                    OPP_NAME = GetString(row, "OPPORTUNITY_NAME"),
                    OPP_LINE_NAME = GetString(row, "OPPORTUNITY_LNE_NAME"),
                    SALES_ORGANIZATION = GetString(row, "SALES_ORGANIZATION"),
                    DELIVERABLE_DESCRIPTION = GetString(row, "DELIVERABLE_NAME"),
                    CurrentStatus = result.Data,
                    JOB_TITLE_ID = _JT_ID,
                    JOB_TITLE_DESCRIPTION = _JT_DES_ID,
                    BUSINESS_UNIT = GetString(row, "BUSINESS_UNIT"),
                    PRODUCT_CATEGORY = GetString(row, "PRODUCT_CATEGORY"),
                    OWNER = GetString(row, "OWNER_SF"),
                    MATNR = GetString(row, "MATNR"),
                    DESCRIPTION = GetString(row, "DESCRIPTION"),
                });
            }
            
            return OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>.Ok(DeepCopyList(resultList));
        }

        catch (Exception ex)
        {
            return OperationResult<List<TASKS_PENDING_TO_ALLOCATE>>.Fail($"Error: {ex.Message}");
        }

    }
    public async Task<OperationResult<List<MY_TASKS>>> Get_MyTasks_Pending(string UserId, DeliverableRolesEstructure Role)
    {
        UserId= UserId.Trim();
        var paramsAcc = new[] { new SqlParameter("@ModuleId", _MODULE_ID), 
                                new SqlParameter("@UserId", UserId) };
        CancellationToken cancellationToken = default;
        string SqlString= string.Empty;
        switch(Role)
        {
            case DeliverableRolesEstructure.Responsible:
                SqlString = SQL_Get_Responsible_Pending_Approval_MyTasks(_MODULE_ID_ENUM);
                break;
            case DeliverableRolesEstructure.Accountable:
                if (string.IsNullOrWhiteSpace(UserId))
                {
                    return OperationResult<List<MY_TASKS>>.Fail($"Error User not provided");
                }
                else
                {
                    SqlString = SQL_Get_Accountant_Pending_Approval_MyTasks(_MODULE_ID_ENUM); // here only pending to approve deliverables
                }
               
                break;
            case DeliverableRolesEstructure.Collaborator:
                SqlString = SQL_Get_CollaboratorR_Pending_Approval_MyTasks(_MODULE_ID_ENUM);
                break;
            default:
                return OperationResult<List<MY_TASKS>>.Fail($"Error: Invalid role specified.");
        }
    
         var queryResult = await _db.SelectAsync(SqlString, paramsAcc, cancellationToken);
        if (!queryResult.Success || queryResult.DTResults == null)
            return OperationResult<List<MY_TASKS>>.Fail($"Error: {queryResult.Message}");

        try
        {
            var resultList = new List<MY_TASKS>();
            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                string _Status_ID = string.Empty;
                switch (Role)
                {
                    case DeliverableRolesEstructure.Responsible:
                        _Status_ID=GetString(row, "DELIVERABLE_STATUS_ID");
                        break;
                    case DeliverableRolesEstructure.Collaborator:
                        _Status_ID = GetString(row, "DELIVERABLE_STATUS_ID");
                        Role = DeliverableRolesEstructure.Responsible; // Collaborator is treated as responsible for status enumeration
                        break;
                    case DeliverableRolesEstructure.Accountable:
                        _Status_ID = GetString(row, "ACCOUNTABLE_STATUS_ID");
                    break;
                    default:
                        return OperationResult<List<MY_TASKS>>.Fail($"Error: Invalid role specified.");
                }
                var result = await Get_Deliverable_Status_Current_Enumeration(_Status_ID, Role);
                if (!result.Success)
                {
                    return OperationResult<List<MY_TASKS>>.Fail($"Error: {result.ErrorMessage}");
                }

                resultList.Add(new MY_TASKS
                {
                    OPP_ID = GetString(row, "OPPORTUNITY_ID"),
                    OPP_LINE_ID = GetString(row, "OPP_LINE_ID"),
                    STATUS_ID = GetString(row, "STATUS_ID"),
                    ACTION_ID = GetString(row, "SGATE_ID"),
                    DELIVERABLE_ID= GetInt(row, "DELIVERABLE_ID"),
                    STATUS_NAME = GetString(row, "STATUS_DESCRIPTION"),
                    ACTION_NAME = GetString(row, "GATE_TEXT_EXPLANATION"),
                    OPP_LINE_PRIORITY = PriorityExtensions.FromValue(GetInt(row, "PRIORITY")),
                    OPP_NAME = GetString(row, "OPPORTUNITY_NAME"),
                    OPP_LINE_NAME = GetString(row, "OPPORTUNITY_LNE_NAME"),
                    SALES_ORGANIZATION = GetString(row, "SALES_ORGANIZATION"),
                    DELIVERABLE_DESCRIPTION = GetString(row, "DELIVERABLE_NAME"),
                    CurrentStatus = result.Data,
                    TASK_COMMENT= GetString(row, "COMMENT"),
                    MATNR = GetString(row, "MATNR"),
                    DESCRIPTION  =GetString(row, "DESCRIPTION")
                });
            }
        
            return OperationResult<List<MY_TASKS>>.Ok(DeepCopyList(resultList));
        }
        catch (Exception ex)
        {
            return OperationResult<List<MY_TASKS>>.Fail($"Error: {ex.Message}");
        }
    }
    public async Task<OperationResult<List<DELIVERABLES_COMMENTS>>> Get_Comments_Per_Deliverable(string Opp_Line_ID,
                                                                                            string GateId,
                                                                                            string StatusId,
                                                                                            string DelivId)
    {
        CancellationToken cancellationToken = default;
        DELIVERABLES_COMMENTS DevComments = new DELIVERABLES_COMMENTS();
        List<DELIVERABLES_COMMENTS> CurList = new List<DELIVERABLES_COMMENTS>();
        var paramsFile = new[] { new SqlParameter("@oppLineId", Opp_Line_ID),
                                 new SqlParameter("@GateId", GateId),
                                 new SqlParameter("@StatusId", StatusId),
                                 new SqlParameter("@DelivID", DelivId)};
        var queryResult = await _db.SelectAsync(SQL_Projects_Deliverable_Comments_Per_Deliverable(), paramsFile, cancellationToken);
        if (!queryResult.Success || queryResult.DTResults == null)
            return OperationResult<List<DELIVERABLES_COMMENTS>>.Fail($"Error: {queryResult.Message}");

        try
        {
            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                DevComments = new DELIVERABLES_COMMENTS()
                {
                    OppLineId = Opp_Line_ID,
                    Gate_Id = GateId,
                    StatusiD  = StatusId,
                    DeliverableID  = Convert.ToInt32(DelivId),
                    Id= Guid.Parse(GetString(row, "COMMENT_ID")),
                    COMMENT_TEXT = GetString(row, "COMMENT_TEXT"),
                    USER = GetString(row, "COMMENT_BY"),
                    COMMENT_DATE = GetDateTime(row, "COMMENT_DATE")
                };
                CurList.Add(DevComments);
            }
            return OperationResult<List<DELIVERABLES_COMMENTS>>.Ok(DeepCopyList(CurList));

        }

        catch (Exception ex)
        {
            return OperationResult<List<DELIVERABLES_COMMENTS>>.Fail($"Error: {ex.Message}");
            throw;
        }


    }
    /// <summary>
    /// Marks a project as abandoned in TRA_PROJECTS. Only users whose job title is authorized
    /// under keyprocess @ABANDON in MAS_JOB_TITLES_RESTRICTIONS may execute this operation.
    /// </summary>
    /// <param name="Opp_LINE_ID">Opportunity line ID of the project to abandon.</param>
    /// <param name="UserWhoRequest">samaccountname of the user requesting the operation. Pass "System" to bypass the authorization check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Ok(true) if the project was successfully abandoned; Fail with error message otherwise.</returns>
    public async Task<OperationResult<bool>> AbandonProject(string Opp_LINE_ID, string UserWhoRequest, CancellationToken cancellationToken = default)
    {
        if (UserWhoRequest != "System")
        {
            var authResult = await Get_KeyProcess_Job_title_Restriction("@ABANDON", UserWhoRequest, cancellationToken);
            if (!authResult.Success)
                return OperationResult<bool>.Fail(authResult.ErrorMessage);
        }

        if (string.IsNullOrWhiteSpace(Opp_LINE_ID))
            return OperationResult<bool>.Fail("Project ID is required.");

        const string sql = @"UPDATE dbo.TRA_PROJECTS SET IsAbandoned = 1 WHERE OPPORTUNITY_LINE_ID = @OppLineId";
        var parameters = new[] { new SqlParameter("@OppLineId", Opp_LINE_ID.Trim()) };

        var result = await _db.NonQueryAsync(sql, parameters, ct: cancellationToken);

        if (!result.Success)
            return OperationResult<bool>.Fail(result.Message);

        if (result.RecordsAffected == 0)
            return OperationResult<bool>.Fail($"Project '{Opp_LINE_ID}' not found or already abandoned.");

        return OperationResult<bool>.Ok(true);
    }
    /// <summary>
    /// Gets model with all project from current ModuleId Running
    /// </summary>
    /// <param name="is_Abandoned">True Display project abandoned , false alive projects</param>
    /// <returns>Model with projects fits requirement given parameters</returns>
    public async Task<OperationResult<List<PROJECTS_HEADER>>> Get_Projects_Header_Details(bool is_Abandoned=false)
        // Is abandoned means project is dead in Database
    {
        CancellationToken cancellationToken = default;
        // This is default page of the program when an user enteres here we need to check if any project is initial in order to generate 
        // all metadata related
        if (!_IsUpdateInitialGate)
        {
            string _InitialGate;
             switch (_MODULE_ID_ENUM)
            {
                case Module_ID.Q_GATES:
                    _InitialGate="PCA";
                    break;
                case Module_ID.Q_GATES_PR:
                    _InitialGate = "DE_VAL";
                    break;
                 default:
                    return OperationResult<List<PROJECTS_HEADER>>.Fail($"Module does not exists");
            
            }
            var result = await Generate_Default_Gate_FromInitial(_InitialGate);
            if (!result.Success)
               { return OperationResult<List<PROJECTS_HEADER>>.Fail($"Error : {result.Message}"); }
        }
        //OperationResult<List<PROJECTS_HEADER>> resultado = new OperationResult<List<PROJECTS_HEADER>>();
        _IsUpdateInitialGate = true;
        List<PROJECTS_HEADER> currentprojectList = new List<PROJECTS_HEADER>();
        try
        {
            var queryResult = await _db.SelectAsync(SQL_TRA_PROJECTS(_MODULE_ID_ENUM, is_Abandoned), null, cancellationToken);
            if (!queryResult.Success || queryResult.DTResults == null)
            { return OperationResult<List<PROJECTS_HEADER>>.Fail($"Error : {queryResult.Message}");};
            // Here we need to feed objects
            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                // Price logical now works with Target Price on opp_line this data will be mandatory.
                double TargetPrice = GetDouble(row, "PRICE_1Y");
                if (TargetPrice == 0)
                {
                    TargetPrice = 1;// Target price will be mandatory on salesforce but now it is notg and can arrive 0 Value

                }
                PROJECTS_HEADER project = new PROJECTS_HEADER
                {
                    OPP_LINE_PRIORITY=PriorityExtensions.FromValue(GetInt(row,"Priority")),
                    OPP_ID = GetString(row, "OPPORTUNITY_ID"),
                    OPP_LINE_ID = GetString(row, "OPPORTUNITY_LINE_ID"),
                    OPP_NAME = GetString(row, "OPPORTUNITY_NAME"),
                    OPP_LINE_NAME = GetString(row, "OPPORTUNITY_LNE_NAME"),
                    SALES_ORGANIZATION = GetString(row, "SALES_ORGANIZATION"),
                    BUSINESS_UNIT = GetString(row, "BUSINESS_UNIT"),
                    PRODUCT_CATEGORY = GetString(row, "PRODUCT_CATEGORY"),
                    OWNER = GetString(row, "OWNER_SF"),
                    PROJECT_SALES_FORCE_LINK = GetString(row, "SF_LINK"),
                    RELEASED_DATE = GetDateOnly(row, "RELEASED_DATE"),
                    AGEING_DAYS = DateOnly.FromDateTime(DateTime.Today).DayNumber - GetDateOnly(row, "RELEASED_DATE").DayNumber,
                    CUST_NAME = GetString(row, "CUST_NAME"),
                    CUST_SAP_CODE = GetString(row, "SAP_CUSTOMER"),
                    CUST_PARENT = GetString(row, "PARENT_NAME"),
                    SOP = GetDateOnly(row, "SOP"),
                    MATNR = GetString(row,"MATNR"),
                    MATNR_DESCRIPTION = GetString(row,"DESCRIPTION"),
                    PLANT_MANUFACTURING= GetString(row, "MANUFACTURE_CENTER"),
                    PLANT_SAMPLES = GetString(row, "SAMPLES_CENTER"),
                    PLANT_DESIGN= GetString(row, "DESIGN_CENTER"),
                    CURRENT_GATE_ID = GetString(row, "CURRENT_QG_STATUS"),
                    TOTAL_DELIVERABLES = GetInt(row, "#_DELIVERABLES"),
                    TOTAL_DELIVERABLES_PENDING_OWNER = GetInt(row, "PENDING_RESPONSIBLE"),
                    TOTAL_DELIVERABLES_PENDING_ACCOUNTANT = GetInt(row, "PENDING_ACCOUNTANT"),
                    PARTS_1Y = GetInt(row, "PIECES_1Y"),
                    VALUE_1Y_EUR = Convert.ToInt32((GetInt(row, "PIECES_1Y") * TargetPrice)),
                    PARTS_2Y = GetInt(row, "PIECES_2Y"),
                    VALUE_2Y_EUR = Convert.ToInt32((GetInt(row, "PIECES_2Y") * TargetPrice)),
                    PARTS_3Y = GetInt(row, "PIECES_3Y"),
                    VALUE_3Y_EUR = Convert.ToInt32((GetInt(row, "PIECES_3Y") * TargetPrice)),
                    PARTS_4Y = GetInt(row, "PIECES_4Y"),
                    VALUE_4Y_EUR = Convert.ToInt32((GetInt(row, "PIECES_4Y") * TargetPrice)),
                    VALUE_TOTAL_ALL_EUR = Convert.ToInt32((GetInt(row, "PIECES_1Y") * TargetPrice)) + Convert.ToInt32((GetInt(row, "PIECES_2Y") * TargetPrice)) + Convert.ToInt32((GetInt(row, "PIECES_3Y") * TargetPrice)) + Convert.ToInt32((GetInt(row, "PIECES_4Y") * TargetPrice))
                };
                // From here we have to recover Gate Status Availables for each project and add it currentprojectList
                const string sqlNextGate = $@"SELECT T1.STATUS_ID,STATUS_DESCRIPTION,STATUS_SEQUENCE,T2.STATUS_ID,ISNULL(CURRENT_STATUS,
                                                    'NO_GEN')AS CURRENT_STATUS ,T2.GENERATION_DATE,T2.GENERATION_USER,T2.TIMES_REOPENED, 
                                                       ISNULL(T3.GATE_STATUS_DESC,'No Generated') AS CURSTATUS_DESC,[CLOSING_DATE],[CLOSING_USER],
                                                       T3.IS_FINAL_STATE,T3.IS_PENDING_REVIEW,T3.IS_INITIAL_STATE,T3.IS_IN_PROGRESS,
                                                       SUM (CASE WHEN T3.GATE_STATUS_DESC IS NULL THEN 0 ELSE 1 END )AS #_DELIVERABLES,
                                                       ((SUM (CASE WHEN T3.GATE_STATUS_DESC IS NULL THEN 0 ELSE 1 END )) - 
                                                         SUM(CASE T5.IS_FINAL_STATE WHEN 1 THEN 1 ELSE 0 END))PENDING_RESPONSIBLE,
                                                       ((SUM (CASE WHEN T3.GATE_STATUS_DESC IS NULL THEN 0 ELSE 1 END ))  - 
                                                        SUM(CASE T6.IS_FINAL_STATE WHEN 1 THEN 1 ELSE 0 END))PENDING_ACCOUNTANT
                                             FROM [SRM].[dbo].[MAS_STATUS] T1
                                             LEFT JOIN  [SRM].[dbo].[TRA_PROJECTS_STATUS] T2 ON  T2.MODULE_ID=T1.STATUS_MODULE AND T1.STATUS_ID=T2.STATUS_ID AND T2.OPP_LINE_ID=@OppLineId
                                             LEFT JOIN [SRM].[dbo].MAS_GATE_STATUS T3 ON T3.MODULE_ID= 'Q_GATES'  AND T3.KEY_PROCESS='GATE_ST' AND T3.GATE_STATUS_ID=T2.CURRENT_STATUS
                                             LEFT JOIN dbo.TRA_PROJECTS_DELIVERABLES T4 ON T4.OPP_LINE_ID=@OppLineId AND T4.STATUS_ID=T1.STATUS_ID
                                             LEFT JOIN dbo.MAS_GATE_STATUS T5 ON T5.GATE_STATUS_ID=T4.DELIVERABLE_STATUS_ID AND T5.MODULE_ID='Q_GATES' AND T5.KEY_PROCESS='DEL_RESP'
                                             LEFT JOIN dbo.MAS_GATE_STATUS T6 ON T6.GATE_STATUS_ID=T4.ACCOUNTABLE_STATUS_ID AND T6.MODULE_ID='Q_GATES' AND T6.KEY_PROCESS='DEL_ACC'   
                                             WHERE T1.STATUS_MODULE=@ModuleId AND T1.IsDeleted=0
                                             GROUP BY T1.STATUS_ID,STATUS_DESCRIPTION,STATUS_SEQUENCE,T2.STATUS_ID,ISNULL(CURRENT_STATUS,'NO_GEN')
                                                   ,T2.GENERATION_DATE,T2.GENERATION_USER,T2.TIMES_REOPENED, 
                                                   ISNULL(T3.GATE_STATUS_DESC,'No Generated') ,[CLOSING_DATE],[CLOSING_USER],
                                                   T3.IS_FINAL_STATE,T3.IS_PENDING_REVIEW,T3.IS_INITIAL_STATE,T3.IS_IN_PROGRESS
                                             ORDER BY T1.STATUS_SEQUENCE";

      
                var parametersNextGate = new[]
                      { new SqlParameter("@ModuleId", _MODULE_ID),
                        new SqlParameter("@OppLineId", GetString(row, "OPPORTUNITY_LINE_ID"))};
                var queryResultSt = await _db.SelectAsync(sqlNextGate, parametersNextGate, cancellationToken);
                if (!queryResultSt.Success || queryResultSt.DTResults == null)
                { return OperationResult<List<PROJECTS_HEADER>>.Fail($"Error inesperado: {queryResultSt.Message}"); }
                PROJECT_STATUS CurStatus;
              
                    foreach (DataRow rowSt in queryResultSt.DTResults.Rows)
                    {
                        CurStatus = new PROJECT_STATUS
                        {
                            GATE_STATUS_ID = GetString(rowSt,"STATUS_ID"),
                            GATE_STATUS_DESCRIPTION = GetString(rowSt,"STATUS_DESCRIPTION"),
                            GATE_TIME_GENERATION = GetDateTime(rowSt, "GENERATION_DATE"),
                            GENERATION_USER_ID = GetString(rowSt,"GENERATION_USER"),
                            CURRENT_STATUS_ID = GetString(rowSt,"CURRENT_STATUS"),
                            CURRENT_STATUS_DESCRIPTION_ID = GetString(rowSt, "CURSTATUS_DESC"),
                            GATE_TIME_CLOSED = GetDateTime(rowSt , "CLOSING_DATE"),
                            CLOSING_USER_ID = GetString(rowSt, "CLOSING_USER"),
                            TIMES_REOPENED = GetInt(rowSt ,"TIMES_REOPENED"),
                            GATE_GENERATED = rowSt["GENERATION_DATE"] != DBNull.Value && rowSt["GENERATION_DATE"] != null,
                            GATE_CLOSED= rowSt["CLOSING_DATE"] != DBNull.Value && rowSt["CLOSING_DATE"] != null,
                            IS_CURRENT_STATUS_FINAL = GetBoolean(rowSt, "IS_FINAL_STATE"),
                            IS_CURRENT_STATUS_INITIAL = GetBoolean(rowSt, "IS_INITIAL_STATE"),
                            IS_CURRENT_STATUS_IN_PROGRESS = GetBoolean(rowSt, "IS_IN_PROGRESS"),
                            TOTAL_DELIVERABLES = GetInt(rowSt, "#_DELIVERABLES"),
                            TOTAL_DELIVERABLES_PENDING_ACCOUNTANT = GetInt(rowSt, "PENDING_ACCOUNTANT"),
                            TOTAL_DELIVERABLES_PENDING_OWNER = GetInt(rowSt, "PENDING_RESPONSIBLE")
                        };
                       project.List_Project_Status.Add( CurStatus );
                    }
                currentprojectList.Add(project);
              
                }
            return OperationResult<List<PROJECTS_HEADER>>.Ok(DeepCopyList(currentprojectList));
        }
        catch (Exception ex)
        {
            return OperationResult<List<PROJECTS_HEADER>>.Fail($"Error inesperado: {ex.Message}");
            throw;
        }

       
        
    }
   
       private static string SQL_Projects_Gates() => @"
        SELECT
            SGATE_ID,
            GATE_SEQUENCE,
            GATE_TYPE,
            GATE_TEXT_EXPLANATION,
            GATE_STATUS_ID,
            RESPONSIBLE_USER_ID,
            [PLANNED_START_DATE],
            [PLANNED_END_DATE],
            [ACTUAL_START_DATE],
            [ACTUAL_END_DATE]
        FROM  [dbo].[TRA_PROJECTS_GATES]
        WHERE OPP_LINE_ID = @OppLineId AND STATUS_ID = @GateId
        ORDER BY STATUS_ID,ISNULL(GATE_SEQUENCE, 0)";

    private static string SQL_Projects_Deliverables() => @"
      SELECT    T1.[DELIVERABLE_ID]
               ,[DELIVERABLE_STATUS_ID]
               ,[ACCOUNTABLE_STATUS_ID]
               ,T4.GATE_STATUS_DESC DEL_STATUS_DESC
               ,T5.GATE_STATUS_DESC ACC_STATUS_DESC
               ,T4.IS_FINAL_STATE RESP_STATUS_iSFINAL 
               ,T5.IS_FINAL_STATE ACC_STATUS_iSFINAL
               ,T1.[DELIVERABLE_CREATION_TYPE]
               ,T1.[DELIVERABLE_NAME]
               ,T1.[DELIVERABLE_ACEPTANCE_CRITERIA]
               ,[PLANNED_START_DATE]
               ,[PLANNED_END_DATE]
               ,[ACTUAL_START_DATE]
               ,[ACTUAL_END_DATE]
               ,[USER_START_DATE]
               ,[USER_FINISH_DATE]
               ,[RESPONSIBLE_JOB_ID]
               ,[ACCOUNTABLE_JOB_ID]
               ,T2.JOB_TITLE_DESCRIPTION AS RESP_DESCR
               ,T3.JOB_TITLE_DESCRIPTION AS ACC_DESCR
               ,[RESPONSIBLE_USER_ID]
               ,[ACCOUNTABLE_USER_ID]
               ,T6.SAMPLE_LINK
               ,T6.INSTRUCTION_LINK
               ,T1.USER_TEXT
               ,T1.PATH_TO_SAVE
     FROM  [dbo].[TRA_PROJECTS_DELIVERABLES] T1
     LEFT JOIN dbo.MAS_JOB_TITLES T2 ON T2.JOB_TITLE_ID=T1.RESPONSIBLE_JOB_ID
     LEFT JOIN dbo.MAS_JOB_TITLES T3 ON T3.JOB_TITLE_ID=T1.ACCOUNTABLE_JOB_ID
     LEFT JOIN dbo.MAS_GATE_STATUS T4 ON T4.GATE_STATUS_ID=T1.DELIVERABLE_STATUS_ID AND T4.KEY_PROCESS='DEL_RESP' AND T4.MODULE_ID=@ModuleId 
     LEFT JOIN dbo.MAS_GATE_STATUS T5 ON T5.GATE_STATUS_ID=T1.ACCOUNTABLE_STATUS_ID AND T5.KEY_PROCESS='DEL_ACC' AND T5.MODULE_ID=@ModuleId 
     LEFT JOIN dbo.MAS_DELIVERABLES T6 ON T6.MODULE_ID='Q_GATES' AND T6.SEQUENCE=T1.DELIVERABLE_ID AND T6.SGATE_ID=T1.SGATE_ID AND T6.STATUS_ID=T1.STATUS_ID
     WHERE T1.OPP_LINE_ID = @OppLineId AND T1.STATUS_ID = @GateId AND T1.SGATE_ID = @ActionId
     ORDER BY DELIVERABLE_ID";


    private string SQL_TRA_PROJECTS_DETAIL(Module_ID CurrentModule)
    {

        switch (CurrentModule)
        {
            case Module_ID.Q_GATES:
                return $@"SELECT OPPORTUNITY_ID,OPPORTUNITY_LINE_ID,OPPORTUNITY_NAME,OPPORTUNITY_LNE_NAME,MATNR,DESCRIPTION,SAP_CUSTOMER,
                                 CUST_NAME,SALES_ORGANIZATION,PRODUCT_CATEGORY,BUSINESS_UNIT,CURRENT_QG_STATUS,RELEASED_DATE,
                                 PIECES_1Y,PIECES_2Y,PIECES_3Y,PIECES_4Y,PRICE_1Y,PRICE_2Y,PRICE_3Y,PRICE_4Y,PRICE_CUR,RATE_VS_EUR,SOP,OWNER_SF,
                                 SAMPLES_CENTER,DESIGN_CENTER,MANUFACTURE_CENTER,PDCC_LINK,SF_LINK
                          FROM dbo.TRA_PROJECTS T1
                          WHERE Is_Q_GATES=1 AND [IsGeneratedInitial]=1 AND OPPORTUNITY_LINE_ID= @OppLineId";
            case Module_ID.Q_GATES_PR:
                   return    $@"SELECT OPPORTUNITY_ID,OPPORTUNITY_LINE_ID,OPPORTUNITY_NAME,OPPORTUNITY_LNE_NAME,MATNR,DESCRIPTION,SAP_CUSTOMER,
                                 CUST_NAME,SALES_ORGANIZATION,PRODUCT_CATEGORY,BUSINESS_UNIT,CURRENT_QG_STATUS,RELEASED_DATE,
                                 PIECES_1Y,PIECES_2Y,PIECES_3Y,PIECES_4Y,PRICE_1Y,PRICE_2Y,PRICE_3Y,PRICE_4Y,PRICE_CUR,RATE_VS_EUR,SOP,OWNER_SF,
                                 SAMPLES_CENTER,DESIGN_CENTER,MANUFACTURE_CENTER,PDCC_LINK,SF_LINK
                          FROM dbo.TRA_PROJECTS T1
                          WHERE Is_Q_GATES_PR=1 AND [IsGeneratedInitial_PR]=1 AND OPPORTUNITY_LINE_ID= @OppLineId";

            default:
                return string.Empty;
        }
    }
    private string SQL_TRA_PROJECTS(Module_ID CurrentModule, bool isAbandoned)
    {
        string WhereClause = string.Empty;
                switch (CurrentModule)
        {
           
            case Module_ID.Q_GATES:
                if (isAbandoned)
                {
                    WhereClause = $@" WHERE [IsGeneratedInitial]=1 AND T1.IsLost_SF=0 AND [IsAbandoned]=1 AND Is_Q_GATES=1";
                    break;
                }
                WhereClause = $@" WHERE[IsGeneratedInitial]=1 AND T1.IsLost_SF=0 AND [IsAbandoned]=0 AND Is_Q_GATES=1";
                break;
            case Module_ID.Q_GATES_PR:
                if (isAbandoned)
                {
                    WhereClause = $@" WHERE [IsGeneratedInitial_PR]=1 AND T1.IsLost_SF=0 AND [IsAbandoned]=1 AND Is_Q_GATES_PR=1";
                    break;
                }
                WhereClause = $@" WHERE [IsGeneratedInitial_PR]=1 AND T1.IsLost_SF=0 AND [IsAbandoned]=0 AND Is_Q_GATES_PR=1";
                break;
            default:
                return string.Empty;
        }
        string MainSql = $@"SELECT OPPORTUNITY_ID,
                         OPPORTUNITY_LINE_ID,
                         OPPORTUNITY_NAME,
                         OPPORTUNITY_LNE_NAME,
                         MATNR,
                         DESCRIPTION,
                         SAP_CUSTOMER,
                         CUST_NAME,
                         SALES_ORGANIZATION,
                         PRODUCT_CATEGORY,
                         BUSINESS_UNIT,
                         CURRENT_QG_STATUS,
                         RELEASED_DATE,
                         SAMPLES_CENTER,
                         DESIGN_CENTER,
                         MANUFACTURE_CENTER,
                         PIECES_1Y,
                         PIECES_2Y,
                         PIECES_3Y,
                         PIECES_4Y,
                         PIECES_5Y,
                         PRICE_1Y,PRICE_2Y,PRICE_3Y,PRICE_4Y,PRICE_CUR,RATE_VS_EUR,SOP,OWNER_SF,
                         PARENT_NAME,SF_LINK,
                         Priority,
                         MIN(PLANNED_START_DATE)MIN_PLAN,
                         MAX(PLANNED_END_DATE)MAX_PLAN,
                         MIN(ACTUAL_START_DATE)MIN_ACTUAL,
                         MAX(ACTUAL_END_DATE)MAX_ACTUAL,
                         MIN(USER_START_DATE) MIN_USER,
                         MAX(USER_FINISH_DATE)MAX_USER,
                         COUNT(*) AS #_DELIVERABLES,
                         (COUNT(*) - SUM(CASE T3.IS_FINAL_STATE WHEN 1 THEN 1 ELSE 0 END))PENDING_RESPONSIBLE,
                         (COUNT(*)  - SUM(CASE T4.IS_FINAL_STATE WHEN 1 THEN 1 ELSE 0 END))PENDING_ACCOUNTANT
                 FROM dbo.TRA_PROJECTS T1
                 LEFT JOIN dbo.TRA_PROJECTS_DELIVERABLES T2 ON T2.OPP_LINE_ID=OPPORTUNITY_LINE_ID
                 LEFT JOIN dbo.MAS_GATE_STATUS T3 ON T3.GATE_STATUS_ID=T2.DELIVERABLE_STATUS_ID AND T3.MODULE_ID='{_MODULE_ID}' AND T3.KEY_PROCESS='DEL_RESP'
                 LEFT JOIN dbo.MAS_GATE_STATUS T4 ON T4.GATE_STATUS_ID=T2.ACCOUNTABLE_STATUS_ID AND T4.MODULE_ID='{_MODULE_ID}' AND T4.KEY_PROCESS='DEL_ACC'   
                 {WhereClause}
                 GROUP BY OPPORTUNITY_ID,OPPORTUNITY_LINE_ID,OPPORTUNITY_NAME,OPPORTUNITY_LNE_NAME,MATNR,DESCRIPTION,SAP_CUSTOMER,
                          CUST_NAME,SALES_ORGANIZATION,PRODUCT_CATEGORY,BUSINESS_UNIT,CURRENT_QG_STATUS,RELEASED_DATE,SAMPLES_CENTER,DESIGN_CENTER,MANUFACTURE_CENTER,
                          PIECES_1Y,PIECES_2Y,PIECES_3Y,PIECES_4Y,PIECES_5Y,PRICE_1Y,PRICE_2Y,PRICE_3Y,PRICE_4Y,PRICE_CUR,RATE_VS_EUR,SOP,OWNER_SF,PARENT_NAME,SF_LINK,Priority";

        return MainSql;

    }
    private string SQL_TRA_PROJECT_STATUS()
    {

        return $@"SELECT T1.CURRENT_STATUS,T2.STATUS_DESCRIPTION
                  FROM TRA_PROJECTS_STATUS T1
                  JOIN dbo.MAS_STATUS T2 ON T2.STATUS_MODULE=T1.MODULE_ID AND T2.STATUS_ID=T1.STATUS_ID
                  WHERE T1.OPP_LINE_ID = @OppLineId AND T1.MODULE_ID = @ModuleId AND T1.STATUS_ID = @GateId";
    }
    /// <summary>
    /// Brings from DB maximum detail for an especif Project PPROJECT->STATUS->GATES->DELIVERABLES->DELIVERABLES FILES-> DELIVERABLES COMMENTS    
    /// </summary>
    /// <param name="Opp_Line_ID,">Unique Sales Forve ID of the project to display data</param>
    /// <param name="Gate_Id">Gate ID we want to display gates by default display FEAS</param>
    /// <returns>Project detail object</returns>
    public async Task<OperationResult<PROJECT_DETAIL>> Get_Project_Max_Details(string Opp_Line_ID, string Gate_Id = "PCA")
    {
        PROJECT_DETAIL project = new PROJECT_DETAIL();
        List<GATES_ACTIONS> CurListAction = new List<GATES_ACTIONS>();
        try
        {
            CancellationToken cancellationToken = default;
             string _PDCC_LINK=string.Empty;
            //0 Check TRA_PROJECT_STATUS IF ....
            var paramsSt = new[] { new SqlParameter("@OppLineId", Opp_Line_ID) ,
                                   new SqlParameter("@ModuleId", _MODULE_ID),
                                   new SqlParameter("@GateId", Gate_Id     )};
            var queryPrStatus = await _db.SelectAsync(SQL_TRA_PROJECT_STATUS(), paramsSt, cancellationToken);
            if (!queryPrStatus.Success || queryPrStatus.DTResults == null)
                return OperationResult<PROJECT_DETAIL>.Fail($"Error: {queryPrStatus.Message}");
            if (queryPrStatus.RecordsAffected != 1)
                return OperationResult<PROJECT_DETAIL>.Fail("Error: More than one project record from datatable");

            string currentStatus = queryPrStatus.DTResults.Rows[0]["CURRENT_STATUS"]?.ToString()?.Trim() ?? string.Empty;
            string CurrentStatusDescription= queryPrStatus.DTResults.Rows[0]["STATUS_DESCRIPTION"]?.ToString()?.Trim() ?? string.Empty;
            if (currentStatus == "WAIT_GPM")
                return OperationResult<PROJECT_DETAIL>.Fail("Error: GPM still is not available therefore user still can not work with Feasibility status");

            // 1 — Cabecera del proyecto
            var paramsPro = new[] { new SqlParameter("@OppLineId", Opp_Line_ID) };
            var queryResult = await _db.SelectAsync(SQL_TRA_PROJECTS_DETAIL(_MODULE_ID_ENUM), paramsPro, cancellationToken);
            if (!queryResult.Success || queryResult.DTResults == null)
                return OperationResult<PROJECT_DETAIL>.Fail($"Error: {queryResult.Message}");
            if (queryResult.RecordsAffected != 1)
                return OperationResult<PROJECT_DETAIL>.Fail("Error: More than one project record from datatable");

            foreach (DataRow row in queryResult.DTResults.Rows)
            {
                project = new PROJECT_DETAIL
                {
                    OPP_ID          = GetString(row, "OPPORTUNITY_ID"),
                    OPP_LINE_ID     = GetString(row, "OPPORTUNITY_LINE_ID"),
                    OPP_NAME        = GetString(row, "OPPORTUNITY_NAME"),
                    OPP_LINE_NAME   = GetString(row, "OPPORTUNITY_LNE_NAME"),
                    CURRENT_GATE_ID = Gate_Id,
                    CURRENT_GATE_DESCRIPTION= CurrentStatusDescription 
                };
                _PDCC_LINK = GetString(row, "PDCC_LINK");
            }
            // 2.- Retry all files related to this project in one query, grouped in memory
            var FilesOfProject = await Get_DMS_FilesPerproject(Opp_Line_ID);
            if (!FilesOfProject.Success )
            {
                return OperationResult<PROJECT_DETAIL>.Fail($"Error: {FilesOfProject.ErrorMessage}");
            }
                // 2 — Todos los comentarios del gate en una sola query, agrupados en memoria
                var paramsComments = new[]
            {
                new SqlParameter("@OppLineId", Opp_Line_ID),
                new SqlParameter("@GateId",    Gate_Id)
            };
            var commentsResult = await _db.SelectAsync(SQL_Projects_Deliverable_Comments(), paramsComments, cancellationToken);
            var commentMap = new Dictionary<(string sgateId, int delivId), List<DELIVERABLES_COMMENTS>>();
            if (commentsResult.Success && commentsResult.DTResults != null)
            {
                foreach (DataRow row in commentsResult.DTResults.Rows)
                {
                    var key = (GetString(row, "SGATE_ID").Trim(), GetInt(row, "DEL_ID"));
                    if (!commentMap.ContainsKey(key))
                        commentMap[key] = new List<DELIVERABLES_COMMENTS>();
                    commentMap[key].Add(new DELIVERABLES_COMMENTS
                    {
                        Id           = new Guid(GetString(row, "COMMENT_ID")),
                        COMMENT_TEXT = GetString(row, "COMMENT_TEXT"),
                        USER         = GetString(row, "COMMENT_BY"),
                        COMMENT_DATE = GetDateTime(row, "COMMENT_DATE"),
                    });
                }
            }

            // 3 — Actions del gate , BECAUSE IF IS feas AND STTUS WAIT_GPM WE NEED TO ISSUE ERROR
            var paramsGate = new[]
            {
                new SqlParameter("@OppLineId", Opp_Line_ID),
                new SqlParameter("@GateId",    Gate_Id)
            };
            var actionsResult = await _db.SelectAsync(SQL_Projects_Gates(), paramsGate, cancellationToken);
            if (!actionsResult.Success || actionsResult.DTResults == null)
                return OperationResult<PROJECT_DETAIL>.Fail($"Error querying actions: {actionsResult.Message}");

            foreach (DataRow rowG in actionsResult.DTResults.Rows)
            {
                if (GetString(rowG, "GATE_STATUS_ID") == "WAIT_GPM" && Gate_Id == "FEAS")
                {
                    return OperationResult<PROJECT_DETAIL>.Fail("Error: Cannot proceed with FEAS gate in WAIT_GPM status");
                }
                var curAction = new GATES_ACTIONS
                {
                    ACTION_ID = GetString(rowG, "SGATE_ID"),
                    ACTION_SEQUENCE = GetInt(rowG, "GATE_SEQUENCE"),
                    ACTION_TARGET = GetString(rowG, "GATE_TEXT_EXPLANATION"),
                    ACTION_GENERATION_TYPE = GetString(rowG, "GATE_TYPE"),

                };


                // 4 — Deliverables de cada action
                var paramsDeliv = new[]
                {
                    new SqlParameter("@OppLineId", Opp_Line_ID),
                    new SqlParameter("@GateId",    Gate_Id),
                    new SqlParameter("@ActionId",  curAction.ACTION_ID),
                    new SqlParameter("@ModuleId",  _MODULE_ID)
                };
                var delivResult = await _db.SelectAsync(SQL_Projects_Deliverables(), paramsDeliv, cancellationToken);
                if (!delivResult.Success || delivResult.DTResults == null)
                    return OperationResult<PROJECT_DETAIL>.Fail($"Error querying deliverables: {delivResult.Message}");

                var curListDeliverable = new List<GATES_DELIVERABLES>();
                foreach (DataRow rowDel in delivResult.DTResults.Rows)
                {
                    var delivId = GetInt(rowDel, "DELIVERABLE_ID");
                    // para cada deliverable tenemos que construir la lista de Ficheros asociados
                    var FilesFilteredList = FilterFilesDeliverables(
                                                            FilesOfProject.Data,
                                                            Opp_Line_ID,
                                                            Gate_Id,
                                                            curAction.ACTION_ID,
                                                            delivId);
                    // Then from filtered list we can create list of files asociated to deliverable
                    //DELIVERABLE_FILE CurFile;
                    List<DELIVERABLE_FILE> ListFiles = new List<DELIVERABLE_FILE>();
                    if (FilesFilteredList.Count > 0)
                     {
                        foreach (DELIVERABLE_FILE_FROM_DMS item in FilesFilteredList)
                        {
                            ListFiles.Add(new DELIVERABLE_FILE
                            {
                                OppLineId = Opp_Line_ID,
                                Gate_Id= Gate_Id,
                                StatusiD = curAction.ACTION_ID,
                                DeliverableID  = delivId,
                                Id_Trans=item.Id_Trans,
                                Id_File = item.Id_File,
                                FileName =item.FileName,
                                FilePath = item.FilePath,
                                FileType = item.FileType,
                                UserUpload  = item.UserUpload,
                                UploadDate = item.UploadDate,
                                METADADATA_OS_Creation_Date=item.METADADATA_Creation_Date,
                                METADATA_OS_User_Creation=item.METADATA_User_Creation,
                                METADADATA_OS_Modification_Date=item.METADADATA_Creation_Date,
                                METADATA_OS_User_Modification=item.METADATA_User_Modification,
                            });
                        }
                    }

                    //Start
                    var paramsCommentsDeliverable = new[]
         {
                    new SqlParameter("@OppLineId", Opp_Line_ID),
                    new SqlParameter("@GateId",     Gate_Id),
                    new SqlParameter("@StatusId",  curAction.ACTION_ID),
                    new SqlParameter("@DelivID",   delivId)
                };
                    var paramsCommentsAcc = new[]
    {
                    new SqlParameter("@OppLineId", Opp_Line_ID),
                    new SqlParameter("@GateId",    Gate_Id),
                    new SqlParameter("@StatusId",  curAction.ACTION_ID),
                    new SqlParameter("@DelivID",   delivId)
                };

                    // Responsible comments (KEY_PROCESS='DELIV')
                    var delivCommentsResult = await _db.SelectAsync(SQL_Projects_Deliverable_Comments_Per_Deliverable(), paramsCommentsDeliverable, cancellationToken);
                    var delivComments = new List<DELIVERABLES_COMMENTS>();
                    if (delivCommentsResult.Success && delivCommentsResult.DTResults != null)
                    {
                        foreach (DataRow cr in delivCommentsResult.DTResults.Rows)
                            delivComments.Add(new DELIVERABLES_COMMENTS
                            {
                                OppLineId = Opp_Line_ID,
                                Gate_Id = Gate_Id,
                                StatusiD = curAction.ACTION_ID,
                                DeliverableID = delivId,
                                Id = new Guid(GetString(cr, "COMMENT_ID")),
                                COMMENT_TEXT = GetString(cr, "COMMENT_TEXT"),
                                USER = GetString(cr, "COMMENT_BY"),
                                COMMENT_DATE = GetDateTime(cr, "COMMENT_DATE"),
                            });
                    }

                    // Accountant comments (KEY_PROCESS='ACC')
                    var accCommentsResult = await _db.SelectAsync(SQL_Projects_Deliverable_Comments_Accountant_Per_Deliverable(), paramsCommentsAcc, cancellationToken);
                    var accComments = new List<DELIVERABLES_COMMENTS>();
                    if (accCommentsResult.Success && accCommentsResult.DTResults != null)
                    {
                        foreach (DataRow cr in accCommentsResult.DTResults.Rows)
                            accComments.Add(new DELIVERABLES_COMMENTS
                            {
                                OppLineId = Opp_Line_ID,
                                Gate_Id = Gate_Id,
                                StatusiD = curAction.ACTION_ID,
                                DeliverableID = delivId,
                                Id = new Guid(GetString(cr, "COMMENT_ID")),
                                COMMENT_TEXT = GetString(cr, "COMMENT_TEXT"),
                                USER = GetString(cr, "COMMENT_BY"),
                                COMMENT_DATE = GetDateTime(cr, "COMMENT_DATE"),
                            });
                    }


                    // End


                    curListDeliverable.Add(new GATES_DELIVERABLES
                    {
                        OPP_LINE_ID = Opp_Line_ID,
                        STATUS_ID = Gate_Id,// FEAS
                        ACTION_ID = curAction.ACTION_ID, // FEAS_1
                        DELIVERABLE_SEQUENCE = delivId,
                        DELIVERABLE_DESCRIPTION = GetString(rowDel, "DELIVERABLE_NAME"),
                        DELIVERABLE_TYPE_GENERATION = GetString(rowDel, "DELIVERABLE_CREATION_TYPE"),
                        DELIVERABLE_ACCEPTANCE_CRITERIA = GetString(rowDel, "DELIVERABLE_ACEPTANCE_CRITERIA"),
                        DELIVERABLE_STATUS_ID = GetString(rowDel, "DELIVERABLE_STATUS_ID"),
                        PATH_TO_SAVE_FILES = GetString(rowDel, "PATH_TO_SAVE"),
                        DELIVERABLE_STATUS_DESCRIPTION = GetString(rowDel, "DEL_STATUS_DESC"),
                        IS_DELIVERABLE_RESPONSIBLE_FINISH = GetBoolean(rowDel, "RESP_STATUS_iSFINAL"),
                        IS_DELIVERABLE_ACCOUNTED_FINISH = GetBoolean(rowDel, "ACC_STATUS_iSFINAL"),
                        ACCOUNTED_STATUS_ID = GetString(rowDel, "ACCOUNTABLE_STATUS_ID"),
                        ACCOUNTED_STATUS_DESCRIPTION = GetString(rowDel, "ACC_STATUS_DESC"),
                        DELIVERABLE_TYPE = GetString(rowDel, "DELIVERABLE_CREATION_TYPE"),
                        PLANNED_START_DATE = GetDateOnly(rowDel, "PLANNED_START_DATE"),
                        PLANNED_END_DATE = GetDateOnly(rowDel, "PLANNED_END_DATE"),
                        ACTUAL_START_DATE = GetDateOnly(rowDel, "ACTUAL_START_DATE"),
                        ACTUAL_END_DATE = GetDateOnly(rowDel, "ACTUAL_END_DATE"),
                        USER_START_DATE = GetDateOnly(rowDel, "USER_START_DATE"),
                        USER_END_DATE = GetDateOnly(rowDel, "USER_FINISH_DATE"),
                        ACCOUNTABLE_JOB_ID = GetString(rowDel, "ACCOUNTABLE_JOB_ID"),
                        ACCOUNTABLE_JOB_NAME = GetString(rowDel, "ACC_DESCR"),
                        RESPONSIBLE_JOB_ID = GetString(rowDel, "RESPONSIBLE_JOB_ID"),
                        RESPONSIBLE_JOB_NAME = GetString(rowDel, "RESP_DESCR"),
                        RESPONSIBLE_USER_ID = GetString(rowDel, "RESPONSIBLE_USER_ID"),
                        RESPONSIBLE_USER_NAME = String.Empty,  // We need to implement this
                        ACCOUNTABLE_USER_ID = GetString(rowDel, "ACCOUNTABLE_USER_ID"),
                        ACCOUNTABLE_USER_NAME = String.Empty,  // We need to implement this
                        LINK_TO_TEMPLATE = GetString(rowDel, "SAMPLE_LINK"),
                        LINK_TO_INSTRUCTION_TO_FOLLOW = GetString(rowDel, "INSTRUCTION_LINK"),
                        LINK_TO_PDCC = _PDCC_LINK,
                        DELIVERABLE_USER_TEXT = GetString(rowDel, "USER_TEXT"),
                        DeliverableComments = delivComments,
                        AccountantComments= accComments,
                        DeliverableFiles = ListFiles
                    });
                }
                curAction.List_Deliverables = curListDeliverable;
                CurListAction.Add(curAction);
            }

            project.List_Actions = CurListAction;
            return OperationResult<PROJECT_DETAIL>.Ok(project);
        }
        catch (Exception ex)
        {
            return OperationResult<PROJECT_DETAIL>.Fail($"Error: {ex.Message}");
        }
    }
    /// <summary>
    /// Funtion recovers all files from a given project here we filter by specific deliverable file within a given project
    /// </summary>
    /// <returns>Filtered list for adding by a given deliverable</returns>
    internal List<DELIVERABLE_FILE_FROM_DMS> FilterFilesDeliverables(
                                                            List<DELIVERABLE_FILE_FROM_DMS> lista,
                                                            string? oppLineId = null,
                                                            string? gateId = null,
                                                            string? statusId = null,
                                                            int? deliverableId = null)
    {
        var query = lista.AsEnumerable();

        if (!string.IsNullOrEmpty(oppLineId))
            query = query.Where(x => x.OppLineId.ToString().Trim() == oppLineId.ToString().Trim());

        if (!string.IsNullOrEmpty(gateId))
            query = query.Where(x => x.Gate_Id.ToString().Trim() == gateId.ToString().Trim());

        if (!string.IsNullOrEmpty(statusId))
            query = query.Where(x => x.StatusiD.ToString().Trim() == statusId.ToString().Trim());

        if (deliverableId.HasValue)
            query = query.Where(x => x.DeliverableID == deliverableId.Value);

        return query.ToList();
    }


    private static string SQL_Projects_Deliverable_Comments() => @"
         SELECT C.SGATE_ID,
               C.DEL_ID,
               C.COMMENT_ID,
               C.COMMENT_TEXT,
               C.COMMENT_BY,
               C.COMMENT_DATE
        FROM  dbo.TRA_PROJECTS_DELIVERABLE_COMMENTS C
        WHERE C.OPP_LINE_ID =@OppLineId  AND C.STATUS_ID = @GateId AND KEY_PROCESS='DELIV'
        ORDER BY C.SGATE_ID, C.DEL_ID, C.COMMENT_DATE ASC";

    private static string SQL_Projects_Deliverable_Comments_Per_Deliverable() => @"
         SELECT C.OPP_LINE_ID,
                C.STATUS_ID,
               C.SGATE_ID,
               C.DEL_ID,
               C.COMMENT_ID,
               C.COMMENT_TEXT,
               C.COMMENT_BY,
               C.COMMENT_DATE
        FROM  dbo.TRA_PROJECTS_DELIVERABLE_COMMENTS C
        WHERE C.OPP_LINE_ID =@OppLineId  AND C.STATUS_ID = @GateId AND C.SGATE_ID= @StatusId AND C.DEL_ID=@DelivID AND KEY_PROCESS='DELIV'
        ORDER BY C.SGATE_ID, C.DEL_ID, C.COMMENT_DATE ASC";

       
                 

    private static string SQL_Projects_Deliverable_Comments_Accountant_Per_Deliverable() => @"
          SELECT C.OPP_LINE_ID,
                C.STATUS_ID,
               C.SGATE_ID,
               C.DEL_ID,
               C.COMMENT_ID,
               C.COMMENT_TEXT,
               C.COMMENT_BY,
               C.COMMENT_DATE
        FROM  dbo.TRA_PROJECTS_DELIVERABLE_COMMENTS C
        WHERE C.OPP_LINE_ID =@OppLineId  AND C.STATUS_ID = @GateId AND C.SGATE_ID= @StatusId AND C.DEL_ID=@DelivID AND KEY_PROCESS='ACC'
        ORDER BY C.SGATE_ID, C.DEL_ID, C.COMMENT_DATE ASC";

   

}
