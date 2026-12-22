namespace SigmabotSync.Domain.Models.Synchronization
{
    /// <summary>Documento incluido en un flujo de trabajo Aconex.</summary>
    public sealed class WorkflowDocumentItem
    {
        public string WorkflowId { get; set; }
        public string WorkflowNumber { get; set; }
        public string WorkflowName { get; set; }
        public string WorkflowStatus { get; set; }
        public string DocumentNumber { get; set; }
        public string DocumentTitle { get; set; }
        public string DocumentRevision { get; set; }
        public string DocumentTrackingId { get; set; }
        public string DocumentVersion { get; set; }
        public string FileName { get; set; }
        public string DateCompleted { get; set; }
    }
}
