# Procesamiento automático de CIR

Rama `feature/cir-procesamiento-automatico`. Cuando el accountable aprueba un CIR, la librería descarga la spec del
cliente, extrae los valores técnicos con la API de Claude y crea el formulario `FORM_CIR` ya relleno.

## Flujo

```
Accountable aprueba el CIR (deliverable 10, PCA / PCA_1 → ACCOUNTABLE_STATUS_ID = 'APPROVED')
  └─ trigger TR_CIR_QUEUE_ON_APPROVAL ─→ fila PENDING en CIR_PROCESS_QUEUE      (milisegundos)

Programa que usa la librería (servicio de la app, herramienta del MCP...)
  └─ CIR_ProcessQueue()                                                         (40–90 s por CIR)
       por cada fila PENDING (la marca PROCESSING):
         ├─ spec adjunta al deliverable 10 (DMS)
         ├─ CIR_DownloadFile            → SharePoint (Microsoft Graph)
         ├─ CirSpecParser.ParseAsync    → API de Claude (una llamada)
         ├─ CIR<OppLineId>.json
         └─ CIR_ImportFromJsonFolder    → cabecera, parámetros, avisos y deliverable FORM_CIR
       fila → DONE / SKIPPED / ERROR, o vuelve a PENDING para reintentar (máx. 3 intentos)
```

**¿Por qué el trigger solo encola?** Un trigger de SQL Server se ejecuta dentro del UPDATE que aprueba el CIR. Si
llamara a SharePoint o a Claude, la aprobación tardaría 40–90 s y, si algo fallara, se desharía. Encolando, la
aprobación es inmediata y el trabajo se hace en segundo plano. Mientras la fila está `PENDING` o `PROCESSING`, la UI
puede mostrar "Processing CIR..." (`CIR_GetQueue(oppLineId, onlyActive: true)`).

## Métodos nuevos (`Class_Projects_Quality_Gates`)

| Método | Para qué |
|---|---|
| `CIR_ProcessQueue(maxItems, user, workFolder)` | Procesa las filas `PENDING`, la más antigua primero. Es lo que llama el servicio o el MCP. Si falta configuración, falla sin tocar la cola. |
| `CIR_RequestProcessing(oppLineId, user)` | Encola un CIR a mano (`REQUEST_SOURCE = 'MANUAL'`): CIR aprobados antes del trigger, o reintentar uno en `ERROR`. Exige CIR aprobado y sin cabecera. |
| `CIR_GetQueue(oppLineId?, onlyActive, top)` | Lee la cola: estado, intentos, mensaje, tokens y coste. |
| `CIR_ProcessOne(oppLineId, user, workFolder)` | Procesa un CIR **sin pasar por la cola**. Solo para pruebas y diagnóstico. |
| `CIR_DownloadFile(fileUniqueId, oppLineId, fileName, destFolder)` | Descarga una spec de `OpportunitiesSFDocs`. |
| `Specs_ExportFamilyParametersJson(famKey?)` | Catálogo familia × parámetro en JSON (tipos, valores de lista, unidades, conversiones). Entrada de `CirSpecParser`. |

**Cambio en `GetPendingCIR`:** ahora pide `ACCOUNTABLE_STATUS_ID = 'APPROVED'` (antes `DELIVERABLE_STATUS_ID =
'COMPLETED'`, que en los datos coincide) y **excluye los CIR que ya tienen cabecera** en `MAS_SPEC_CIR_HEADER`.
Mantiene la condición de `USER_TEXT` vacío: de los 58 CIR procesados con el flujo antiguo, 52 no tienen cabecera, y sin
esa condición volverían a salir. En TEST pasa de devolver 4 CIR a 1 (los otros 3 ya se importaron en las pruebas).
`PENDING_CIR` tiene un campo nuevo, `AccountableStatusId`.

## Resultados de un CIR (`CIR_PROCESS_RESULT.Outcome` → `CIR_PROCESS_QUEUE.STATUS`)

| Resultado | Cuándo | ¿Reintento? |
|---|---|---|
| `DONE` | Importado; `FORM_CIR` creado | — |
| `SKIPPED` | Ya tenía cabecera, ya no está aprobado o el proyecto está abandonado | No |
| `ERROR` | Sin fichero adjunto, fichero no encontrado en SharePoint, familia vacía o inexistente (E01/E02), documento ilegible (E06), no se puede elegir componente (E03–E05), error de importación | No. Corregir el CIR y volver a encolarlo con `CIR_RequestProcessing` |
| `RETRY` → `PENDING` | Fallo de descarga, error de la API, el modelo no devuelve extracción (E08), error de BD | Sí: espera 5 min; tras 3 intentos queda en `ERROR` |

- Con errores de extracción **no se importa nada**: sin familia, el importador no puede crear la cabecera. El motivo
  queda en `RESULT_MESSAGE`.
- Antes de llamar a la API se vuelve a comprobar que el CIR no tiene cabecera, por si dos procesos coinciden.
- Una fila que se queda en `PROCESSING` más de 30 min (proceso caído) se libera en la siguiente ejecución.
- Varios procesos pueden llamar a `CIR_ProcessQueue` a la vez: cada fila se reserva con `READPAST`.
- Tokens y coste se acumulan en la fila (`COST_USD`). Precios de Opus 5.5: 4 $/M de entrada, 20 $/M de salida,
  0,40 $/M de lectura de caché y 5 $/M de escritura de caché.

## Base de datos

Script: `Docs/CIR_PROCESS_QUEUE.sql` (se puede volver a ejecutar sin problema). Crea:

- **`CIR_PROCESS_QUEUE`**: una fila por petición. Un índice único filtrado impide dos peticiones activas del mismo CIR.
- **`TR_CIR_QUEUE_ON_APPROVAL`** en `TRA_PROJECTS_DELIVERABLES`. Solo actúa cuando el deliverable 10 de PCA_1 **pasa**
  a `APPROVED`, y solo si el CIR no tiene cabecera ni petición activa. Lleva `SET NOCOUNT ON` para no alterar el
  recuento de filas que ve la librería al aprobar.
- Al final, un `INSERT` comentado para encolar los CIR aprobados que siguen pendientes.

Aplicado en `SCPDPRDDB01_TEST/SRM` el 03/12/2026. Falta producción (al publicar el NuGet).

## Configuración

Variables de entorno **de sistema** en la máquina que ejecuta `CIR_ProcessQueue`, legibles solo por la cuenta del
proceso. Nunca en código, repositorio ni `appsettings` versionado.

| Variable | Para qué |
|---|---|
| `ANTHROPIC_API_KEY` | API de Claude (cuenta de servicio, espacio de trabajo dedicado) |
| `QG_GRAPH_TENANT_ID`, `QG_GRAPH_CLIENT_ID`, `QG_GRAPH_CLIENT_SECRET` | App de Entra para leer SharePoint. Basta `Sites.Selected` con lectura sobre GlobalProjectManagement |
| `QG_CIR_WORK_FOLDER` (opcional) | Carpeta de trabajo. Por defecto `%TEMP%\QualityGates_CIR`. Una subcarpeta por ejecución; se borran a los 7 días |

**Dependencias nuevas:** `Anthropic` 13.14.0 y `DocumentFormat.OpenXml` 3.3.0. `System.Text.Json` sube de 10.0.3 a
10.0.6, porque Anthropic la necesita. El prompt (`Cir/cir_extraction_prompt.md`) va incrustado en el ensamblado.

## Código de `Cir/`

- `CirSpecParser.cs`: lectura del documento (PDF e imágenes tal cual; DOCX/XLSX con OpenXML, incluidas las imágenes
  del DOCX), llamada a la API con salida JSON forzada por esquema, regla R7 (valores de lista, numéricos, conversión de
  unidades, textos de 50 caracteres como máximo) y construcción del JSON CIR. Es el código probado el 27/11/2026 con
  3 CIR reales (0,12–0,30 $ y 40–90 s por CIR, sin avisos de formato del importador).
- `CirGraph.cs`: token y biblioteca de Microsoft Graph.
- `cir_extraction_prompt.md`: instrucciones fijas para Claude (van en caché entre CIR).

## Cómo usarlo

**Servicio de la app** (por ejemplo un `BackgroundService` cada minuto):

```csharp
var r = await qg.CIR_ProcessQueue(maxItems: 5, userRequester: "System", cancellationToken: stoppingToken);
```

**MCP:** "procesa la cola de CIR aprobados". La herramienta debería:

1. listar con `GetPendingCIR` los aprobados sin procesar y encolarlos con `CIR_RequestProcessing` (si se pide);
2. llamar a `CIR_ProcessQueue` con un `maxItems` bajo (1–3), porque cada CIR tarda 40–90 s y la llamada al MCP tiene
   tiempo límite;
3. enseñar `CIR_GetQueue` (estado, mensaje y coste).

## Verificación en TEST

1. Aplicar `Docs/CIR_PROCESS_QUEUE.sql` en `SCPDPRDDB01_TEST/SRM`.
2. Aprobar en TEST un deliverable 10 de PCA_1 → debe aparecer una fila `APPROVAL` en `CIR_PROCESS_QUEUE`, y la
   aprobación tiene que seguir funcionando igual que antes.
3. Con las variables de entorno puestas: `CIR_ProcessQueue(maxItems: 1)` → fila `DONE` y `FORM_CIR` creado.
4. CIR de referencia (ya importados en TEST; para repetirlos hay que borrar sus filas de `MAS_SPEC_CIR_*` y su
   `FORM_CIR`):

| OppLineId | Familia | Fichero | Esperado |
|---|---|---|---|
| a09Tr00000jqGtBIAU | AC Filtering inductor | E4456A v1.docx | IN_RA_CUR 15.2/16/18.4 µH; aviso 204 µH frente a 16 µH |
| a09Tr00000jqHNpIAM | AC Filtering inductor | E4455A v1.docx | IN_RA_CUR 45.6/48/55.2 µH; LENGTH ≤ 70 mm |
| a09Tr00000lVHzBIAW | Sensing Coil | 3DCC03.pdf | PR_IND_N10 5700 µH; SENSIT ≥ 250000 mV/µT |

**Prueba de principio a fin en TEST (03/12/2026): correcta.**

- Script aplicado en `SCPDPRDDB01_TEST/SRM` (tabla, índices y trigger).
- Aprobación desde la app de TEST del CIR `a09Tr00000kUSvdIAG` (Valeo, Flyback Trafo 27W planar): la aprobación
  funciona igual y el trigger crea la fila `APPROVAL` en el mismo instante.
- `CIR_ProcessQueue(maxItems: 1)` desde un programa de prueba con esta rama: fila `DONE` en 70 s, 0,20 $; fichero
  elegido `Flyback.png`; 19 parámetros con valor, 11 avisos; cabecera y deliverable `FORM_CIR` (PCA_1 #20) creados.
