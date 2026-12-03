using Microsoft.Data.SqlClient;
using SqlDataLayer.Models;
using static SqlDataLayer.SqlDbAccess;
using System.Data;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using static QUALITY_GATES.Tools.Static_Local_Functions;

namespace QUALITY_GATES.Classes;

// =====================================================================================
//  Specs_ExportFamilyParametersJson — family × parameter catalog as JSON
// -------------------------------------------------------------------------------------
//  Produces family_parameters.json (v2), the catalog that CirSpecParser needs to build a
//  CIR JSON that CIR_ImportFromJsonFolder accepts without format warnings:
//    - value_type per parameter   (L = closed list, N = numeric, T = free text)
//    - allowed_values             (MAS_SPEC_PARAMETER_VALUE: VALUE_CODE literal)
//    - allowed_units              (MAS_SPEC_PARAMETER_UM)
//    - unit_conversions           (MAS_SPEC_UM_CONVERSION: value_in_UM_TO = value_in_UM_FROM × factor)
//    - limits.text_max_length     (VALUE_TYP_TEXT is nvarchar(50))
//
//  Output:
//  {
//    "meta":    { source, generated, stats: { total_records, categories, families,
//                 mandatory_total, optional_total, informative_total } },
//    "limits":  { "text_max_length": 50 },
//    "records": [ { cat_key, fam_key, key_parameter, cat_name, fam_name,
//                   parameter_name, parameter_default_um, type_parameter, value_type } ],
//    "matrix":  { "<FAM_KEY>": { cat_key, cat_name, fam_name,
//                   mandatory: [ { key, name, default_um, value_type } ], optional: [...], informative: [...] } },
//    "parameters": { "<KEY_PARAMETER>": { name, default_um, value_type, category,
//                   allowed_values: [ { code, description } ], allowed_units: [ "µH", ... ] } },
//    "unit_conversions": [ { from, to, factor } ]
//  }
//  Key columns are NCHAR → RTRIM in SQL.
//  Verified against SRM on 2026-11-25: 1891 records, 41 families, 76 parameters.
// =====================================================================================
public partial class Class_Projects_Quality_Gates
{
    /// <summary>
    /// Returns the family × parameter catalog as JSON (family_parameters.json v2) with value types,
    /// list values, allowed units and unit conversions. Input of CirSpecParser.
    /// </summary>
    /// <param name="famKey">Optional: only this family. null = all.</param>
    /// <param name="includeDeleted">true = include rows with IS_DELETED = 1 (default false).</param>
    public async Task<OperationResult<string>> Specs_ExportFamilyParametersJson(
                                                                                string? famKey = null,
                                                                                bool includeDeleted = false,
                                                                                CancellationToken cancellationToken = default)
    {
        const string sqlMatrix = @"
            SELECT RTRIM(c.CAT_KEY)               AS cat_key,
                   RTRIM(fp.FAM_KEY)              AS fam_key,
                   RTRIM(fp.KEY_PARAMETER)        AS key_parameter,
                   RTRIM(c.CAT_NAME)              AS cat_name,
                   RTRIM(f.FAM_NAME)              AS fam_name,
                   RTRIM(p.PARAMETER_NAME)        AS parameter_name,
                   RTRIM(p.PARAMETER_DEFAULT_UM)  AS parameter_default_um,
                   RTRIM(fp.TYPE_PARAMETER)       AS type_parameter,
                   RTRIM(p.VALUE_TYPE)            AS value_type,
                   RTRIM(p.PARAMETER_CATEGORY)    AS parameter_category
            FROM   dbo.MAS_SPEC_FAMILY_VS_PARAMETER fp
            JOIN   dbo.MAS_SPEC_FAMILY    f ON f.FAM_KEY       = fp.FAM_KEY
            JOIN   dbo.MAS_SPEC_CATEGORY  c ON c.CAT_KEY       = f.CAT_KEY
            JOIN   dbo.MAS_SPEC_PARAMETER p ON p.KEY_PARAMETER = fp.KEY_PARAMETER
            WHERE  (@includeDeleted = 1 OR (fp.IS_DELETED = 0 AND f.IS_DELETED = 0
                                            AND c.IS_DELETED = 0 AND p.IS_DELETED = 0))
              AND  (@famKey IS NULL OR fp.FAM_KEY = @famKey)
            ORDER  BY c.CAT_KEY, fp.FAM_KEY,
                      CASE RTRIM(fp.TYPE_PARAMETER) WHEN 'M' THEN 1 WHEN 'O' THEN 2 ELSE 3 END,
                      fp.KEY_PARAMETER;";

        const string sqlValues = @"
            SELECT RTRIM(KEY_PARAMETER) AS key_parameter, VALUE_CODE AS code, VALUE_DESCRIPTION AS description
            FROM   dbo.MAS_SPEC_PARAMETER_VALUE
            WHERE  (@includeDeleted = 1 OR IS_DELETED = 0)
            ORDER  BY KEY_PARAMETER, SORT_ORDER, VALUE_CODE;";

        const string sqlUnits = @"
            SELECT RTRIM(KEY_PARAMETER) AS key_parameter, UM_CODE AS um
            FROM   dbo.MAS_SPEC_PARAMETER_UM
            WHERE  (@includeDeleted = 1 OR IS_DELETED = 0)
            ORDER  BY KEY_PARAMETER, UM_CODE;";

        const string sqlConversions = @"
            SELECT UM_FROM AS um_from, UM_TO AS um_to, FACTOR AS factor
            FROM   dbo.MAS_SPEC_UM_CONVERSION
            WHERE  (@includeDeleted = 1 OR IS_DELETED = 0)
            ORDER  BY UM_TO, UM_FROM;";

        SqlParameter[] Params() =>
        [
            new SqlParameter("@famKey", SqlDbType.NVarChar, 50) { Value = string.IsNullOrWhiteSpace(famKey) ? DBNull.Value : famKey.Trim() },
            new SqlParameter("@includeDeleted", SqlDbType.Bit) { Value = includeDeleted }
        ];

        try
        {
            var qMatrix = await _db.SelectAsync(sqlMatrix, Params(), cancellationToken);
            var qValues = await _db.SelectAsync(sqlValues, Params(), cancellationToken);
            var qUnits  = await _db.SelectAsync(sqlUnits,  Params(), cancellationToken);
            var qConv   = await _db.SelectAsync(sqlConversions, Params(), cancellationToken);
            foreach (var q in new[] { qMatrix, qValues, qUnits, qConv })
                if (!q.Success || q.DTResults == null)
                    return OperationResult<string>.Fail($"Error reading the specs catalog: {q.Message}");

            static string S(DataRow r, string c) => GetString(r, c).Trim();

            var records = qMatrix.DTResults!.Rows.Cast<DataRow>().Select(r => new FamilyParameterRecord
            {
                cat_key              = S(r, "cat_key"),
                fam_key              = S(r, "fam_key"),
                key_parameter        = S(r, "key_parameter"),
                cat_name             = S(r, "cat_name"),
                fam_name             = S(r, "fam_name"),
                parameter_name       = S(r, "parameter_name"),
                parameter_default_um = r["parameter_default_um"] == DBNull.Value ? null : S(r, "parameter_default_um"),
                type_parameter       = S(r, "type_parameter"),
                value_type           = r["value_type"] == DBNull.Value ? null : S(r, "value_type"),
                parameter_category   = r["parameter_category"] == DBNull.Value ? null : S(r, "parameter_category"),
            }).ToList();

            var valuesByKey = qValues.DTResults!.Rows.Cast<DataRow>()
                .ToLookup(r => S(r, "key_parameter"),
                          r => new FamilyParameterAllowedValue
                          {
                              code        = S(r, "code"),
                              description = r["description"] == DBNull.Value ? null : S(r, "description")
                          });
            var unitsByKey = qUnits.DTResults!.Rows.Cast<DataRow>()
                .ToLookup(r => S(r, "key_parameter"), r => S(r, "um"));
            var conversions = qConv.DTResults!.Rows.Cast<DataRow>().Select(r => new FamilyParameterUnitConversion
            {
                from   = S(r, "um_from"),
                to     = S(r, "um_to"),
                factor = Convert.ToDecimal(r["factor"])
            }).ToList();

            // parameters: catalog of the parameters present in the exported matrix
            var parameters = new SortedDictionary<string, FamilyParameterCatalogEntry>(StringComparer.Ordinal);
            foreach (var r in records)
            {
                if (parameters.ContainsKey(r.key_parameter)) continue;
                parameters[r.key_parameter] = new FamilyParameterCatalogEntry
                {
                    name           = r.parameter_name,
                    default_um     = r.parameter_default_um,
                    value_type     = r.value_type,
                    category       = r.parameter_category,
                    allowed_values = valuesByKey[r.key_parameter].ToList(),
                    allowed_units  = unitsByKey[r.key_parameter].ToList(),
                };
            }

            // matrix: one entry per family, same order as records
            var matrix = new Dictionary<string, FamilyParameterMatrixEntry>();
            foreach (var r in records)
            {
                if (!matrix.TryGetValue(r.fam_key, out var fam))
                {
                    fam = new FamilyParameterMatrixEntry { cat_key = r.cat_key, cat_name = r.cat_name, fam_name = r.fam_name };
                    matrix[r.fam_key] = fam;
                }
                var item = new FamilyParameterMatrixParam
                {
                    key = r.key_parameter, name = r.parameter_name,
                    default_um = r.parameter_default_um, value_type = r.value_type
                };
                switch (r.type_parameter)
                {
                    case "M": fam.mandatory.Add(item);   break;
                    case "O": fam.optional.Add(item);    break;
                    default:  fam.informative.Add(item); break;   // "I"
                }
            }

            var doc = new FamilyParametersDocument
            {
                meta = new FamilyParametersMeta
                {
                    source    = "SRM (MAS_SPEC_FAMILY_VS_PARAMETER + MAS_SPEC_PARAMETER_VALUE/_UM + MAS_SPEC_UM_CONVERSION)",
                    generated = DateTime.Now.ToString("yyyy-MM-dd"),
                    stats = new FamilyParametersStats
                    {
                        total_records     = records.Count,
                        categories        = records.Select(x => x.cat_key).Distinct().Count(),
                        families          = matrix.Count,
                        mandatory_total   = records.Count(x => x.type_parameter == "M"),
                        optional_total    = records.Count(x => x.type_parameter == "O"),
                        informative_total = records.Count(x => x.type_parameter == "I"),
                    }
                },
                limits           = new FamilyParametersLimits { text_max_length = CIR_LEN_VALUE_TYP_TEXT },
                records          = records,
                matrix           = matrix,
                parameters       = parameters,
                unit_conversions = conversions
            };

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                // keeps µ, °, Ω, < readable (read by people and by Claude, not by a browser)
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                DefaultIgnoreCondition = JsonIgnoreCondition.Never
            };
            return OperationResult<string>.Ok(JsonSerializer.Serialize(doc, options));
        }
        catch (Exception ex)
        {
            return OperationResult<string>.Fail($"Error: {ex.Message}");
        }
    }
}

// ── DTOs of family_parameters.json (property names = JSON names; do not rename) ──────

public sealed class FamilyParameterRecord
{
    public string  cat_key              { get; set; } = "";
    public string  fam_key              { get; set; } = "";
    public string  key_parameter        { get; set; } = "";
    public string  cat_name             { get; set; } = "";
    public string  fam_name             { get; set; } = "";
    public string  parameter_name       { get; set; } = "";
    public string? parameter_default_um { get; set; }
    public string  type_parameter       { get; set; } = "";
    public string? value_type           { get; set; }                       // L / N / T
    [JsonIgnore] public string? parameter_category { get; set; }            // goes in parameters{}, not in records[]
}

public sealed class FamilyParameterMatrixParam
{
    public string  key        { get; set; } = "";
    public string  name       { get; set; } = "";
    public string? default_um { get; set; }
    public string? value_type { get; set; }
}

public sealed class FamilyParameterMatrixEntry
{
    public string cat_key  { get; set; } = "";
    public string cat_name { get; set; } = "";
    public string fam_name { get; set; } = "";
    public List<FamilyParameterMatrixParam> mandatory   { get; set; } = new();
    public List<FamilyParameterMatrixParam> optional    { get; set; } = new();
    public List<FamilyParameterMatrixParam> informative { get; set; } = new();
}

public sealed class FamilyParameterAllowedValue
{
    public string  code        { get; set; } = "";
    public string? description { get; set; }
}

public sealed class FamilyParameterCatalogEntry
{
    public string  name       { get; set; } = "";
    public string? default_um { get; set; }
    public string? value_type { get; set; }
    public string? category   { get; set; }
    public List<FamilyParameterAllowedValue> allowed_values { get; set; } = new();
    public List<string> allowed_units { get; set; } = new();
}

public sealed class FamilyParameterUnitConversion
{
    public string  from   { get; set; } = "";
    public string  to     { get; set; } = "";
    public decimal factor { get; set; }
}

public sealed class FamilyParametersStats
{
    public int total_records     { get; set; }
    public int categories        { get; set; }
    public int families          { get; set; }
    public int mandatory_total   { get; set; }
    public int optional_total    { get; set; }
    public int informative_total { get; set; }
}

public sealed class FamilyParametersMeta
{
    public string source    { get; set; } = "";
    public string generated { get; set; } = "";
    public FamilyParametersStats stats { get; set; } = new();
}

public sealed class FamilyParametersLimits
{
    public int text_max_length { get; set; }
}

public sealed class FamilyParametersDocument
{
    public FamilyParametersMeta meta   { get; set; } = new();
    public FamilyParametersLimits limits { get; set; } = new();
    public List<FamilyParameterRecord> records { get; set; } = new();
    public Dictionary<string, FamilyParameterMatrixEntry> matrix { get; set; } = new();
    public SortedDictionary<string, FamilyParameterCatalogEntry> parameters { get; set; } = new();
    public List<FamilyParameterUnitConversion> unit_conversions { get; set; } = new();
}
