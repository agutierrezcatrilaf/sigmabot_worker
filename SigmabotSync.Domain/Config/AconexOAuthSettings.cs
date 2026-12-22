namespace SigmabotSync.Domain.Config
{
    /// <summary>
    /// Cliente OAuth user-bound de Aconex. El token se pide al Lobby y las API se llaman con Bearer.
    /// </summary>
    public class AconexOAuthSettings
    {
        public string ClientId { get; set; }
        public string ClientSecret { get; set; }
        /// <summary>Lobby de producción por defecto. Early Access: https://constructionandengineering-ea.oraclecloud.com</summary>
        public string LobbyUrl { get; set; }
        /// <summary>Cuenta Aconex ligada al Lobby. Solo si hay más de una. No usar Aconex_UserId de la credencial salvo que coincidan.</summary>
        public string UserId { get; set; }
        /// <summary>URL de la instancia, ej. https://us1.aconex.com. Va junto con UserId.</summary>
        public string UserSite { get; set; }

        public bool EstaConfigurado()
        {
            return !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
        }
    }
}
