using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using SigmabotSync.Domain.Models.Synchronization;
using SigmabotSync.Domain.Ports;

namespace SigmabotSync.Infrastructure.External
{
    /// <summary>Lista workflows completados y los documentos asociados.</summary>
    public sealed class AconexWorkflowAdapter : IWorkflowReadPort
    {
        private const string WorkflowAccept = "application/vnd.aconex.workflow.v1+xml";
        private const int PageSize = 100;

        private readonly IAconexHttpGetPort _httpGet;

        public AconexWorkflowAdapter(IAconexHttpGetPort httpGet)
        {
            _httpGet = httpGet ?? throw new ArgumentNullException(nameof(httpGet));
        }

        public async Task<IReadOnlyList<WorkflowDocumentItem>> ListCompletedDocumentsAsync(
            string baseUrl,
            string projectId,
            string authorizationHeaderBase64,
            DateTime updatedAfterUtc,
            DateTime updatedBeforeUtc,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(projectId))
                throw new ArgumentException("projectId requerido.", nameof(projectId));

            string root = string.IsNullOrWhiteSpace(baseUrl) ? "https://us1.aconex.com" : baseUrl.TrimEnd('/');
            string after = updatedAfterUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            string before = updatedBeforeUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            var unique = new Dictionary<string, WorkflowDocumentItem>(StringComparer.OrdinalIgnoreCase);
            long totalPages = 1;

            for (long page = 1; page <= totalPages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string url = root + "/api/projects/" + projectId.Trim()
                    + "/workflows/complete?updated_after=" + Uri.EscapeDataString(after)
                    + "&updated_before=" + Uri.EscapeDataString(before)
                    + "&page_size=" + PageSize
                    + "&page_number=" + page;

                string xml = await _httpGet.GetStringAsync(new AconexHttpGetRequest
                {
                    Url = url,
                    AuthorizationHeaderBase64 = authorizationHeaderBase64,
                    Accept = WorkflowAccept
                }, cancellationToken).ConfigureAwait(false);

                var doc = new XmlDocument();
                doc.LoadXml((xml ?? "").Replace("\u0003", ""));
                XmlElement rootNode = doc.DocumentElement;
                if (rootNode == null)
                    break;

                if (page == 1)
                {
                    long parsedPages;
                    if (long.TryParse(rootNode.GetAttribute("TotalPages"), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPages) && parsedPages > 0)
                        totalPages = parsedPages;
                }

                XmlNodeList workflows = rootNode.SelectNodes(".//*[local-name()='Workflow']");
                if (workflows == null)
                    continue;

                foreach (XmlNode node in workflows)
                {
                    WorkflowDocumentItem item = ParseItem(node);
                    if (item == null || string.IsNullOrWhiteSpace(item.DocumentNumber))
                        continue;

                    string key = (item.WorkflowId ?? "") + "|" + item.DocumentNumber.Trim() + "|" + (item.DocumentRevision ?? "");
                    unique[key] = item;
                }
            }

            return new List<WorkflowDocumentItem>(unique.Values);
        }

        private static WorkflowDocumentItem ParseItem(XmlNode node)
        {
            if (node == null)
                return null;

            var item = new WorkflowDocumentItem
            {
                WorkflowId = node.Attributes?["WorkflowId"]?.Value,
                WorkflowNumber = Child(node, "WorkflowNumber"),
                WorkflowName = Child(node, "WorkflowName"),
                WorkflowStatus = Child(node, "WorkflowStatus"),
                DocumentNumber = Child(node, "DocumentNumber"),
                DocumentTitle = Child(node, "DocumentTitle"),
                DocumentRevision = Child(node, "DocumentRevision"),
                DocumentTrackingId = Child(node, "DocumentTrackingId"),
                DocumentVersion = Child(node, "DocumentVersion"),
                FileName = Child(node, "FileName"),
                DateCompleted = Child(node, "DateCompleted")
            };

            if (string.IsNullOrWhiteSpace(item.WorkflowId))
                item.WorkflowId = item.WorkflowNumber;

            return item;
        }

        private static string Child(XmlNode node, string name)
        {
            XmlNode child = node.SelectSingleNode("./*[local-name()='" + name + "']");
            return child == null ? null : (child.InnerText ?? "").Trim();
        }
    }
}
