using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SigmabotSync.Application.FileExtraction;

namespace SigmabotSync.Application.Synchronization.Bechtel
{
    public static class BechtelRegisterXmlBuilder
    {
        private static readonly HashSet<string> SupersedeFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Revision", "DocumentStatusId", "RevisionDate", "HasFile"
        };

        public static string BuildCreate(
            AconexRegisterSchemaSnapshot schema,
            IReadOnlyDictionary<string, string> campos,
            bool hasFile,
            out string error)
        {
            error = null;
            var sb = new StringBuilder();
            sb.Append("<Document>");
            sb.Append("<AutoNumber>true</AutoNumber>");

            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AutoNumber", "DocumentNumber" };
            var schemaIds = SchemaIds(schema);

            foreach (var kv in campos ?? new Dictionary<string, string>())
            {
                string id = ResolveIdentifier(schema, kv.Key);
                if (string.IsNullOrWhiteSpace(id) || emitted.Contains(id) || IsDocumentNumber(id))
                    continue;
                if (schemaIds.Count > 0 && !schemaIds.Contains(id) && !IsStandard(id))
                    continue;

                string value = ResolvePicklist(schema, id, kv.Value);
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                sb.Append("<").Append(id).Append(">").Append(Escape(value)).Append("</").Append(id).Append(">");
                emitted.Add(id);
            }

            sb.Append("<HasFile>").Append(hasFile ? "true" : "false").Append("</HasFile>");
            emitted.Add("HasFile");

            if (schema?.Fields != null)
            {
                foreach (AconexRegisterSchemaField field in schema.Fields)
                {
                    if (field == null || string.IsNullOrWhiteSpace(field.Identifier))
                        continue;
                    if (!string.Equals(field.MandatoryStatus, "MANDATORY", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string id = field.Identifier.Trim();
                    if (emitted.Contains(id) || IsDocumentNumber(id) || string.Equals(id, "id", StringComparison.OrdinalIgnoreCase))
                        continue;

                    error = "Campo obligatorio SALFA sin valor: " + id;
                    return null;
                }
            }

            sb.Append("</Document>");
            return sb.ToString();
        }

        public static string BuildSupersede(
            AconexRegisterSchemaSnapshot schema,
            IReadOnlyDictionary<string, string> destinoActual,
            IReadOnlyDictionary<string, string> cambios,
            string revision,
            bool hasFile,
            out string error)
        {
            error = null;
            if (destinoActual == null || destinoActual.Count == 0)
            {
                error = "Sin datos del documento existente en el destino.";
                return null;
            }

            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in destinoActual)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    merged[kv.Key.Trim()] = kv.Value.Trim();
            }

            if (cambios != null)
            {
                foreach (var kv in cambios)
                {
                    if (!SupersedeFields.Contains(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    merged[kv.Key] = kv.Value.Trim();
                }
            }

            merged["Revision"] = string.IsNullOrWhiteSpace(revision) ? "A" : revision.Trim();
            merged["HasFile"] = hasFile ? "true" : "false";

            var sb = new StringBuilder();
            sb.Append("<Document>");
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (schema?.Fields != null)
            {
                foreach (AconexRegisterSchemaField field in schema.Fields)
                {
                    if (field == null || string.IsNullOrWhiteSpace(field.Identifier))
                        continue;
                    string id = field.Identifier.Trim();
                    if (emitted.Contains(id) || IsDocumentNumber(id) || string.Equals(id, "id", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool mandatory = string.Equals(field.MandatoryStatus, "MANDATORY", StringComparison.OrdinalIgnoreCase);
                    if (!merged.TryGetValue(id, out string value) || string.IsNullOrWhiteSpace(value))
                    {
                        if (mandatory && !string.Equals(id, "HasFile", StringComparison.OrdinalIgnoreCase))
                        {
                            error = "Campo obligatorio SALFA sin valor en la revisión: " + id;
                            return null;
                        }
                        continue;
                    }

                    value = ResolvePicklist(schema, id, value);
                    sb.Append("<").Append(id).Append(">").Append(Escape(value)).Append("</").Append(id).Append(">");
                    emitted.Add(id);
                }
            }

            foreach (var kv in merged.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                string id = ResolveIdentifier(schema, kv.Key);
                if (string.IsNullOrWhiteSpace(id) || emitted.Contains(id) || IsDocumentNumber(id))
                    continue;
                string value = ResolvePicklist(schema, id, kv.Value);
                if (string.IsNullOrWhiteSpace(value))
                    continue;
                sb.Append("<").Append(id).Append(">").Append(Escape(value)).Append("</").Append(id).Append(">");
                emitted.Add(id);
            }

            if (!emitted.Contains("HasFile"))
                sb.Append("<HasFile>").Append(hasFile ? "true" : "false").Append("</HasFile>");

            sb.Append("</Document>");
            return sb.ToString();
        }

        public static string FindSchemaIdentifier(AconexRegisterSchemaSnapshot schema, params string[] candidates)
        {
            var ids = SchemaIds(schema);
            if (candidates == null)
                return null;

            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;
                if (ids.Count == 0 || ids.Contains(candidate.Trim()))
                    return candidate.Trim();
            }

            if (schema?.Fields == null)
                return candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));

            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;
                string needle = Normalize(candidate);
                foreach (AconexRegisterSchemaField field in schema.Fields)
                {
                    if (field?.Identifier != null && Normalize(field.Identifier).Contains(needle))
                        return field.Identifier.Trim();
                }
            }

            return null;
        }

        private static string ResolveIdentifier(AconexRegisterSchemaSnapshot schema, string requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
                return null;
            string id = requested.Trim();
            var ids = SchemaIds(schema);
            if (ids.Count == 0 || ids.Contains(id))
                return id;

            string needle = Normalize(id);
            if (schema?.Fields != null)
            {
                foreach (AconexRegisterSchemaField field in schema.Fields)
                {
                    if (field?.Identifier != null && Normalize(field.Identifier) == needle)
                        return field.Identifier.Trim();
                }
            }

            return id;
        }

        private static string ResolvePicklist(AconexRegisterSchemaSnapshot schema, string identifier, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            string trimmed = value.Trim();
            if (schema?.PicklistsByIdentifier == null
                || !schema.PicklistsByIdentifier.TryGetValue(identifier, out var options)
                || options == null
                || options.Count == 0)
                return trimmed;

            foreach (var option in options)
            {
                if (option == null)
                    continue;
                if (string.Equals(option.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(option.Value, trimmed, StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrWhiteSpace(option.Id) ? trimmed : option.Id.Trim();
            }

            string code = trimmed.Split('-')[0].Trim();
            foreach (var option in options)
            {
                if (option?.Value == null)
                    continue;
                if (option.Value.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(option.Value.Split('-')[0].Trim(), code, StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrWhiteSpace(option.Id) ? option.Value.Trim() : option.Id.Trim();
            }

            return trimmed;
        }

        private static HashSet<string> SchemaIds(AconexRegisterSchemaSnapshot schema)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (schema?.Fields == null)
                return ids;
            foreach (AconexRegisterSchemaField field in schema.Fields)
            {
                if (!string.IsNullOrWhiteSpace(field?.Identifier))
                    ids.Add(field.Identifier.Trim());
            }
            return ids;
        }

        private static bool IsStandard(string id)
        {
            switch ((id ?? "").Trim().ToLowerInvariant())
            {
                case "title":
                case "revision":
                case "documenttypeid":
                case "documentstatusid":
                case "author":
                case "revisiondate":
                case "comments":
                case "confidential":
                case "hasfile":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsDocumentNumber(string id)
        {
            return string.Equals(id, "DocumentNumber", StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, "docno", StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";
            var sb = new StringBuilder();
            foreach (char c in value.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }
    }
}
