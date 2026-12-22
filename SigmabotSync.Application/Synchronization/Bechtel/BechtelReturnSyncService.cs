using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using SigmabotSync.Application.Common;
using SigmabotSync.Application.FileExtraction;
using SigmabotSync.Domain.Models.Extraction;
using SigmabotSync.Domain.Models.Synchronization;
using SigmabotSync.Domain.Ports;

namespace SigmabotSync.Application.Synchronization.Bechtel
{
    /// <summary>Vuelta SALFA → Bechtel disparada por workflows completados de SALFA.</summary>
    public sealed class BechtelReturnSyncService
    {
        private readonly IWorkflowReadPort _workflowRead;
        private readonly IAconexRegisterWritePort _registerWrite;
        private readonly IAconexRegisterDocumentContentPort _documentContent;
        private readonly IAconexRegisterSearchPort _registerSearch;
        private readonly IAconexRegisterMetadataPort _registerMetadata;
        private readonly ITransmittalSyncStatePort _state;

        public BechtelReturnSyncService(
            IWorkflowReadPort workflowRead,
            IAconexRegisterWritePort registerWrite,
            IAconexRegisterDocumentContentPort documentContent,
            IAconexRegisterSearchPort registerSearch,
            IAconexRegisterMetadataPort registerMetadata,
            ITransmittalSyncStatePort state)
        {
            _workflowRead = workflowRead ?? throw new ArgumentNullException(nameof(workflowRead));
            _registerWrite = registerWrite ?? throw new ArgumentNullException(nameof(registerWrite));
            _documentContent = documentContent ?? throw new ArgumentNullException(nameof(documentContent));
            _registerSearch = registerSearch ?? throw new ArgumentNullException(nameof(registerSearch));
            _registerMetadata = registerMetadata ?? throw new ArgumentNullException(nameof(registerMetadata));
            _state = state ?? throw new ArgumentNullException(nameof(state));
        }

        public async Task<TransmittalSyncProjectResult> RunAsync(
            BechtelSyncRunRequest request,
            Action<string, int> log,
            CancellationToken cancellationToken = default)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            var result = new TransmittalSyncProjectResult
            {
                SourceProjectId = request.SalfaProjectId,
                TargetProjectId = request.BechtelProjectId,
                SourceLabel = request.SalfaLabel,
                TargetLabel = request.BechtelLabel,
                Mailbox = "workflow"
            };

            DateTime hastaUtc = DateTime.UtcNow;
            DateTime desdeUtc = hastaUtc.AddDays(-Math.Max(1, request.DiasLookback));

            SyncLog.Info(log, "Buscando workflows completados de SALFA de los últimos " + request.DiasLookback + " días.");

            IReadOnlyList<WorkflowDocumentItem> items;
            try
            {
                items = await _workflowRead.ListCompletedDocumentsAsync(
                    request.BaseUrl,
                    request.SalfaProjectId,
                    request.AuthorizationHeaderBase64,
                    desdeUtc,
                    hastaUtc,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result.Errors++;
                SyncLog.Info(log, "No se pudieron leer los workflows de SALFA: " + ex.Message);
                return result;
            }

            result.TotalMailsListados = items.Count;
            result.TotalMails = items.Select(i => i.WorkflowId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (items.Count == 0)
            {
                SyncLog.Info(log, "No había workflows SALFA completados en ese rango.");
                return result;
            }

            SyncLog.Info(log, "Se van a revisar " + items.Count + " documento(s) de workflows completados.");

            string schemaXml = await _registerWrite.GetRegisterSchemaXmlAsync(
                request.BaseUrl,
                request.BechtelProjectId,
                request.AuthorizationHeaderBase64,
                request.IntegrationId,
                cancellationToken).ConfigureAwait(false);
            AconexRegisterSchemaSnapshot schema = AconexRegisterSchemaParser.ParseSnapshot(schemaXml);

            string salfaSchemaXml = await _registerWrite.GetRegisterSchemaXmlAsync(
                request.BaseUrl,
                request.SalfaProjectId,
                request.AuthorizationHeaderBase64,
                request.IntegrationId,
                cancellationToken).ConfigureAwait(false);
            AconexRegisterSchemaSnapshot salfaSchema = AconexRegisterSchemaParser.ParseSnapshot(salfaSchemaXml);
            string campoBechtel = ResolveCampo(
                salfaSchema,
                request.CampoCodigoBechtel,
                "CdigoBechtel_singleLineText",
                "CodigoBechtel_singleLineText",
                "CdigoBechtel");

            if (string.IsNullOrWhiteSpace(campoBechtel))
            {
                result.Errors++;
                SyncLog.Info(log, "No se encontró en el schema SALFA el campo Código Bechtel. Configure CampoCodigoBechtel.");
                return result;
            }

            var porWorkflow = items
                .GroupBy(i => i.WorkflowId ?? i.WorkflowNumber ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var grupo in porWorkflow)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string workflowId = grupo.Key;
                if (string.IsNullOrWhiteSpace(workflowId))
                    continue;

                if (await _state.IsMailProcessedAsync(request.IdTrabajo, request.SalfaProjectId, workflowId, cancellationToken).ConfigureAwait(false))
                {
                    result.SkippedAlreadyProcessed++;
                    continue;
                }

                WorkflowDocumentItem first = grupo.First();
                SyncLog.Info(log, "Procesando workflow " + (first.WorkflowNumber ?? workflowId) + ": " + Truncate(first.WorkflowName ?? "", 100));

                bool hadFailure = false;
                bool hadPending = false;
                foreach (WorkflowDocumentItem item in grupo)
                {
                    AttachmentOutcome outcome = await ProcessDocumentAsync(
                        request, schema, campoBechtel, item, result, log, cancellationToken).ConfigureAwait(false);
                    if (outcome == AttachmentOutcome.Failed)
                        hadFailure = true;
                    if (outcome == AttachmentOutcome.PendingHomologacion)
                        hadPending = true;
                }

                if (hadFailure || hadPending)
                {
                    SyncLog.Info(log, "Workflow " + (first.WorkflowNumber ?? workflowId) + " no se marca como procesado: hay documentos con error o sin homologación.");
                    continue;
                }

                await _state.MarkMailProcessedAsync(request.IdTrabajo, request.SalfaProjectId, workflowId, cancellationToken).ConfigureAwait(false);
                result.ProcessedMails++;
            }

            return result;
        }

        private async Task<AttachmentOutcome> ProcessDocumentAsync(
            BechtelSyncRunRequest request,
            AconexRegisterSchemaSnapshot schema,
            string campoBechtel,
            WorkflowDocumentItem item,
            TransmittalSyncProjectResult result,
            Action<string, int> log,
            CancellationToken cancellationToken)
        {
            string revision = string.IsNullOrWhiteSpace(item.DocumentRevision) ? "A" : item.DocumentRevision.Trim();
            RegisterHit salfa = await FindRegisterDocumentAsync(
                request, request.SalfaProjectId, item.DocumentNumber, revision, campoBechtel, log, cancellationToken).ConfigureAwait(false);
            if (salfa.Failed)
            {
                result.Errors++;
                return AttachmentOutcome.Failed;
            }
            if (salfa.DocumentId == null)
            {
                result.Errors++;
                SyncLog.Info(log, "  " + item.DocumentNumber + ": no está en el registro SALFA.");
                return AttachmentOutcome.Failed;
            }

            string codigoBechtel = FirstHint(salfa.Hints, campoBechtel, "CdigoBechtel_singleLineText", "CodigoBechtel_singleLineText", "Código Bechtel");
            if (string.IsNullOrWhiteSpace(codigoBechtel))
            {
                result.SkippedByStatus++;
                SyncLog.Info(log, "  Omitido " + item.DocumentNumber + ": no tiene Código Bechtel.");
                return AttachmentOutcome.Skipped;
            }

            string estatusSalfa = FirstHint(salfa.Hints, "Status", "DocumentStatus", "statusid", "DocumentStatusId");
            if (!SalfaBechtelMapper.StatusPermitido(estatusSalfa, request.IdEstatusDocumentoDestino))
            {
                result.SkippedByStatus++;
                SyncLog.Info(log, "  Omitido " + item.DocumentNumber + ": estatus SALFA «" + (estatusSalfa ?? "") + "» fuera de la lista permitida.");
                return AttachmentOutcome.Skipped;
            }

            if (await _state.IsSourceDocumentSyncedAsync(
                    request.IdTrabajo,
                    request.SalfaProjectId,
                    item.DocumentNumber.Trim(),
                    revision,
                    item.DocumentVersion ?? "",
                    salfa.DocumentId,
                    cancellationToken).ConfigureAwait(false))
            {
                SyncLog.Debug(log, "  Ya sincronizado: " + item.DocumentNumber + " rev " + revision);
                return AttachmentOutcome.Skipped;
            }

            RegisterHit bechtel = await FindRegisterDocumentAsync(
                request, request.BechtelProjectId, codigoBechtel, null, null, log, cancellationToken).ConfigureAwait(false);
            if (bechtel.Failed)
            {
                result.Errors++;
                return AttachmentOutcome.Failed;
            }
            if (bechtel.DocumentId == null)
            {
                result.Errors++;
                SyncLog.Info(log, "  " + item.DocumentNumber + ": no está en Bechtel el documento " + codigoBechtel + ".");
                return AttachmentOutcome.Failed;
            }

            string estatusBechtelActual = FirstHint(bechtel.Hints, "Status", "DocumentStatus", "statusid", "DocumentStatusId");
            if (!SalfaBechtelMapper.TryResolveEstatusBechtel(estatusSalfa, estatusBechtelActual, out string estatusBechtel, out string motivoEstatus))
            {
                result.SkippedByStatus++;
                SyncLog.Info(log, "  Omitido " + item.DocumentNumber + ": " + motivoEstatus);
                return AttachmentOutcome.PendingHomologacion;
            }

            string revisionDate = FirstHint(salfa.Hints, "RevisionDate", "revisiondate")
                ?? DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            bool hasFile = !string.IsNullOrWhiteSpace(item.FileName);
            string tempFile = null;
            try
            {
                if (hasFile)
                {
                    tempFile = Path.Combine(Path.GetTempPath(), "sigmabot_bechtel_vuelta_" + Guid.NewGuid().ToString("N") + Path.GetExtension(item.FileName));
                    var download = await _documentContent.DownloadToFileAsync(
                        request.BaseUrl,
                        request.SalfaProjectId,
                        salfa.DocumentId,
                        tempFile,
                        request.AuthorizationHeaderBase64,
                        cancellationToken).ConfigureAwait(false);

                    if (download.Status != AconexRegisterDocumentDownloadStatus.Saved || !File.Exists(tempFile))
                    {
                        hasFile = false;
                        TryDelete(tempFile);
                        tempFile = null;
                        SyncLog.Info(log, "  " + item.DocumentNumber + ": no se pudo descargar el archivo SALFA; se publica la revisión sin archivo.");
                    }
                }

                var cambios = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Revision"] = revision,
                    ["DocumentStatusId"] = estatusBechtel,
                    ["RevisionDate"] = revisionDate
                };

                string xml = BechtelRegisterXmlBuilder.BuildSupersede(
                    schema, bechtel.Hints, cambios, revision, hasFile, out string error);
                if (string.IsNullOrWhiteSpace(xml))
                {
                    result.Errors++;
                    SyncLog.Info(log, "  " + item.DocumentNumber + ": " + error);
                    return AttachmentOutcome.Failed;
                }

                var response = await PostSupersedeAsync(
                    request, bechtel.DocumentId, xml, tempFile, item.FileName, hasFile, cancellationToken).ConfigureAwait(false);
                if (response == null || !response.IsSuccessStatusCode)
                {
                    result.Errors++;
                    SyncLog.Info(log, "  " + item.DocumentNumber + ": no se pudo actualizar en Bechtel. " + Truncate(response?.Body, 300));
                    return AttachmentOutcome.Failed;
                }

                await _state.SaveLocalDocumentMappingAsync(
                    request.IdTrabajo, request.BechtelProjectId, codigoBechtel, revision, bechtel.DocumentId, cancellationToken).ConfigureAwait(false);
                await _state.MarkSourceDocumentSyncedAsync(
                    request.IdTrabajo,
                    request.SalfaProjectId,
                    item.DocumentNumber.Trim(),
                    revision,
                    item.DocumentVersion ?? "",
                    salfa.DocumentId,
                    request.BechtelProjectId,
                    bechtel.DocumentId,
                    codigoBechtel,
                    revision,
                    item.WorkflowId,
                    cancellationToken).ConfigureAwait(false);

                if (hasFile)
                    result.FilesApplied++;
                else
                    result.PlaceholdersCreated++;

                SyncLog.Info(log, "  Actualizado SALFA " + item.DocumentNumber + " → Bechtel " + codigoBechtel
                    + " rev " + revision + " estatus " + estatusBechtel);
                return AttachmentOutcome.Applied;
            }
            finally
            {
                TryDelete(tempFile);
            }
        }

        private async Task<RegisterHit> FindRegisterDocumentAsync(
            BechtelSyncRunRequest request,
            string projectId,
            string documentNo,
            string revision,
            string extraField,
            Action<string, int> log,
            CancellationToken cancellationToken)
        {
            var returnFields = new List<string>
            {
                "docno", "title", "revision", "revisiondate", "doctype", "statusid", "author", "comments", "confidential", "versionnumber"
            };
            if (!string.IsNullOrWhiteSpace(extraField))
                returnFields.Add(extraField);

            var search = await _registerSearch.SearchRegisterPageAsync(
                request.BaseUrl,
                projectId,
                request.OrgId ?? "",
                request.UserId ?? "",
                request.AuthorizationHeaderBase64,
                returnFields,
                25,
                1,
                throwIfNotSuccess: false,
                cancellationToken,
                filterDocumentNo: documentNo,
                filterRevision: revision).ConfigureAwait(false);

            if (search == null || !search.IsHttpSuccess || search.HasAconexError)
            {
                SyncLog.Info(log, "  No se pudo buscar " + documentNo + " en el proyecto " + projectId + ".");
                return RegisterHit.Fail();
            }

            Searchresult match = search.Page?.searchResults?.FirstOrDefault();
            if (match == null)
                return RegisterHit.Missing();

            var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            MergeSearchResult(hints, match);
            string documentId = match.Id > 0 ? match.Id.ToString(CultureInfo.InvariantCulture) : null;
            if (!string.IsNullOrWhiteSpace(documentId))
            {
                string metadataXml = await _registerMetadata.GetRegisterMetadataXmlAsync(
                    request.BaseUrl,
                    projectId,
                    documentId,
                    request.AuthorizationHeaderBase64,
                    cancellationToken).ConfigureAwait(false);
                MergeMetadataXml(hints, metadataXml);
            }

            return new RegisterHit
            {
                DocumentId = documentId,
                DocumentNo = match.DocumentNumber,
                Hints = hints
            };
        }

        private async Task<AconexRawHttpResponse> PostSupersedeAsync(
            BechtelSyncRunRequest request,
            string documentId,
            string xml,
            string filePath,
            string fileName,
            bool hasFile,
            CancellationToken cancellationToken)
        {
            string boundary = AconexRegisterMultipart.CreateBoundary();
            if (hasFile)
            {
                return await _registerWrite.PostSupersedeDocumentWithFileAsync(
                    request.BaseUrl, request.BechtelProjectId, documentId, request.AuthorizationHeaderBase64, request.IntegrationId,
                    xml, filePath, fileName ?? "documento.bin", boundary, cancellationToken).ConfigureAwait(false);
            }

            return await _registerWrite.PostSupersedeDocumentAsync(
                request.BaseUrl, request.BechtelProjectId, documentId, request.AuthorizationHeaderBase64, request.IntegrationId,
                AconexRegisterMultipart.BuildRegisterBodyXmlOnly(xml, boundary), boundary, cancellationToken).ConfigureAwait(false);
        }

        private static string ResolveCampo(AconexRegisterSchemaSnapshot schema, string configured, params string[] fallbacks)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured))
                candidates.Add(configured.Trim());
            candidates.AddRange(fallbacks);
            return BechtelRegisterXmlBuilder.FindSchemaIdentifier(schema, candidates.ToArray());
        }

        private static void MergeMetadataXml(IDictionary<string, string> hints, string xml)
        {
            if (hints == null || string.IsNullOrWhiteSpace(xml))
                return;

            try
            {
                var doc = new XmlDocument();
                doc.LoadXml(xml.Replace("\u0003", ""));
                if (doc.DocumentElement == null)
                    return;

                foreach (XmlNode node in doc.DocumentElement.ChildNodes)
                {
                    if (node == null || node.NodeType != XmlNodeType.Element)
                        continue;
                    Put(hints, node.LocalName, node.InnerText);
                }
            }
            catch
            {
            }
        }

        private static void MergeSearchResult(IDictionary<string, string> hints, Searchresult match)
        {
            if (hints == null || match == null)
                return;

            Put(hints, "DocumentNumber", match.DocumentNumber);
            Put(hints, "Title", match.Title);
            Put(hints, "Revision", match.Revision);
            Put(hints, "RevisionDate", match.GetDynamicValue("revisiondate") ?? match.GetDynamicValue("revisionDate"));
            Put(hints, "DocumentType", match.GetDynamicValue("doctype") ?? match.GetDynamicValue("documentType"));
            Put(hints, "Status", match.GetDynamicValue("statusid") ?? match.GetDynamicValue("documentStatus"));
            Put(hints, "Discipline", match.GetDynamicValue("discipline"));
            Put(hints, "Author", match.GetDynamicValue("author"));
            Put(hints, "Comments", match.GetDynamicValue("comments"));
            Put(hints, "Confidential", match.GetDynamicValue("confidential"));

            if (match.ProjectFields != null)
            {
                foreach (var field in match.ProjectFields)
                {
                    if (field == null)
                        continue;
                    Put(hints, field.Name, field.Value);
                }
            }
        }

        private static string FirstHint(IReadOnlyDictionary<string, string> hints, params string[] keys)
        {
            if (hints == null || keys == null)
                return null;
            foreach (string key in keys)
            {
                if (!string.IsNullOrWhiteSpace(key) && hints.TryGetValue(key, out string value) && !string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        private static void Put(IDictionary<string, string> hints, string key, string value)
        {
            if (hints == null || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                return;
            hints[key.Trim()] = value.Trim();
        }

        private static string Truncate(string value, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= max)
                return value ?? "";
            return value.Substring(0, max);
        }

        private static void TryDelete(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private enum AttachmentOutcome
        {
            Applied,
            Skipped,
            PendingHomologacion,
            Failed
        }

        private sealed class RegisterHit
        {
            public bool Failed { get; set; }
            public string DocumentId { get; set; }
            public string DocumentNo { get; set; }
            public IReadOnlyDictionary<string, string> Hints { get; set; }

            public static RegisterHit Fail() => new RegisterHit { Failed = true };
            public static RegisterHit Missing() => new RegisterHit();
        }
    }
}
