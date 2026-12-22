using System;
using SigmabotSync.Domain.Configuration;

namespace SigmabotSync.Application.Synchronization.Bechtel
{
    /// <summary>Traduce el estatus SALFA de vuelta al estatus Bechtel de la hoja V3.</summary>
    public static class SalfaBechtelMapper
    {
        public static bool TryResolveEstatusBechtel(string estatusSalfa, string estatusBechtelActual, out string destino, out string motivo)
        {
            destino = null;
            motivo = null;
            if (string.IsNullOrWhiteSpace(estatusSalfa))
            {
                motivo = "el documento SALFA no trae estatus";
                return false;
            }

            string salfa = estatusSalfa.Trim();
            if (!string.IsNullOrWhiteSpace(estatusBechtelActual)
                && BechtelHomologacionData.EstatusPorStatusBechtel.TryGetValue(estatusBechtelActual.Trim(), out string equivalente)
                && string.Equals(equivalente, salfa, StringComparison.OrdinalIgnoreCase))
            {
                destino = estatusBechtelActual.Trim();
                return true;
            }

            if (BechtelHomologacionData.EstatusPorStatusSalfa.TryGetValue(salfa, out destino)
                && !string.IsNullOrWhiteSpace(destino))
                return true;

            if (BechtelHomologacionData.EstatusPorStatusBechtel.ContainsKey(salfa))
            {
                destino = salfa;
                return true;
            }

            motivo = "estatus SALFA sin homologación a Bechtel: " + salfa;
            return false;
        }

        public static bool StatusPermitido(string estatusSalfa, string allowlistCsv)
        {
            if (string.IsNullOrWhiteSpace(allowlistCsv))
                return true;
            if (string.IsNullOrWhiteSpace(estatusSalfa))
                return false;

            string actual = estatusSalfa.Trim();
            foreach (string part in allowlistCsv.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(part.Trim(), actual, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
