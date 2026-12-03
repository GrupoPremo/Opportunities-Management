// =====================================================================================
//  CirSpecParser  —  parseo de specs de cliente (CIR) con la API de Claude
// -------------------------------------------------------------------------------------
//  Sustituye al skill CIR_SPEC_PARSE_TO_JSON_HTML.md para uso desatendido (servicio).
//  Reparto de trabajo:
//    · Claude  : solo EXTRAE (componente correcto, valores, secciones, avisos).
//                La respuesta se fuerza con un JSON Schema (structured outputs), así que
//                siempre llega completa y con el formato esperado.
//    · C#      : todo lo determinista — leer el fichero (sin Office), construir el CIR
//                completo (todos los M/O/I, orden, coverage, gaps), regla R7 (valores de
//                lista, numéricos, unidades → default_um, textos ≤ 50).
//  Salida: el JSON CIR<OppLineId>.json que consume CIR_ImportFromJsonFolder (mismo esquema
//  que generaba el skill).
//
//  Formatos: .pdf e imágenes (.png/.jpg/.jpeg/.gif/.webp) se envían tal cual (Claude los lee).
//            .docx/.xlsx se convierten a texto con OpenXML (las imágenes del DOCX también se
//            envían: en las specs los planos de dimensiones suelen ser imágenes). .txt/.csv como texto.
//            .doc/.xls/.tif/.bmp no soportados → error E06.
//
//  Dependencias NuGet: Anthropic (SDK oficial), DocumentFormat.OpenXml.
//  Clave: variable de entorno ANTHROPIC_API_KEY (la lee el AnthropicClient por defecto).
// =====================================================================================

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace QUALITY_GATES.Cir;

public sealed class CirSpecParser
{
    private readonly AnthropicClient _client;
    private readonly FamilyCatalog _catalog;
    private readonly string _systemPrompt;
    private readonly string _model;

    /// <param name="client">Cliente de la API (new AnthropicClient() lee ANTHROPIC_API_KEY).</param>
    /// <param name="familyParametersJson">Contenido de family_parameters.json (v2, con parameters{} y unit_conversions[]).</param>
    /// <param name="systemPrompt">Contenido de cir_extraction_prompt.md.</param>
    public CirSpecParser(AnthropicClient client, string familyParametersJson, string systemPrompt,
                         string model = "claude-opus-5-5")
    {
        _client = client;
        _catalog = FamilyCatalog.Parse(familyParametersJson);
        _systemPrompt = systemPrompt;
        _model = model;
    }

    /// <summary>Parsea una spec y devuelve el JSON CIR listo para CIR_ImportFromJsonFolder.</summary>
    public async Task<CirParseResult> ParseAsync(string filePath, string oppLineId, string? family,
                                                 string? description, CancellationToken ct = default)
    {
        var result = new CirParseResult { OppLineId = oppLineId };
        var errors = new List<CirError>();
        var warnings = new List<string>();

        // ---- Paso 0: familia (sin familia válida no se llama a la API) ------------------
        FamilyInfo? fam = null;
        if (string.IsNullOrWhiteSpace(family))
            errors.Add(new("E01", "No product family specified.", "Fill ProductFamily in Quality Gates and re-process."));
        else if ((fam = _catalog.FindFamily(family)) is null)
            errors.Add(new("E02", $"Family '{family}' not found in parameter matrix.",
                           "Check the ProductFamily value against MAS_SPEC_FAMILY."));

        // ---- Paso 1: leer el documento ------------------------------------------------
        List<BetaContentBlockParam>? docBlocks = null;
        if (fam is not null)
        {
            try { docBlocks = DocumentLoader.Load(filePath, warnings); }
            catch (Exception ex)
            {
                errors.Add(new("E06", $"Could not extract content from '{Path.GetFileName(filePath)}': {ex.Message}",
                               "Verify the file is PDF/DOCX/XLSX/PNG/JPG and not password-protected."));
            }
        }

        // ---- Paso 2: Claude extrae ----------------------------------------------------
        JsonObject? extraction = null;
        if (fam is not null && docBlocks is not null && errors.Count == 0)
        {
            var (json, usage, stopReason) = await CallClaudeAsync(fam, description, docBlocks, ct);
            result.Usage = usage;
            if (stopReason == "refusal" || json is null)
                errors.Add(new("E08", $"The model did not return an extraction (stop_reason: {stopReason}).",
                               "Re-process; if it repeats, review the document manually."));
            else
                extraction = (JsonObject)EmptyToNull(JsonNode.Parse(json)!)!;
        }

        if (extraction is not null && extraction["status"]?.GetValue<string>() == "ERROR")
            foreach (var e in extraction["errors"]!.AsArray())
                errors.Add(new(e!["code"]!.GetValue<string>(), e["message"]!.GetValue<string>(),
                               e["how_to_fix"]?.GetValue<string>() ?? ""));
        if (extraction is not null)
            foreach (var w in extraction["warnings"]!.AsArray()) warnings.Add(w!.GetValue<string>());

        // ---- Paso 3: CIR completo + R7 --------------------------------------------------
        result.CirJson = CirBuilder.Build(_catalog, fam, oppLineId, Path.GetFileName(filePath),
                                          extraction, errors, warnings);
        result.Errors = errors;
        result.Warnings = warnings;
        result.Success = errors.Count == 0;
        return result;
    }

    /// <summary>El esquema usa "" para "sin valor"; el CIR usa null (regla R2 del skill).</summary>
    private static JsonNode? EmptyToNull(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var k in o.Select(kv => kv.Key).ToList()) o[k] = EmptyToNull(o[k]?.DeepClone());
                return o;
            case JsonArray a:
                var items = a.Select(x => EmptyToNull(x?.DeepClone())).Where(x => x is not null).ToList();
                a.Clear();
                foreach (var x in items) a.Add(x);
                return a;
            case JsonValue v when v.TryGetValue<string>(out var s):
                return s.Trim().Length == 0 ? null : n;
            default:
                return n;
        }
    }

    // ---------------------------------------------------------------------------------
    private async Task<(string? json, CirUsage usage, string? stopReason)> CallClaudeAsync(
        FamilyInfo fam, string? description, List<BetaContentBlockParam> docBlocks, CancellationToken ct)
    {
        var content = new List<BetaContentBlockParam>();
        content.AddRange(docBlocks);
        content.Add(new BetaTextBlockParam { Text = BuildTaskText(fam, description) });

        var parameters = new MessageCreateParams
        {
            Model = _model,
            MaxTokens = 32000,
            // Respaldo si el modelo rechaza la petición (clasificadores de seguridad): la API
            // reintenta en otro modelo dentro de la misma llamada.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = new List<BetaTextBlockParam>
            {
                new() { Text = _systemPrompt, CacheControl = new BetaCacheControlEphemeral() },
            },
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.High,
                Format = new BetaJsonOutputFormat { Schema = CirSchema.ForFamily(fam) },
            },
            Messages = [new BetaUserMessageParam { Content = content }],
        };

        var sb = new StringBuilder();
        string? stopReason = null;
        var usage = new CirUsage();
        await foreach (var ev in _client.Beta.Messages.CreateStreaming(parameters, ct))
        {
            if (ev.TryPickContentBlockDelta(out var d) && d.Delta.TryPickText(out var t))
                sb.Append(t.Text);
            else if (ev.TryPickStart(out var start))
            {
                usage.InputTokens = start.Message.Usage.InputTokens;
                usage.CacheReadTokens = start.Message.Usage.CacheReadInputTokens ?? 0;
                usage.CacheWriteTokens = start.Message.Usage.CacheCreationInputTokens ?? 0;
            }
            else if (ev.TryPickDelta(out var md))
            {
                stopReason = md.Delta.StopReason?.ToString();
                usage.OutputTokens = md.Usage.OutputTokens;
            }
        }
        var text = sb.ToString();
        return (string.IsNullOrWhiteSpace(text) ? null : text, usage, stopReason);
    }

    private static string BuildTaskText(FamilyInfo fam, string? description)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<opportunity_line_description>" + (description ?? "(none)") + "</opportunity_line_description>");
        sb.AppendLine($"<product_family key=\"{fam.FamKey}\" name=\"{fam.FamName}\" category=\"{fam.CatName}\">");
        sb.AppendLine("key | level | name | value_type | default_unit | allowed values (L) or units (N)");
        foreach (var p in fam.Parameters)
        {
            var extra = p.ValueType == "L" ? string.Join(" ; ", p.AllowedValues)
                      : p.ValueType == "N" ? string.Join(" ; ", p.AllowedUnits) : "";
            sb.AppendLine($"{p.Key} | {p.Level} | {p.Name} | {p.ValueType} | {p.DefaultUm} | {extra}");
        }
        sb.AppendLine("</product_family>");
        sb.AppendLine("Extract the requirements of the component described above from the attached customer document.");
        return sb.ToString();
    }
}

// =====================================================================================
//  Resultado
// =====================================================================================
public sealed class CirParseResult
{
    public string OppLineId { get; set; } = "";
    public bool Success { get; set; }
    public string CirJson { get; set; } = "";
    public List<CirError> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public CirUsage Usage { get; set; } = new();
}

public sealed record CirError(string Code, string Message, string HowToFix);

public sealed class CirUsage
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public long CacheWriteTokens { get; set; }
}

// =====================================================================================
//  Catálogo (family_parameters.json v2)
// =====================================================================================
public sealed class ParamInfo
{
    public string Key = "", Name = "", Level = "", ValueType = "N";
    public string? DefaultUm;
    public List<string> AllowedValues = new(), AllowedUnits = new();
}

public sealed class FamilyInfo
{
    public string FamKey = "", FamName = "", CatKey = "", CatName = "";
    public List<ParamInfo> Parameters = new();   // orden: M, O, I
}

public sealed class FamilyCatalog
{
    public Dictionary<string, FamilyInfo> Families = new(StringComparer.OrdinalIgnoreCase);
    public List<(string From, string To, decimal Factor)> Conversions = new();
    public int TextMaxLength = 50;

    public FamilyInfo? FindFamily(string family) =>
        Families.TryGetValue(family.Trim(), out var f) ? f
        : Families.Values.FirstOrDefault(x => x.FamName.Equals(family.Trim(), StringComparison.OrdinalIgnoreCase));

    public static FamilyCatalog Parse(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var cat = new FamilyCatalog();
        var pcat = root["parameters"]?.AsObject()
                   ?? throw new InvalidOperationException("family_parameters.json sin sección 'parameters' (hace falta la v2).");
        cat.TextMaxLength = root["limits"]?["text_max_length"]?.GetValue<int>() ?? 50;
        foreach (var c in root["unit_conversions"]?.AsArray() ?? new JsonArray())
            cat.Conversions.Add((c!["from"]!.GetValue<string>(), c["to"]!.GetValue<string>(),
                                 c["factor"]!.GetValue<decimal>()));

        foreach (var (famKey, node) in root["matrix"]!.AsObject())
        {
            var f = new FamilyInfo
            {
                FamKey = famKey, FamName = node!["fam_name"]!.GetValue<string>(),
                CatKey = node["cat_key"]!.GetValue<string>(), CatName = node["cat_name"]!.GetValue<string>(),
            };
            foreach (var (level, list) in new[] { ("M", "mandatory"), ("O", "optional"), ("I", "informative") })
                foreach (var item in node[list]!.AsArray())
                {
                    var key = item!["key"]!.GetValue<string>();
                    var pc = pcat[key];
                    f.Parameters.Add(new ParamInfo
                    {
                        Key = key, Name = item["name"]!.GetValue<string>(), Level = level,
                        DefaultUm = item["default_um"]?.GetValue<string>(),
                        ValueType = pc?["value_type"]?.GetValue<string>() ?? "N",
                        AllowedValues = pc?["allowed_values"]?.AsArray().Select(v => v!["code"]!.GetValue<string>()).ToList() ?? new(),
                        AllowedUnits = pc?["allowed_units"]?.AsArray().Select(v => v!.GetValue<string>()).ToList() ?? new(),
                    });
                }
            cat.Families[famKey] = f;
        }
        return cat;
    }
}

// =====================================================================================
//  JSON Schema de la respuesta de Claude (structured outputs)
// =====================================================================================
public static class CirSchema
{
    private static JsonNode NStr() => Str();   // sin valor = "" (la API limita a 16 los campos anulables); C# lo pasa a null
    private static JsonNode Str() => new JsonObject { ["type"] = "string" };
    private static JsonNode Arr(JsonNode items) => new JsonObject { ["type"] = "array", ["items"] = items };
    private static JsonNode Enum(params string[] v) => new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(v.Select(x => (JsonNode)x!).ToArray()) };

    private static JsonObject Obj(params (string name, JsonNode schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, s) in props) p[n] = s;
        return new JsonObject
        {
            ["type"] = "object", ["properties"] = p,
            ["required"] = new JsonArray(props.Select(x => (JsonNode)x.name!).ToArray()),
            ["additionalProperties"] = false,
        };
    }

    public static readonly string[] RowSections =
    {
        "extra_parameter", "electrical_characteristics", "inductance_temperature_profile", "insulation_requirements",
        "mechanical_parameters", "lifetime_environmental", "qualification_requirements",
        "winding_specification", "abbreviations",
    };

    public static Dictionary<string, JsonElement> ForFamily(FamilyInfo fam)
    {
        var schema = Obj(
            ("status", Enum("OK", "ERROR")),
            ("errors", Arr(Obj(("code", Enum("E03", "E04", "E05", "E06")), ("message", Str()), ("how_to_fix", Str())))),
            ("warnings", Arr(Str())),
            ("client_detected", NStr()),
            ("document_language", Str()),
            ("document_classification", NStr()),
            ("document_identification", Obj(("document_reference", NStr()), ("client", NStr()),
                ("module_application", NStr()), ("component_selected", NStr()),
                ("other_components_ignored", Arr(Str())))),
            ("component_identification", Obj(("part_reference", NStr()), ("component_type", NStr()),
                ("core_shape", NStr()), ("core_material", NStr()), ("mounting_technology", NStr()),
                ("windings", NStr()), ("turn_ratio", NStr()))),
            // key_parameter sin enum: la gramática resultante excede el límite de la API; CirBuilder
            // descarta (con aviso) cualquier clave que no sea de la familia.
            ("parameters", Arr(Obj(("key_parameter", Str()), ("value_min", NStr()), ("value_typ", NStr()),
                ("value_max", NStr()), ("unit", NStr()), ("evidence", Str())))),
            // Una sola lista de filas con forma fija (las 8 secciones + extras). CirBuilder las
            // reparte en sections{} y en los parámetros X. (Con 8 formas distintas la gramática
            // excedía el límite de la API.)
            ("rows", Arr(Obj(("section", Enum(RowSections)), ("name", Str()),
                ("min", NStr()), ("typ", NStr()), ("max", NStr()), ("unit", NStr())))));

        return schema.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
    }
}

// =====================================================================================
//  Lectura del documento → bloques de contenido para la API
// =====================================================================================
public static class DocumentLoader
{
    private const long MaxImageBytes = 5 * 1024 * 1024;
    private const int MaxImages = 20;

    public static List<BetaContentBlockParam> Load(string path, List<string> warnings)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var name = Path.GetFileName(path);
        return ext switch
        {
            ".pdf" => [new BetaRequestDocumentBlock { Source = new BetaBase64PdfSource { Data = Convert.ToBase64String(File.ReadAllBytes(path)) } }],
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" => [Image(File.ReadAllBytes(path), MimeOf(ext))],
            ".docx" => Docx(path, name, warnings),
            ".xlsx" or ".xlsm" => [Text(name, Xlsx(path))],
            ".txt" or ".csv" or ".md" => [Text(name, File.ReadAllText(path))],
            _ => throw new NotSupportedException($"Unsupported file type '{ext}' (convert .doc/.xls to .docx/.xlsx, .tif/.bmp to .png)."),
        };
    }

    private static BetaContentBlockParam Text(string name, string text) =>
        new BetaTextBlockParam { Text = $"<document name=\"{name}\">\n{text}\n</document>" };

    private static string MimeOf(string ext) => ext switch
    {
        ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/jpeg",
    };

    private static BetaContentBlockParam Image(byte[] bytes, string mime) =>
        new BetaImageBlockParam
        {
            Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(bytes), MediaType = mime },
        };

    // ---- DOCX: párrafos y tablas en orden de lectura + imágenes incrustadas ---------
    private static List<BetaContentBlockParam> Docx(string path, string name, List<string> warnings)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document.Body ?? throw new InvalidDataException("Empty DOCX.");
        var sb = new StringBuilder();
        int tableNo = 0;
        Walk(body, sb, ref tableNo);

        var blocks = new List<BetaContentBlockParam> { Text(name, sb.ToString()) };
        int n = 0;
        foreach (var img in doc.MainDocumentPart!.ImageParts)
        {
            var mime = img.ContentType;
            if (mime is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp")) continue; // emf/wmf/tiff: logos y similares
            using var s = img.GetStream();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            if (ms.Length > MaxImageBytes) { warnings.Add($"Embedded image skipped (> 5 MB): {img.Uri}"); continue; }
            if (++n > MaxImages) { warnings.Add($"Only the first {MaxImages} embedded images were sent to the model."); break; }
            blocks.Add(Image(ms.ToArray(), mime));
        }
        return blocks;
    }

    private static void Walk(OpenXmlElement el, StringBuilder sb, ref int tableNo)
    {
        foreach (var child in el.ChildElements)
        {
            switch (child)
            {
                case W.Paragraph p:
                    var t = ParagraphText(p);
                    if (t.Length > 0) sb.AppendLine(t);
                    break;
                case W.Table tbl:
                    sb.AppendLine($"=== TABLE {++tableNo} ===");
                    foreach (var row in tbl.Elements<W.TableRow>())
                        sb.AppendLine("| " + string.Join(" | ", row.Elements<W.TableCell>()
                            .Select(c => string.Join(" ", c.Elements<W.Paragraph>().Select(ParagraphText).Where(x => x.Length > 0)))) + " |");
                    break;
                default:
                    Walk(child, sb, ref tableNo);   // SdtBlock, etc.
                    break;
            }
        }
    }

    private static string ParagraphText(W.Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var e in p.Descendants())
        {
            if (e is W.Text tx) sb.Append(tx.Text);
            else if (e is W.TabChar) sb.Append('\t');
            else if (e is W.Break) sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    // ---- XLSX: celdas no vacías por hoja y fila ----------------------------------------
    private static string Xlsx(string path)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        var wb = doc.WorkbookPart ?? throw new InvalidDataException("Empty XLSX.");
        var shared = wb.SharedStringTablePart?.SharedStringTable.Elements<S.SharedStringItem>().Select(i => i.InnerText).ToList() ?? new();
        var sb = new StringBuilder();
        foreach (var sheet in wb.Workbook.Sheets!.Elements<S.Sheet>())
        {
            if (wb.GetPartById(sheet.Id!) is not WorksheetPart wsp) continue;
            sb.AppendLine($"=== SHEET: {sheet.Name} ===");
            foreach (var row in wsp.Worksheet.Descendants<S.Row>())
            {
                var cells = row.Elements<S.Cell>().Select(c => (c.CellReference?.Value, Value(c, shared)))
                               .Where(x => !string.IsNullOrWhiteSpace(x.Item2)).ToList();
                if (cells.Count > 0) sb.AppendLine(string.Join(" | ", cells.Select(x => $"{x.Value}: {x.Item2}")));
            }
        }
        return sb.ToString();
    }

    private static string Value(S.Cell c, List<string> shared)
    {
        if (c.DataType?.Value == S.CellValues.SharedString && int.TryParse(c.CellValue?.Text, out var i) && i < shared.Count)
            return shared[i];
        if (c.DataType?.Value == S.CellValues.InlineString) return c.InlineString?.InnerText ?? "";
        return c.CellValue?.Text ?? "";
    }
}

// =====================================================================================
//  Construcción del CIR final + regla R7
// =====================================================================================
public static class CirBuilder
{
    private static readonly string[] SectionKeys =
    {
        "electrical_characteristics", "inductance_temperature_profile", "insulation_requirements",
        "mechanical_parameters", "lifetime_environmental", "qualification_requirements",
        "winding_specification", "abbreviations",
    };

    public static string Build(FamilyCatalog cat, FamilyInfo? fam, string oppLineId, string fileName,
                               JsonObject? ex, List<CirError> errors, List<string> warnings)
    {
        bool blocking = errors.Count > 0;
        var found = new Dictionary<string, JsonObject>();
        if (!blocking && ex is not null && fam is not null)
            foreach (var p in ex["parameters"]!.AsArray().Select(x => x!.AsObject()))
            {
                var key = p["key_parameter"]!.GetValue<string>();
                if (found.ContainsKey(key)) { warnings.Add($"{key}: given twice by the model — first value kept."); continue; }
                var info = fam.Parameters.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (info is null) { warnings.Add($"{key}: not a parameter of family {fam.FamKey} — ignored."); continue; }
                key = info.Key;
                if (found.ContainsKey(key)) { warnings.Add($"{key}: given twice by the model — first value kept."); continue; }
                var norm = ApplyR7(cat, info, p, warnings);
                if (norm is not null) found[key] = norm;
            }

        var parameters = new JsonArray();
        if (!blocking && fam is not null)
        {
            foreach (var info in fam.Parameters)   // M → O → I, todos
            {
                found.TryGetValue(info.Key, out var v);
                parameters.Add(new JsonObject
                {
                    ["key_parameter"] = info.Key, ["parameter_name"] = info.Name,
                    ["value_min"] = v?["value_min"]?.DeepClone(), ["value_typ"] = v?["value_typ"]?.DeepClone(),
                    ["value_max"] = v?["value_max"]?.DeepClone(), ["unit"] = v?["unit"]?.DeepClone(),
                    ["type_parameter"] = info.Level,
                });
            }
            foreach (var x in Rows(ex, "extra_parameter"))
                parameters.Add(new JsonObject
                {
                    ["key_parameter"] = SnakeKey(V(x, "name") ?? "extra"), ["parameter_name"] = V(x, "name"),
                    ["value_min"] = V(x, "min"), ["value_typ"] = V(x, "typ"), ["value_max"] = V(x, "max"),
                    ["unit"] = V(x, "unit"), ["type_parameter"] = "X",
                });
        }

        int Count(string level, bool has) => fam?.Parameters.Count(p => p.Level == level && found.ContainsKey(p.Key) == has) ?? 0;
        var sections = new JsonObject();
        foreach (var k in SectionKeys)
        {
            var arr = new JsonArray();
            int no = 0;
            foreach (var r in Rows(ex, k))
                arr.Add(k switch
                {
                    // Formas por sección del esquema CIR (skill R6), a partir de la fila genérica
                    "inductance_temperature_profile" => new JsonObject
                        { ["temperature"] = V(r, "name"), ["inductance"] = V(r, "typ"), ["unit_temperature"] = "°C", ["unit_inductance"] = V(r, "unit") },
                    "insulation_requirements" => new JsonObject
                        { ["no"] = (++no).ToString(), ["param"] = V(r, "name"), ["description"] = V(r, "unit"), ["value"] = V(r, "typ") ?? V(r, "min") ?? V(r, "max") },
                    "winding_specification" => new JsonObject
                        { ["winding"] = V(r, "name"), ["terminal_start"] = V(r, "min"), ["terminal_finish"] = V(r, "max"), ["wire"] = V(r, "unit"), ["turns"] = V(r, "typ") },
                    "abbreviations" => new JsonObject
                        { ["abbreviation"] = V(r, "name"), ["meaning"] = V(r, "typ") },
                    _ => new JsonObject
                        { ["param"] = V(r, "name"), ["min"] = V(r, "min"), ["typ"] = V(r, "typ"), ["max"] = V(r, "max"), ["unit"] = V(r, "unit") },
                });
            sections[k] = arr;
        }

        var cir = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["ID_OPPORTUNITY_LINE"] = oppLineId,
                ["PRODUCT_CATEGORY"] = fam?.CatName, ["PRODUCT_CATEGORY_KEY"] = fam?.CatKey,
                ["PRODUCT_FAMILY"] = fam?.FamName, ["PRODUCT_FAMILY_KEY"] = fam?.FamKey,
                ["filename"] = fileName,
                ["extraction_date"] = DateTime.Today.ToString("yyyy-MM-dd"),
                ["client_detected"] = ex?["client_detected"]?.GetValue<string>() ?? "Unknown",
                ["document_language"] = ex?["document_language"]?.DeepClone(),
                ["document_classification"] = ex?["document_classification"]?.DeepClone(),
                ["errors"] = new JsonArray(errors.Select(e => (JsonNode)new JsonObject
                    { ["code"] = e.Code, ["message"] = e.Message, ["how_to_fix"] = e.HowToFix }).ToArray()),
                ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode)w!).ToArray()),
            },
            ["coverage"] = new JsonObject
            {
                ["mandatory_found"] = Count("M", true), ["mandatory_total"] = Count("M", true) + Count("M", false),
                ["optional_found"] = Count("O", true), ["optional_total"] = Count("O", true) + Count("O", false),
                ["informative_found"] = Count("I", true), ["informative_total"] = Count("I", true) + Count("I", false),
                ["extra_count"] = parameters.Count(p => p!["type_parameter"]!.GetValue<string>() == "X"),
            },
            ["document_identification"] = ex?["document_identification"]?.DeepClone() ?? new JsonObject
            {
                ["document_reference"] = null, ["client"] = null, ["module_application"] = null,
                ["component_selected"] = null, ["other_components_ignored"] = new JsonArray(),
            },
            ["component_identification"] = ex?["component_identification"]?.DeepClone() ?? new JsonObject
            {
                ["part_reference"] = null, ["component_type"] = null, ["core_shape"] = null, ["core_material"] = null,
                ["mounting_technology"] = null, ["windings"] = null, ["turn_ratio"] = null,
            },
            ["gaps"] = new JsonArray((blocking || fam is null ? Enumerable.Empty<ParamInfo>()
                        : fam.Parameters.Where(p => p.Level == "M" && !found.ContainsKey(p.Key)))
                        .Select(p => (JsonNode)p.Key!).ToArray()),
            ["parameters"] = parameters,
            ["sections"] = sections,
        };
        return cir.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private static IEnumerable<JsonObject> Rows(JsonObject? ex, string section) =>
        (ex?["rows"]?.AsArray() ?? new JsonArray()).Select(r => r!.AsObject())
            .Where(r => r["section"]?.GetValue<string>() == section);

    private static string? V(JsonObject o, string k) => o[k]?.GetValue<string>();

    private static string SnakeKey(string name)
    {
        var s = new string(name.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        while (s.Contains("__")) s = s.Replace("__", "_");
        s = s.Trim('_');
        return s.Length > 40 ? s[..40].TrimEnd('_') : s;
    }

    /// <summary>R7: deja el valor importable o lo descarta con aviso. null = sin valor útil.</summary>
    private static JsonObject? ApplyR7(FamilyCatalog cat, ParamInfo info, JsonObject p, List<string> warnings)
    {
        string? S(string k) => p[k]?.GetValue<string>() is { } s && s.Trim().Length > 0 ? s.Trim() : null;
        string? min = S("value_min"), typ = S("value_typ"), max = S("value_max"), unit = S("unit");

        switch (info.ValueType)
        {
            case "L":
            {
                var raw = typ ?? min ?? max;
                var code = info.AllowedValues.FirstOrDefault(v => v.Equals(raw, StringComparison.OrdinalIgnoreCase));
                if (code is null)
                {
                    warnings.Add($"{info.Key}: '{raw}' is not in the value list ({string.Join(", ", info.AllowedValues)}) — left empty.");
                    return null;
                }
                return Row(null, code, null, null);
            }
            case "T":
            {
                var text = typ ?? min ?? max;
                if (text is null) return null;
                if (text.Length > cat.TextMaxLength)
                {
                    warnings.Add($"{info.Key}: text shortened to {cat.TextMaxLength} characters (was: '{text}').");
                    text = text[..(cat.TextMaxLength - 1)] + "…";
                }
                return Row(null, text, null, null);
            }
            default: // "N"
            {
                decimal? dMin = Num(info.Key, "min", min, warnings), dTyp = Num(info.Key, "typ", typ, warnings),
                         dMax = Num(info.Key, "max", max, warnings);
                if (dMin is null && dTyp is null && dMax is null) return null;

                var target = info.DefaultUm;
                decimal factor = 1m;
                if (unit is null || target is null || unit == target) unit = target;
                else
                {
                    var conv = cat.Conversions.FirstOrDefault(c => c.To == target && c.From == unit);
                    if (conv == default) conv = cat.Conversions.FirstOrDefault(c => c.To == target && c.From.Equals(unit, StringComparison.OrdinalIgnoreCase));
                    if (conv != default) { factor = conv.Factor; warnings.Add($"{info.Key}: converted from {unit} to {target} (×{conv.Factor.ToString(CultureInfo.InvariantCulture)})."); unit = target; }
                    // Arms/Adc/Apk, Vrms/Vac/Vdc/Vpk: el sufijo es la forma de medida, no otra magnitud
                    else if (unit.Length > target.Length && unit.StartsWith(target, StringComparison.Ordinal)
                             && unit[target.Length..].ToLowerInvariant() is "rms" or "dc" or "ac" or "pk" or "peak")
                    { warnings.Add($"{info.Key}: value given as {unit}, stored as {target}."); unit = target; }
                    else warnings.Add($"{info.Key}: unit '{unit}' has no conversion to '{target}' — review the value.");
                }
                return Row(Fmt(dMin * factor), Fmt(dTyp * factor), Fmt(dMax * factor), unit);
            }
        }
    }

    private static decimal? Num(string key, string field, string? s, List<string> warnings)
    {
        if (s is null) return null;
        var t = s.Replace(" ", "").Replace("−", "-").TrimStart('+');
        if (!t.Contains('.') && t.Count(ch => ch == ',') == 1) t = t.Replace(',', '.');
        if (decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        warnings.Add($"{key}: '{s}' is not a number ({field}) — left empty.");
        return null;
    }

    private static string? Fmt(decimal? d) =>
        d is null ? null : Math.Round(d.Value, 4).ToString("0.####", CultureInfo.InvariantCulture);

    private static JsonObject Row(string? min, string? typ, string? max, string? unit) => new()
    {
        ["value_min"] = min, ["value_typ"] = typ, ["value_max"] = max, ["unit"] = unit,
    };
}
