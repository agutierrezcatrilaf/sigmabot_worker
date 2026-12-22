namespace SigmabotSync.Application.Synchronization.Bechtel
{
    public sealed class BechtelSyncRunRequest
    {
        public int IdTrabajo { get; set; }
        public string BaseUrl { get; set; }
        public string AuthorizationHeaderBase64 { get; set; }
        public string IntegrationId { get; set; }
        public string OrgId { get; set; }
        public string UserId { get; set; }
        public int DiasLookback { get; set; } = 30;
        public string BechtelProjectId { get; set; }
        public string BechtelLabel { get; set; }
        public string SalfaProjectId { get; set; }
        public string SalfaLabel { get; set; }
        public string BandejaOrigen { get; set; }
        public int CorrTypeIdOrigen { get; set; }
        public string CampoCodigoBechtel { get; set; }
        public string CampoCodigoCliente { get; set; }
        public string CamposConsultaOrigen { get; set; }
        /// <summary>Vuelta: allowlist de estatus SALFA. Vacío = cualquier estatus con homologación a Bechtel.</summary>
        public string IdEstatusDocumentoDestino { get; set; }
    }
}
