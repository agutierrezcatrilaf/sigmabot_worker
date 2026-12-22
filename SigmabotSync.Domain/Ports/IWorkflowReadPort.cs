using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SigmabotSync.Domain.Models.Synchronization;

namespace SigmabotSync.Domain.Ports
{
    public interface IWorkflowReadPort
    {
        /// <summary>
        /// Lista documentos de workflows completados del proyecto.
        /// Un mismo documento puede venir en varios pasos; el adaptador lo deja una sola vez por workflow, número y revisión.
        /// </summary>
        Task<IReadOnlyList<WorkflowDocumentItem>> ListCompletedDocumentsAsync(
            string baseUrl,
            string projectId,
            string authorizationHeaderBase64,
            DateTime updatedAfterUtc,
            DateTime updatedBeforeUtc,
            CancellationToken cancellationToken = default);
    }
}
