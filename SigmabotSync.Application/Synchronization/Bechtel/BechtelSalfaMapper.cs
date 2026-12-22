using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using SigmabotSync.Domain.Configuration;

namespace SigmabotSync.Application.Synchronization.Bechtel
{
    public sealed class BechtelSalfaMapResult
    {
        public bool Omitido { get; set; }
        public string MotivoOmision { get; set; }
        public string CodigoBechtel { get; set; }
        public string CodigoCliente { get; set; }
        public string Cma { get; set; }
        public Dictionary<string, string> CamposDestino { get; set; }
    }

    /// <summary>Traduce un documento Bechtel a los valores de alta en SALFA.</summary>
    public static class BechtelSalfaMapper
    {
        private static readonly Dictionary<string, BechtelTipoDocumentoMap> TiposPorOrigen = BuildTipos();
        private static readonly Dictionary<string, BechtelTipoDocumentoMap> TiposPorCodigo = BuildTiposPorCodigo();

        public static BechtelSalfaMapResult Map(
            IReadOnlyDictionary<string, string> origen,
            string mailNo,
            string campoCodigoBechtel,
            string campoCodigoCliente)
        {
            var result = new BechtelSalfaMapResult
            {
                CamposDestino = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            string documentNo = First(origen, "DocumentNumber", "docno", "Document No", "DocumentNo");
            if (string.IsNullOrWhiteSpace(documentNo))
                return Skip(result, "el documento Bechtel no trae Document No");

            result.CodigoBechtel = documentNo.Trim();

            string clientDocType = First(origen, "Client Doc Type", "ClientDocType", "clientdoctype", "ClientDocType_singleSelect");
            if (!TryResolveTipoDocumento(clientDocType, out BechtelTipoDocumentoMap tipoDoc, out string motivoTipo))
                return Skip(result, motivoTipo);

            string discipline = First(origen, "Discipline", "discipline");
            if (!TryResolveDisciplina(discipline, out string disciplinaSalfa, out string motivoDisc))
                return Skip(result, motivoDisc);

            string status = First(origen, "Status", "DocumentStatus", "statusid", "documentStatus");
            if (!TryResolveEstatus(status, out string estatusSalfa))
                return Skip(result, "estatus Bechtel sin homologación: " + (status ?? "(vacío)"));

            string tipoSalfa = ResolveTipoSalfa(tipoDoc, First(origen, "Type", "doctype", "DocumentType", "DocumentTypeId"));
            if (string.IsNullOrWhiteSpace(tipoSalfa))
                return Skip(result, "tipo Bechtel sin homologación a Plano Externo o Documento Externo");

            string cma = ExtractCma(documentNo, First(origen, "WBS", "wbs"));
            if (string.IsNullOrWhiteSpace(cma))
                return Skip(result, "no se pudieron tomar los 4 dígitos de CMA desde el código Bechtel");

            result.Cma = cma;
            result.CodigoCliente = First(origen, "Client Doc No", "ClientDocNo", "clientdocno", "Nro BHP");

            string title = First(origen, "Title", "title");
            string revision = First(origen, "Revision", "revision");
            string revisionDate = First(origen, "RevisionDate", "revisiondate", "Date Issued", "Date On Document");
            string author = First(origen, "Created By", "Author", "author", "createdby");
            string comments = First(origen, "Comments", "comments", "Additional Notes");
            string confidential = First(origen, "Confidential", "confidential");

            Put(result.CamposDestino, "Title", string.IsNullOrWhiteSpace(title) ? documentNo : title);
            Put(result.CamposDestino, "Revision", string.IsNullOrWhiteSpace(revision) ? "A" : revision);
            Put(result.CamposDestino, "DocumentTypeId", tipoSalfa);
            Put(result.CamposDestino, "DocumentStatusId", estatusSalfa);
            Put(result.CamposDestino, "Author", author);
            Put(result.CamposDestino, "RevisionDate", NormalizeDate(revisionDate));
            Put(result.CamposDestino, "Discipline_singleSelect", disciplinaSalfa);
            Put(result.CamposDestino, "TipoDeDocumento_singleSelect", tipoDoc.Destino);
            Put(result.CamposDestino, "Cma_singleSelect", cma);
            Put(result.CamposDestino, "Cwa_singleSelect", "General");
            Put(result.CamposDestino, "Cwp_singleSelect", "CWP00");
            Put(result.CamposDestino, "Ewp_singleSelect", "Sin EWP");
            Put(result.CamposDestino, "Emisor_singleSelect", "Salfa Montajes");
            Put(result.CamposDestino, "Entidad_singleSelect", "Cliente");
            Put(result.CamposDestino, "EstadoControlAsBuilt_singleSelect", "En Flujo de Firmas");
            Put(result.CamposDestino, "EstadoDeControlRedLine_singleSelect", "No Requiere Redline");
            Put(result.CamposDestino, "EstadoDeCubicacin_singleSelect", "No Cubicado");
            Put(result.CamposDestino, "EstadoDeCompletitud_singleSelect", "En Alcance Listado");
            Put(result.CamposDestino, "EstadoDeConsistencia_singleSelect", "Revisado Sin Inconsistencia");
            Put(result.CamposDestino, "EstadoDeGestinDelCambio_singleSelect", "TBD");
            Put(result.CamposDestino, "EstatusBim_singleSelect", "TBD");
            Put(result.CamposDestino, "Origen_singleSelect", "Externo");
            Put(result.CamposDestino, "comments", comments);
            Put(result.CamposDestino, "Description_multiLineText", comments);
            Put(result.CamposDestino, "confidential", confidential);
            Put(result.CamposDestino, "NDeDocumento3_singleLineText", mailNo);

            string bridge = string.IsNullOrWhiteSpace(campoCodigoBechtel)
                ? "CdigoBechtel_singleLineText"
                : campoCodigoBechtel.Trim();
            Put(result.CamposDestino, bridge, result.CodigoBechtel);

            if (!string.IsNullOrWhiteSpace(result.CodigoCliente))
            {
                string clienteField = string.IsNullOrWhiteSpace(campoCodigoCliente)
                    ? "CdigoCliente_singleLineText"
                    : campoCodigoCliente.Trim();
                Put(result.CamposDestino, clienteField, result.CodigoCliente);
            }

            return result;
        }

        public static string ExtractCma(string documentNo, string wbs)
        {
            if (!string.IsNullOrWhiteSpace(documentNo))
            {
                string[] parts = documentNo.Trim().Split('-');
                for (int i = parts.Length - 2; i >= 0; i--)
                {
                    if (Regex.IsMatch(parts[i] ?? "", @"^\d{4}$"))
                        return parts[i];
                }

                Match match = Regex.Match(documentNo, @"(?<!\d)(\d{4})(?!\d)");
                if (match.Success)
                    return match.Groups[1].Value;
            }

            if (!string.IsNullOrWhiteSpace(wbs))
            {
                Match wbsMatch = Regex.Match(wbs.Trim(), @"^(\d{4})\b");
                if (wbsMatch.Success)
                    return wbsMatch.Groups[1].Value;
            }

            return null;
        }

        private static bool TryResolveTipoDocumento(string clientDocType, out BechtelTipoDocumentoMap map, out string motivo)
        {
            map = null;
            motivo = null;
            if (string.IsNullOrWhiteSpace(clientDocType))
            {
                motivo = "el documento Bechtel no trae Client Doc Type";
                return false;
            }

            string key = clientDocType.Trim();
            if (!TiposPorOrigen.TryGetValue(key, out map))
            {
                string code = key.Split('-')[0].Trim();
                TiposPorCodigo.TryGetValue(code, out map);
            }

            if (map == null)
            {
                motivo = "Client Doc Type sin homologación: " + key;
                return false;
            }

            if (string.Equals(map.Destino, "NA", StringComparison.OrdinalIgnoreCase))
            {
                motivo = "Client Doc Type marcado NA: " + map.Origen;
                return false;
            }

            return true;
        }

        private static bool TryResolveDisciplina(string discipline, out string destino, out string motivo)
        {
            destino = null;
            motivo = null;
            if (string.IsNullOrWhiteSpace(discipline))
            {
                motivo = "el documento Bechtel no trae Discipline";
                return false;
            }

            if (!BechtelHomologacionData.DisciplinaPorDisciplineBechtel.TryGetValue(discipline.Trim(), out destino)
                || string.IsNullOrWhiteSpace(destino)
                || string.Equals(destino, "NA", StringComparison.OrdinalIgnoreCase))
            {
                motivo = "disciplina Bechtel sin homologación: " + discipline.Trim();
                return false;
            }

            return true;
        }

        private static bool TryResolveEstatus(string status, out string destino)
        {
            destino = null;
            if (string.IsNullOrWhiteSpace(status))
                return false;
            return BechtelHomologacionData.EstatusPorStatusBechtel.TryGetValue(status.Trim(), out destino)
                && !string.IsNullOrWhiteSpace(destino);
        }

        private static string ResolveTipoSalfa(BechtelTipoDocumentoMap tipoDoc, string typeBechtel)
        {
            if (tipoDoc != null && string.Equals(tipoDoc.Clase, "Plano", StringComparison.OrdinalIgnoreCase))
                return "Plano Externo";
            if (tipoDoc != null && string.Equals(tipoDoc.Clase, "Documento", StringComparison.OrdinalIgnoreCase))
                return "Documento Externo";

            if (!string.IsNullOrWhiteSpace(typeBechtel)
                && BechtelHomologacionData.TipoPorTypeBechtel.TryGetValue(typeBechtel.Trim(), out string mapped)
                && !string.IsNullOrWhiteSpace(mapped))
                return mapped;

            return null;
        }

        private static BechtelSalfaMapResult Skip(BechtelSalfaMapResult result, string motivo)
        {
            result.Omitido = true;
            result.MotivoOmision = motivo;
            return result;
        }

        private static void Put(IDictionary<string, string> target, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                return;
            target[key.Trim()] = value.Trim();
        }

        private static string First(IReadOnlyDictionary<string, string> origen, params string[] keys)
        {
            if (origen == null || keys == null)
                return null;

            foreach (string key in keys)
            {
                if (origen.TryGetValue(key, out string value) && !string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            foreach (string key in keys)
            {
                string normalized = NormalizeKey(key);
                foreach (var kv in origen)
                {
                    if (NormalizeKey(kv.Key) == normalized && !string.IsNullOrWhiteSpace(kv.Value))
                        return kv.Value.Trim();
                }
            }

            return null;
        }

        private static string NormalizeKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return "";
            return Regex.Replace(key.Trim().ToLowerInvariant(), @"[^a-z0-9]", "");
        }

        private static string NormalizeDate(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            string trimmed = value.Trim();
            if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime parsed)
                || DateTime.TryParse(trimmed, new CultureInfo("es-CL"), DateTimeStyles.AssumeLocal, out parsed))
                return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out double serial)
                && serial > 20000 && serial < 80000)
            {
                DateTime excel = DateTime.FromOADate(serial);
                return excel.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            return trimmed;
        }

        private static Dictionary<string, BechtelTipoDocumentoMap> BuildTipos()
        {
            var map = new Dictionary<string, BechtelTipoDocumentoMap>(StringComparer.OrdinalIgnoreCase);
            foreach (BechtelTipoDocumentoMap item in BechtelHomologacionData.TiposDocumento)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Origen))
                    continue;
                map[item.Origen.Trim()] = item;
            }
            return map;
        }

        private static Dictionary<string, BechtelTipoDocumentoMap> BuildTiposPorCodigo()
        {
            var map = new Dictionary<string, BechtelTipoDocumentoMap>(StringComparer.OrdinalIgnoreCase);
            foreach (BechtelTipoDocumentoMap item in BechtelHomologacionData.TiposDocumento)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Origen))
                    continue;
                string code = item.Origen.Split('-')[0].Trim();
                if (!map.ContainsKey(code))
                    map[code] = item;
            }
            return map;
        }
    }
}
