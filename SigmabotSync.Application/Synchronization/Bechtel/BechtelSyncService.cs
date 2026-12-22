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
    /// <summary>Ida Bechtel → SALFA. No reutiliza las reglas fijas de ProjectSync Codelco–SALFA.</summary>
    public sealed class BechtelSyncService
    {
        private readonly IMailTransmittalReadPort _mailRead;
        private readonly IAconexRegisterWritePort _registerWrite;
        private readonly IAconexRegisterDocumentContentPort _documentContent;
        private readonly IAconexRegisterSearchPort _registerSearch;
        private readonly IAconexRegisterMetadataPort _registerMetadata;
        private readonly ITransmittalSyncStatePort _state;

        public BechtelSyncService(
            IMailTransmittalReadPort mailRead,
            IAconexRegisterWritePort registerWrite,
            IAconexRegisterDocumentContentPort documentContent,
            IAconexRegisterSearchPort registerSearch,
            IAconexRegisterMetadataPort registerMetadata,
            ITransmittalSyncStatePort state)
        {
            _mailRead = mailRead ?? throw new ArgumentNullException(nameof(mailRead));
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
                SourceProjectId = request.BechtelProjectId,
                TargetProjectId = request.SalfaProjectId,
                SourceLabel = request.BechtelLabel,
                TargetLabel = request.SalfaLabel
            };

            string mailbox = string.IsNullOrWhiteSpace(request.BandejaOrigen) ? "inbox" : request.BandejaOrigen.Trim().ToLowerInvariant();
            result.Mailbox = mailbox;

            DateTime hastaUtc = DateTime.UtcNow;
            DateTime desdeUtc = hastaUtc.AddDays(-Math.Max(1, request.DiasLookback));

            SyncLog.Info(log, "Buscando transmittals Bechtel en " + mailbox + " de los últimos " + request.DiasLookback + " días.");

            var mails = await _mailRead.ListTransmittalsAsync(
                request.BaseUrl,
                request.BechtelProjectId,
                request.AuthorizationHeaderBase64,
                desdeUtc,
                hastaUtc,
                mailbox,
                request.CorrTypeIdOrigen,
                cancellationToken).ConfigureAwait(false);

            result.TotalMailsListados = mails.Count;
            result.TotalMails = mails.Count;
            if (mails.Count == 0)
            {
                SyncLog.Info(log, "No había transmittals Bechtel en ese rango.");
                return result;
            }

            SyncLog.Info(log, "Se van a revisar " + mails.Count + " transmittals.");

            string schemaXml = await _registerWrite.GetRegisterSchemaXmlAsync(
                request.BaseUrl,
                request.SalfaProjectId,
                request.AuthorizationHeaderBase64,
                request.IntegrationId,
                cancellationToken).ConfigureAwait(false);
            AconexRegisterSchemaSnapshot schema = AconexRegisterSchemaParser.ParseSnapshot(schemaXml);

            string campoBechtel = ResolveCampo(
                schema,
                request.CampoCodigoBechtel,
                "CdigoBechtel_singleLineText",
                "CodigoBechtel_singleLineText",
                "CdigoBechtel");
            string campoCliente = ResolveCampo(
                schema,
                request.CampoCodigoCliente,
                "CdigoCliente_singleLineText",
                "CodigoCliente_singleLineText",
                "CdigoCliente");

            if (string.IsNullOrWhiteSpace(campoBechtel))
            {
                result.Errors++;
                SyncLog.Info(log, "No se encontró en el schema SALFA el campo Código Bechtel. Configure CampoCodigoBechtel.");
                return result;
            }

            SyncLog.Info(log, "Código Bechtel se guardará en " + campoBechtel + ".");

            foreach (var mail in mails)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(mail.MailId))
                    continue;

                if (await _state.IsMailProcessedAsync(request.IdTrabajo, request.BechtelProjectId, mail.MailId, cancellationToken).ConfigureAwait(false))
                {
                    result.SkippedAlreadyProcessed++;
                    continue;
                }

                SyncLog.Info(log, "Procesando mail " + mail.MailNo + ": " + Truncate(mail.Subject ?? "", 100));

                try
                {
                    var detail = await _mailRead.GetTransmittalDetailAsync(
                        request.BaseUrl,
                        request.BechtelProjectId,
                        mail.MailId,
                        request.AuthorizationHeaderBase64,
                        cancellationToken).ConfigureAwait(false);

                    if (detail.Attachments == null || detail.Attachments.Count == 0)
                    {
                        SyncLog.Info(log, "Mail " + mail.MailNo + " sin adjuntos registrados.");
                        await _state.MarkMailProcessedAsync(request.IdTrabajo, request.BechtelProjectId, mail.MailId, cancellationToken).ConfigureAwait(false);
                        result.ProcessedMails++;
                        continue;
                    }

                    bool mailHadFailure = false;
                    bool mailHadPendingMap = false;
                    foreach (var attachment in detail.Attachments)
                    {
                        AttachmentOutcome outcome = await ProcessAttachmentAsync(
                            request, schema, campoBechtel, campoCliente, attachment, mail.MailNo, mail.MailId, result, log, cancellationToken)
                            .ConfigureAwait(false);

                        if (outcome == AttachmentOutcome.Failed)
                            mailHadFailure = true;
                        if (outcome == AttachmentOutcome.PendingHomologacion)
                            mailHadPendingMap = true;
                    }

                    if (mailHadFailure || mailHadPendingMap)
                    {
                        SyncLog.Info(log, "Mail " + mail.MailNo + " no se marca como procesado: hay documentos con error o sin homologación.");
                        continue;
                    }

                    await _state.MarkMailProcessedAsync(request.IdTrabajo, request.BechtelProjectId, mail.MailId, cancellationToken).ConfigureAwait(false);
                    result.ProcessedMails++;
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    SyncLog.Info(log, "No se pudo procesar el transmittal " + (mail.MailNo ?? mail.MailId) + ": " + ex.Message);
                }
            }

            return result;
        }

        private async Task<AttachmentOutcome> ProcessAttachmentAsync(
            BechtelSyncRunRequest request,
            AconexRegisterSchemaSnapshot schema,
            string campoBechtel,
            string campoCliente,
            TransmittalDocumentAttachment attachment,
            string mailNo,
            string mailId,
            TransmittalSyncProjectResult result,
            Action<string, int> log,
            CancellationToken cancellationToken)
        {
            if (attachment == null || string.IsNullOrWhiteSpace(attachment.DocumentNo))
            {
                result.Errors++;
                SyncLog.Info(log, "  El transmittal trae un adjunto sin número de documento.");
                return AttachmentOutcome.Failed;
            }

            string revision = string.IsNullOrWhiteSpace(attachment.Revision) ? "A" : attachment.Revision.Trim();
            string sourceDocumentId = FirstNonEmpty(attachment.DocumentId, attachment.RegisteredAs);

            if (await _state.IsSourceDocumentSyncedAsync(
                    request.IdTrabajo,
                    request.BechtelProjectId,
                    attachment.DocumentNo.Trim(),
                    revision,
                    attachment.VersionNumber ?? "",
                    sourceDocumentId,
                    cancellationToken).ConfigureAwait(false))
            {
                SyncLog.Debug(log, "  Ya sincronizado: " + attachment.DocumentNo + " rev " + revision);
                return AttachmentOutcome.Skipped;
            }

            if (string.IsNullOrWhiteSpace(sourceDocumentId))
            {
                result.Errors++;
                SyncLog.Info(log, "  " + attachment.DocumentNo + ": el transmittal no trae el id del documento en Bechtel.");
                return AttachmentOutcome.Failed;
            }

            Dictionary<string, string> origen = await LoadSourceHintsAsync(
                request, attachment, sourceDocumentId, revision, log, cancellationToken).ConfigureAwait(false);

            BechtelSalfaMapResult mapped = BechtelSalfaMapper.Map(origen, mailNo, campoBechtel, campoCliente);
            if (mapped.Omitido)
            {
                result.SkippedByStatus++;
                SyncLog.Info(log, "  Omitido " + attachment.DocumentNo + ": " + mapped.MotivoOmision);
                return AttachmentOutcome.PendingHomologacion;
            }

            AlignOptionalFields(schema, mapped.CamposDestino);

            DestinationHit existing = await FindSalfaDocumentAsync(
                request, campoBechtel, mapped.CodigoBechtel, log, cancellationToken).ConfigureAwait(false);
            if (existing.Failed)
            {
                result.Errors++;
                return AttachmentOutcome.Failed;
            }

            bool hasFile = !attachment.IsPlaceholder;
            string tempFile = null;
            try
            {
                if (hasFile)
                {
                    tempFile = Path.Combine(Path.GetTempPath(), "sigmabot_bechtel_" + Guid.NewGuid().ToString("N") + Path.GetExtension(attachment.FileName ?? ".bin"));
                    var download = await _documentContent.DownloadToFileAsync(
                        request.BaseUrl,
                        request.BechtelProjectId,
                        sourceDocumentId,
                        tempFile,
                        request.AuthorizationHeaderBase64,
                        cancellationToken).ConfigureAwait(false);

                    if (download.Status != AconexRegisterDocumentDownloadStatus.Saved || !File.Exists(tempFile))
                    {
                        result.Errors++;
                        SyncLog.Info(log, "  " + attachment.DocumentNo + ": no se pudo descargar el archivo desde Bechtel.");
                        return AttachmentOutcome.Failed;
                    }
                }

                string xml;
                string error;
                bool created;
                string destDocumentId;
                string destDocumentNo;

                if (existing.DocumentId == null)
                {
                    xml = BechtelRegisterXmlBuilder.BuildCreate(schema, mapped.CamposDestino, hasFile, out error);
                    if (string.IsNullOrWhiteSpace(xml))
                    {
                        result.Errors++;
                        SyncLog.Info(log, "  " + attachment.DocumentNo + ": " + error);
                        return AttachmentOutcome.Failed;
                    }

                    var response = await PostCreateAsync(request, xml, tempFile, attachment.FileName, hasFile, cancellationToken).ConfigureAwait(false);
                    if (response == null || !response.IsSuccessStatusCode)
                    {
                        result.Errors++;
                        SyncLog.Info(log, "  " + attachment.DocumentNo + ": no se pudo crear en SALFA. " + Truncate(response?.Body, 300));
                        return AttachmentOutcome.Failed;
                    }

                    destDocumentId = AconexRegisterResponseParser.ParseRegisterDocumentId(response.Body);
                    destDocumentNo = AconexRegisterResponseParser.ParseRegisterDocumentNumber(response.Body);
                    created = true;
                }
                else
                {
                    var cambios = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Revision"] = revision,
                        ["DocumentStatusId"] = mapped.CamposDestino.ContainsKey("DocumentStatusId") ? mapped.CamposDestino["DocumentStatusId"] : null,
                        ["RevisionDate"] = mapped.CamposDestino.ContainsKey("RevisionDate") ? mapped.CamposDestino["RevisionDate"] : null
                    };

                    xml = BechtelRegisterXmlBuilder.BuildSupersede(
                        schema, existing.Hints, cambios, revision, hasFile, out error);
                    if (string.IsNullOrWhiteSpace(xml))
                    {
                        result.Errors++;
                        SyncLog.Info(log, "  " + attachment.DocumentNo + ": " + error);
                        return AttachmentOutcome.Failed;
                    }

                    var response = await PostSupersedeAsync(
                        request, existing.DocumentId, xml, tempFile, attachment.FileName, hasFile, cancellationToken).ConfigureAwait(false);
                    if (response == null || !response.IsSuccessStatusCode)
                    {
                        result.Errors++;
                        SyncLog.Info(log, "  " + attachment.DocumentNo + ": no se pudo actualizar en SALFA. " + Truncate(response?.Body, 300));
                        return AttachmentOutcome.Failed;
                    }

                    destDocumentId = existing.DocumentId;
                    destDocumentNo = existing.DocumentNo;
                    created = false;
                }

                if (string.IsNullOrWhiteSpace(destDocumentId))
                {
                    result.Errors++;
                    SyncLog.Info(log, "  " + attachment.DocumentNo + ": SALFA no devolvió el id del documento.");
                    return AttachmentOutcome.Failed;
                }

                await _state.SaveLocalDocumentMappingAsync(
                    request.IdTrabajo, request.SalfaProjectId, mapped.CodigoBechtel, revision, destDocumentId, cancellationToken).ConfigureAwait(false);
                await _state.MarkSourceDocumentSyncedAsync(
                    request.IdTrabajo,
                    request.BechtelProjectId,
                    attachment.DocumentNo.Trim(),
                    revision,
                    attachment.VersionNumber ?? "",
                    sourceDocumentId,
                    request.SalfaProjectId,
                    destDocumentId,
                    destDocumentNo,
                    revision,
                    mailId,
                    cancellationToken).ConfigureAwait(false);

                if (hasFile)
                    result.FilesApplied++;
                else
                    result.PlaceholdersCreated++;

                SyncLog.Info(log, "  " + (created ? "Creado" : "Actualizado") + " " + attachment.DocumentNo
                    + " → SALFA " + (destDocumentNo ?? "?") + " rev " + revision);
                return AttachmentOutcome.Applied;
            }
            finally
            {
                TryDelete(tempFile);
            }
        }

        private async Task<Dictionary<string, string>> LoadSourceHintsAsync(
            BechtelSyncRunRequest request,
            TransmittalDocumentAttachment attachment,
            string sourceDocumentId,
            string revision,
            Action<string, int> log,
            CancellationToken cancellationToken)
        {
            var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Put(hints, "DocumentNumber", attachment.DocumentNo);
            Put(hints, "Title", attachment.Title);
            Put(hints, "Revision", revision);
            Put(hints, "Status", attachment.Status);
            Put(hints, "RevisionDate", attachment.RevisionDate);

            string metadataXml = await _registerMetadata.GetRegisterMetadataXmlAsync(
                request.BaseUrl,
                request.BechtelProjectId,
                sourceDocumentId,
                request.AuthorizationHeaderBase64,
                cancellationToken).ConfigureAwait(false);
            MergeMetadataXml(hints, metadataXml);

            var returnFields = BuildSourceReturnFields(request.CamposConsultaOrigen);
            var search = await _registerSearch.SearchRegisterPageAsync(
                request.BaseUrl,
                request.BechtelProjectId,
                request.OrgId ?? "",
                request.UserId ?? "",
                request.AuthorizationHeaderBase64,
                returnFields,
                25,
                1,
                throwIfNotSuccess: false,
                cancellationToken,
                filterDocumentNo: attachment.DocumentNo.Trim(),
                filterRevision: revision).ConfigureAwait(false);

            if (search != null && (!search.IsHttpSuccess || search.HasAconexError))
            {
                search = await _registerSearch.SearchRegisterPageAsync(
                    request.BaseUrl,
                    request.BechtelProjectId,
                    request.OrgId ?? "",
                    request.UserId ?? "",
                    request.AuthorizationHeaderBase64,
                    CoreSourceReturnFields(),
                    25,
                    1,
                    throwIfNotSuccess: false,
                    cancellationToken,
                    filterDocumentNo: attachment.DocumentNo.Trim(),
                    filterRevision: revision).ConfigureAwait(false);
            }

            Searchresult match = search?.Page?.searchResults?.FirstOrDefault();
            if (match != null)
                MergeSearchResult(hints, match);
            else
                SyncLog.Debug(log, "  Register Bechtel sin resultado search para " + attachment.DocumentNo);

            return hints;
        }

        private async Task<DestinationHit> FindSalfaDocumentAsync(
            BechtelSyncRunRequest request,
            string campoBechtel,
            string codigoBechtel,
            Action<string, int> log,
            CancellationToken cancellationToken)
        {
            string escaped = (codigoBechtel ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
            string query = campoBechtel + ":\"" + escaped + "\"";
            var returnFields = new List<string>
            {
                "docno", "title", "revision", "revisiondate", "doctype", "statusid", "author", "comments", "confidential",
                campoBechtel
            };

            var search = await _registerSearch.SearchRegisterPageAsync(
                request.BaseUrl,
                request.SalfaProjectId,
                request.OrgId ?? "",
                request.UserId ?? "",
                request.AuthorizationHeaderBase64,
                returnFields,
                25,
                1,
                throwIfNotSuccess: false,
                cancellationToken,
                searchQuery: query).ConfigureAwait(false);

            if (search == null || !search.IsHttpSuccess || search.HasAconexError)
            {
                SyncLog.Info(log, "  No se pudo buscar en SALFA por " + campoBechtel + "=" + codigoBechtel + ".");
                return DestinationHit.Fail();
            }

            Searchresult match = search.Page?.searchResults?.FirstOrDefault();
            if (match == null)
                return DestinationHit.Missing();

            var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            MergeSearchResult(hints, match);
            Put(hints, "DocumentNumber", match.DocumentNumber);
            Put(hints, "Title", match.Title);
            Put(hints, "Revision", match.Revision);

            string documentId = match.Id > 0 ? match.Id.ToString(CultureInfo.InvariantCulture) : null;
            if (!string.IsNullOrWhiteSpace(documentId))
            {
                string metadataXml = await _registerMetadata.GetRegisterMetadataXmlAsync(
                    request.BaseUrl,
                    request.SalfaProjectId,
                    documentId,
                    request.AuthorizationHeaderBase64,
                    cancellationToken).ConfigureAwait(false);
                MergeMetadataXml(hints, metadataXml);
            }

            return new DestinationHit
            {
                DocumentId = documentId,
                DocumentNo = match.DocumentNumber,
                Hints = hints
            };
        }

        private async Task<AconexRawHttpResponse> PostCreateAsync(
            BechtelSyncRunRequest request,
            string xml,
            string filePath,
            string fileName,
            bool hasFile,
            CancellationToken cancellationToken)
        {
            string boundary = AconexRegisterMultipart.CreateBoundary();
            if (hasFile)
            {
                return await _registerWrite.PostRegisterDocumentWithFileAsync(
                    request.BaseUrl, request.SalfaProjectId, request.AuthorizationHeaderBase64, request.IntegrationId,
                    xml, filePath, fileName ?? "documento.bin", boundary, cancellationToken).ConfigureAwait(false);
            }

            string body = AconexRegisterMultipart.BuildRegisterBodyXmlOnly(xml, boundary);
            return await _registerWrite.PostRegisterDocumentAsync(
                request.BaseUrl, request.SalfaProjectId, request.AuthorizationHeaderBase64, request.IntegrationId,
                body, boundary, cancellationToken).ConfigureAwait(false);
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
                    request.BaseUrl, request.SalfaProjectId, documentId, request.AuthorizationHeaderBase64, request.IntegrationId,
                    xml, filePath, fileName ?? "documento.bin", boundary, cancellationToken).ConfigureAwait(false);
            }

            return await _registerWrite.PostSupersedeDocumentAsync(
                request.BaseUrl, request.SalfaProjectId, documentId, request.AuthorizationHeaderBase64, request.IntegrationId,
                AconexRegisterMultipart.BuildRegisterBodyXmlOnly(xml, boundary), boundary, cancellationToken).ConfigureAwait(false);
        }

        private static void AlignOptionalFields(AconexRegisterSchemaSnapshot schema, IDictionary<string, string> campos)
        {
            RenameIfPresent(schema, campos, "Emisor_singleSelect", "Emisororigen_singleSelect", "Emisor");
            RenameIfPresent(schema, campos, "EstadoControlAsBuilt_singleSelect", "EstadoDeControlAsBuilt_singleSelect", "EstadoControlAsbuilt_singleSelect");
            RenameIfPresent(schema, campos, "comments", "Description_multiLineText", "NotasAdicionales_multiLineText");
        }

        private static void RenameIfPresent(
            AconexRegisterSchemaSnapshot schema,
            IDictionary<string, string> campos,
            string current,
            params string[] alternatives)
        {
            if (campos == null || !campos.TryGetValue(current, out string value) || string.IsNullOrWhiteSpace(value))
                return;

            string found = BechtelRegisterXmlBuilder.FindSchemaIdentifier(schema, new[] { current }.Concat(alternatives).ToArray());
            if (string.IsNullOrWhiteSpace(found) || string.Equals(found, current, StringComparison.OrdinalIgnoreCase))
                return;

            campos.Remove(current);
            campos[found] = value;
        }

        private static string ResolveCampo(AconexRegisterSchemaSnapshot schema, string configured, params string[] fallbacks)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured))
                candidates.Add(configured.Trim());
            candidates.AddRange(fallbacks);
            return BechtelRegisterXmlBuilder.FindSchemaIdentifier(schema, candidates.ToArray());
        }

        private static IReadOnlyList<string> BuildSourceReturnFields(string extra)
        {
            var fields = new List<string>(CoreSourceReturnFields());
            if (!string.IsNullOrWhiteSpace(extra))
            {
                foreach (string part in extra.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string field = part.Trim();
                    if (field.Length > 0 && !fields.Contains(field, StringComparer.OrdinalIgnoreCase))
                        fields.Add(field);
                }
            }
            return fields;
        }

        private static IReadOnlyList<string> CoreSourceReturnFields()
        {
            return new[]
            {
                "docno", "title", "revision", "revisiondate", "doctype", "statusid", "discipline",
                "author", "comments", "confidential", "versionnumber"
            };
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
                    if (node.HasChildNodes && node.ChildNodes.Count == 1 && node.FirstChild.NodeType == XmlNodeType.Text)
                        Put(hints, node.LocalName, node.InnerText);
                    else if (!node.HasChildNodes)
                        Put(hints, node.LocalName, node.InnerText);
                }
            }
            catch
            {
                // La búsqueda del registro completa los campos si el XML no se puede leer.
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

            if (match.ExtensionData != null)
            {
                foreach (var kv in match.ExtensionData)
                {
                    if (kv.Value != null)
                        Put(hints, kv.Key, kv.Value.ToString());
                }
            }
        }

        private static void Put(IDictionary<string, string> hints, string key, string value)
        {
            if (hints == null || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                return;
            hints[key.Trim()] = value.Trim();
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null)
                return null;
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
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

        private sealed class DestinationHit
        {
            public bool Failed { get; set; }
            public string DocumentId { get; set; }
            public string DocumentNo { get; set; }
            public IReadOnlyDictionary<string, string> Hints { get; set; }

            public static DestinationHit Fail() => new DestinationHit { Failed = true };
            public static DestinationHit Missing() => new DestinationHit();
        }
    }
}
