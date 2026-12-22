using SigmabotSync.Application.Common;
using SigmabotSync.Application.Extraction;
using SigmabotSync.Application.FileExtraction;
using SigmabotSync.Application.Synchronization;
using SigmabotSync.Application.Synchronization.Bechtel;
using SigmabotSync.Domain.Config;
using SigmabotSync.Domain.Configuration;
using SigmabotSync.Domain.Entities;
using SigmabotSync.Domain.Execution;
using SigmabotSync.Domain.Ports;
using SigmabotSync.Domain.Security;
using SigmabotSync.Infrastructure.External;
using SigmabotSync.Infrastructure.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SigmabotSync.Console
{
    class Program
    {
        /// <summary>
        /// Al depurar: pon aquí el Id del trabajo a ejecutar (ej. 1) y al dar F5 se ejecutará solo ese trabajo.
        /// Pon null para usar argumentos de línea de comandos o el scheduler.
        /// </summary>
#if DEBUG
        private static readonly int? DebugIdTrabajo = 10008;
#else
        private static readonly int? DebugIdTrabajo = null;
#endif

        private static ICredencialClaveProtector _claveProtector = NullCredencialClaveProtector.Instance;
        private static AconexSettings _settings;

        static async Task Main(string[] args)
        {
            var settings = CargarSettings();
            _settings = settings;
            DailyLog.Inicializar(settings?.Logging?.Directory);
            LogLevelConfig.Configure(settings?.Logging?.Level);
            var nivelLog = LogLevelConfig.MaxNivelVerbose >= 2 ? "Debug" : "Info";
            SigmabotSync.Application.Common.Utilities.Wlog("[SigmaBot] Inicio proceso " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | BaseDirectory=" + AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'), 0);
            SigmabotSync.Application.Common.Utilities.Wlog("=== SigmaBot File Extraction Console ===", 0);
            SigmabotSync.Application.Common.Utilities.Wlog("Log diario: " + DailyLog.GetRutaLogActual(), 0);
            SigmabotSync.Application.Common.Utilities.Wlog("Nivel log: " + nivelLog, 0);
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);

            string connectionString = InicializarDesdeSettings(settings);
            if (connectionString == null)
                return;

            // Al debuggear: si DebugIdTrabajo está definido, ejecutar solo ese trabajo (ignora args)
            if (DebugIdTrabajo.HasValue)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("[Debug] Ejecutando trabajo Id=" + DebugIdTrabajo.Value + " (DebugIdTrabajo en código)", 0);
                SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                await EjecutarUnTrabajoAsync(connectionString, DebugIdTrabajo.Value, "Local");
                return;
            }

            // Modo local: --local <id> o -l <id> (para desarrollo; ejecuta solo ese trabajo)
            var (idLocal, esLocal) = ObtenerIdTrabajoLocal(args);
            if (idLocal.HasValue)
            {
                SigmabotSync.Application.Common.Utilities.Wlog(esLocal ? "Modo local: ejecutando trabajo Id=" + idLocal.Value : "Modo manual: ejecutando trabajo Id=" + idLocal.Value, 0);
                SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                await EjecutarUnTrabajoAsync(connectionString, idLocal.Value, esLocal ? "Local" : "Manual");
                return;
            }

            var pendientes = ObtenerTrabajosPendientesParaScheduler(connectionString);
            if (pendientes != null && pendientes.Count > 0)
            {
                var pendientesNoEnCurso = new List<int>();
                foreach (var id in pendientes)
                {
                    if (ExisteEjecucionEnCurso(connectionString, id))
                    {
                        var msg = "Trabajo Id=" + id + " omitido: ya está en ejecución (FechaHoraFin NULL en TrabajosEjecucion).";
                        SigmabotSync.Application.Common.Utilities.Wlog("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg, 0);
                    }
                    else
                        pendientesNoEnCurso.Add(id);
                }
                pendientes = pendientesNoEnCurso;
            }
            if (pendientes != null && pendientes.Count > 0)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("Modo scheduler: " + pendientes.Count + " trabajo(s) pendiente(s) según TrabajosProgramacion.", 0);
                SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                foreach (var idTrabajo in pendientes)
                {
                    SigmabotSync.Application.Common.Utilities.Wlog("--- Ejecutando trabajo Id=" + idTrabajo + " ---", 0);
                    await EjecutarUnTrabajoAsync(connectionString, idTrabajo, "Scheduler");
                    SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                }
                SigmabotSync.Application.Common.Utilities.Wlog("Scheduler: ejecución finalizada.", 0);
            }
            else
            {
                var enCurso = ObtenerIdsTrabajosEnCurso(connectionString);
                if (enCurso != null && enCurso.Count > 0)
                {
                    var msg = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] No hay trabajos pendientes. Hay " + enCurso.Count +
                        " trabajo(s) en ejecución (Id=" + string.Join(", Id=", enCurso) + "). No se relanza ninguna instancia.";
                    SigmabotSync.Application.Common.Utilities.Wlog(msg, 0);
                }
                else
                {
                    var msg = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] Scheduler: ejecución completada sin trabajos pendientes.";
                    SigmabotSync.Application.Common.Utilities.Wlog(msg, 0);
                }
            }
        }

        /// <summary>Devuelve los IdTrabajo que tienen una ejecución en curso (para informar en log).</summary>
        static IReadOnlyList<int> ObtenerIdsTrabajosEnCurso(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString)) return new int[0];
            try
            {
                var servicio = new TrabajosEjecucionService(connectionString);
                return servicio.ObtenerIdsTrabajosEnCurso();
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] ObtenerIdsTrabajosEnCurso: no se pudo consultar TrabajosEjecucion: {ex.Message}", 0);
                return new int[0];
            }
        }

        /// <summary>
        /// Parsea los argumentos y devuelve el IdTrabajo si se solicitó ejecución manual o local.
        /// Formas: --local 2, -l 2 (modo local), --manual 2, -m 2, o solo 2 (un único número).
        /// En local se registra como tipo ejecución "Local" en el historial.
        /// </summary>
        /// <returns>Tupla (idTrabajo, esLocal). esLocal true solo para --local/-l.</returns>
        static (int? id, bool esLocal) ObtenerIdTrabajoLocal(string[] args)
        {
            if (args == null || args.Length == 0)
                return (null, false);
            for (int i = 0; i < args.Length; i++)
            {
                var arg = (args[i] ?? "").Trim();
                if (arg == "--local" || arg == "-l")
                {
                    if (i + 1 < args.Length && int.TryParse(args[i + 1].Trim(), out int id) && id > 0)
                        return (id, true);
                    return (null, false);
                }
                if (arg == "--manual" || arg == "-m")
                {
                    if (i + 1 < args.Length && int.TryParse(args[i + 1].Trim(), out int id) && id > 0)
                        return (id, false);
                    return (null, false);
                }
                if (args.Length == 1 && int.TryParse(arg, out int idUnico) && idUnico > 0)
                    return (idUnico, false);
            }
            return (null, false);
        }

        /// <summary>
        /// Ejecuta un solo trabajo: configuración, credenciales, extracción de archivos, sincronización, guardado de resultado e historial.
        /// </summary>
        /// <param name="tipoEjecucion">"Manual" o "Scheduler" (se guarda en TrabajosEjecucion.TipoEjecucion).</param>
        static async Task EjecutarUnTrabajoAsync(string connectionString, int idTrabajo, string tipoEjecucion = "Scheduler")
        {
            DateTime? fechaInicioEjecucion = null;
            int? idEjecucion = null;
            var etapasEjecutadas = new List<string>();
            bool exito = false;
            string resultado = ResultadoEjecucion.Error;
            string mensajeError = null;
            string detalleError = null;
            string detalleResumen = null;
            EjecucionResumen resumenEjecucion = null;
            string rutaLogEjecucion = null;

            try
            {
                if (ExisteEjecucionEnCurso(connectionString, idTrabajo))
                {
                    var msg = "El trabajo Id=" + idTrabajo + " ya está en ejecución. No se inicia otra instancia.";
                    SigmabotSync.Application.Common.Utilities.Wlog("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg, 0);
                    return;
                }

                TrabajoConfiguracion trabajoConfig = ObtenerYValidarConfiguracionTrabajo(idTrabajo, connectionString);
                if (trabajoConfig == null)
                    return;

                if (!ObtenerYValidarCredenciales(trabajoConfig, connectionString, out var credAconex, out var credBd))
                    return;

                if (!ConfigurarAutenticacionAconex(credAconex))
                    return;

                string tipoTrabajo = (trabajoConfig.TipoTrabajo ?? "").Trim();
                bool tipoValido = tipoTrabajo == TipoTrabajoIds.FileExtraction
                    || tipoTrabajo == TipoTrabajoIds.ProjectSync
                    || tipoTrabajo == TipoTrabajoIds.FullExtraction
                    || tipoTrabajo == TipoTrabajoIds.FileUploadWithMetadata
                    || tipoTrabajo == TipoTrabajoIds.BechtelSync;

                if (!tipoValido)
                {
                    mensajeError = string.IsNullOrEmpty(tipoTrabajo)
                        ? "Tipo de trabajo no configurado (campo Tipo en tabla Trabajos). Use: FileExtraction, ProjectSync, FullExtraction, FileUploadWithMetadata o BechtelSync."
                        : "Tipo de trabajo no reconocido: " + tipoTrabajo + ". Use: FileExtraction, ProjectSync, FullExtraction, FileUploadWithMetadata o BechtelSync.";
                    SigmabotSync.Application.Common.Utilities.Wlog("No se ejecuta: " + mensajeError, 0);
                    GuardarResultadoTrabajo(connectionString, idTrabajo, ResultadoEjecucion.Error, mensajeError);
                    return;
                }

                SigmabotSync.Application.Common.Utilities.Wlog("Tipo de trabajo: " + tipoTrabajo, 0);
                SigmabotSync.Application.Common.Utilities.Wlog("", 0);

                fechaInicioEjecucion = DateTime.Now;
                idEjecucion = InsertarInicioEjecucion(connectionString, idTrabajo, fechaInicioEjecucion.Value, tipoEjecucion);
                rutaLogEjecucion = DailyLog.IniciarLogEjecucion(idTrabajo, idEjecucion.Value);
                SigmabotSync.Application.Common.Utilities.Wlog("Log ejecución: " + rutaLogEjecucion, 1);

                switch (tipoTrabajo)
                {
                    case TipoTrabajoIds.FileExtraction:
                        resumenEjecucion = new EjecucionResumen { Tipo = tipoTrabajo };
                        resumenEjecucion.FileExtraction = await EjecutarExtraccionArchivosAsync(connectionString, trabajoConfig, credAconex, credBd, etapasEjecutadas);
                        resumenEjecucion.DocumentExtraction = SincronizarMetadataDocumentos(trabajoConfig, credAconex, credBd, etapasEjecutadas);
                        break;
                    case TipoTrabajoIds.ProjectSync:
                        resumenEjecucion = await EjecutarProjectSyncAsync(trabajoConfig, credAconex, credBd, etapasEjecutadas);
                        break;
                    case TipoTrabajoIds.FullExtraction:
                        resumenEjecucion = await EjecutarFullExtractionAsync(trabajoConfig, credAconex, credBd, etapasEjecutadas);
                        break;
                    case TipoTrabajoIds.FileUploadWithMetadata:
                        resumenEjecucion = await EjecutarFileUploadWithMetadataAsync(trabajoConfig, credAconex, credBd, etapasEjecutadas);
                        break;
                    case TipoTrabajoIds.BechtelSync:
                        resumenEjecucion = await EjecutarBechtelSyncAsync(trabajoConfig, credAconex, credBd, etapasEjecutadas);
                        break;
                }

                if (resumenEjecucion != null)
                {
                    resumenEjecucion.Etapas = new List<string>(etapasEjecutadas);
                    if (fechaInicioEjecucion.HasValue)
                        resumenEjecucion.DuracionSeg = (int)Math.Max(0, (DateTime.Now - fechaInicioEjecucion.Value).TotalSeconds);
                }

                var upload = resumenEjecucion?.FileUpload;
                var fileExtraction = resumenEjecucion?.FileExtraction;
                int erroresMetadata = resumenEjecucion?.DocumentExtraction?.Errores ?? 0;
                if (upload != null && upload.Errores > 0)
                {
                    resultado = ResultadoEjecucion.TerminadoConErrores;
                    mensajeError =
                        $"{upload.Errores} archivo(s) no se pudieron enviar. Enviados: {upload.Enviados}. Ya estaban procesados: {upload.OmitidosYaProcesados}.";
                    SigmabotSync.Application.Common.Utilities.Wlog("=== Ejecución completada con errores ===", 0);
                }
                else if (fileExtraction != null && (fileExtraction.Errores > 0 || erroresMetadata > 0))
                {
                    resultado = ResultadoEjecucion.TerminadoConErrores;
                    var partes = new List<string>();
                    if (fileExtraction.Errores > 0)
                        partes.Add($"{fileExtraction.Errores} archivo(s) no se pudieron descargar. Guardados: {fileExtraction.Guardados}. Omitidos: {fileExtraction.Omitidos}.");
                    if (erroresMetadata > 0)
                        partes.Add("No se pudo actualizar la metadata de los documentos.");
                    mensajeError = string.Join(" ", partes);
                    SigmabotSync.Application.Common.Utilities.Wlog("=== Ejecución completada con errores ===", 0);
                }
                else if (resumenEjecucion?.Direcciones != null && resumenEjecucion.Direcciones.Any(d => d.Errores > 0))
                {
                    resultado = ResultadoEjecucion.TerminadoConErrores;
                    int erroresSync = resumenEjecucion.Direcciones.Sum(d => d.Errores);
                    mensajeError = erroresSync + " transmittal(s) no se pudieron sincronizar.";
                    SigmabotSync.Application.Common.Utilities.Wlog("=== Ejecución completada con errores ===", 0);
                }
                else if (resumenEjecucion?.FullExtraction != null && resumenEjecucion.FullExtraction.Errores > 0)
                {
                    resultado = ResultadoEjecucion.TerminadoConErrores;
                    var full = resumenEjecucion.FullExtraction;
                    var partesExtraccion = new List<string>();
                    if (full.ErroresDocumentos > 0)
                        partesExtraccion.Add("No se pudieron actualizar los documentos.");
                    if (full.ErroresCorreos > 0)
                        partesExtraccion.Add("No se pudieron actualizar los correos.");
                    if (full.ErroresFlujos > 0)
                        partesExtraccion.Add("No se pudieron actualizar los flujos de trabajo.");
                    mensajeError = partesExtraccion.Count > 0
                        ? string.Join(" ", partesExtraccion)
                        : "La extracción terminó con errores.";
                    SigmabotSync.Application.Common.Utilities.Wlog("=== Ejecución completada con errores ===", 0);
                }
                else
                {
                    resultado = ResultadoEjecucion.Exitoso;
                    SigmabotSync.Application.Common.Utilities.Wlog("=== Ejecución completada ===", 0);
                }

                exito = resultado == ResultadoEjecucion.Exitoso;
                if (resumenEjecucion != null)
                {
                    resumenEjecucion.Resultado = resultado;
                    detalleResumen = EjecucionResumenSerializer.ToJson(resumenEjecucion);
                }
                GuardarResultadoTrabajo(connectionString, idTrabajo, resultado, mensajeError);
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: " + ex.Message, 0);
                SigmabotSync.Application.Common.Utilities.Wlog("Stack Trace: " + ex.StackTrace, 1);

                resultado = ResultadoEjecucion.Error;
                exito = false;
                mensajeError = ex.Message;
                detalleError = FormatearDetalleEjecucionParaHistorial(ex);
                GuardarResultadoTrabajo(connectionString, idTrabajo, ResultadoEjecucion.Error, ex.Message);
            }
            finally
            {
                DailyLog.FinalizarLogEjecucion();
                if (idEjecucion.HasValue)
                {
                    // Preferir resumen JSON (contadores) aunque haya errores por fila; detalleError solo si no hubo resumen.
                    string detalleHistorial = !string.IsNullOrWhiteSpace(detalleResumen) ? detalleResumen : detalleError;
                    ActualizarFinEjecucion(
                        connectionString,
                        idEjecucion.Value,
                        DateTime.Now,
                        exito,
                        mensajeError,
                        etapasEjecutadas,
                        detalleHistorial,
                        rutaLogEjecucion);
                }
            }
        }

        /// <summary>
        /// Texto legible para <c>TrabajosEjecucion.DetalleEjecucion</c>: tipo y mensajes (incl. internos o agregados), sin rutas de archivo ni stack trace.
        /// El stack trace completo sigue yendo al log en consola/archivo.
        /// </summary>
        private static string FormatearDetalleEjecucionParaHistorial(Exception ex)
        {
            if (ex == null) return null;

            var sb = new StringBuilder();

            if (ex is AggregateException agg)
            {
                sb.Append(agg.GetType().Name).Append(": ").AppendLine(agg.Message ?? "");
                int i = 0;
                foreach (Exception inner in agg.Flatten().InnerExceptions)
                {
                    i++;
                    sb.Append("  [").Append(i).Append("] ").Append(inner.GetType().Name).Append(": ").AppendLine(inner.Message ?? "");
                }
                return sb.ToString().TrimEnd();
            }

            Exception e = ex;
            bool first = true;
            while (e != null)
            {
                if (!first)
                    sb.AppendLine().Append("Causa interna: ");
                sb.Append(e.GetType().Name).Append(": ").Append(e.Message ?? "");
                e = e.InnerException;
                first = false;
            }

            return sb.ToString();
        }

        /// <summary>Comprueba si el trabajo tiene una ejecución en curso (FechaHoraFin NULL) para no lanzar duplicados.</summary>
        static bool ExisteEjecucionEnCurso(string connectionString, int idTrabajo)
        {
            if (string.IsNullOrWhiteSpace(connectionString)) return false;
            try
            {
                var servicio = new TrabajosEjecucionService(connectionString);
                return servicio.ExisteEjecucionEnCurso(idTrabajo);
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] ExisteEjecucionEnCurso IdTrabajo={idTrabajo}: {ex.Message}", 0);
                return false;
            }
        }

        /// <summary>Registra el inicio de la ejecución en TrabajosEjecucion (FechaHoraFin NULL). Devuelve el Id del registro para actualizarlo al finalizar.</summary>
        static int InsertarInicioEjecucion(string connectionString, int idTrabajo, DateTime fechaHoraInicio, string tipoEjecucion)
        {
            var servicio = new TrabajosEjecucionService(connectionString);
            return servicio.InsertarInicio(idTrabajo, fechaHoraInicio, tipoEjecucion);
        }

        /// <summary>Actualiza el registro de ejecución con la hora fin y el resultado.</summary>
        static void ActualizarFinEjecucion(
            string connectionString,
            int idEjecucion,
            DateTime fechaHoraFin,
            bool exito,
            string mensajeError,
            List<string> etapasEjecutadas,
            string detalleEjecucion,
            string rutaLog = null)
        {
            if (string.IsNullOrWhiteSpace(connectionString)) return;
            try
            {
                var servicio = new TrabajosEjecucionService(connectionString);
                servicio.ActualizarFin(idEjecucion, fechaHoraFin, exito, mensajeError, etapasEjecutadas, detalleEjecucion, rutaLog);
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] No se pudo actualizar historial en TrabajosEjecucion: {ex.Message}", 0);
            }
        }

        /// <summary>
        /// Obtiene los IdTrabajo que deben ejecutarse ahora según TrabajosProgramacion
        /// y que aún no se han ejecutado hoy en su ventana horaria (evita repetir ejecución).
        /// Para usar desde un scheduler: llamar cada X minutos y por cada id ejecutar el flujo del trabajo.
        /// </summary>
        public static IReadOnlyList<int> ObtenerTrabajosPendientesParaScheduler(string connectionString, DateTime? ahora = null)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                return new int[0];
            try
            {
                var servicio = new TrabajosProgramacionService(connectionString);
                return servicio.ObtenerTrabajosPendientesDeEjecucion(ahora ?? DateTime.Now);
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] ObtenerTrabajosPendientesParaScheduler: no se pudo consultar TrabajosProgramacion: {ex.Message}", 0);
                return new int[0];
            }
        }

        /// <summary>
        /// Guarda en la tabla Trabajos el resultado de la última ejecución.
        /// No lanza si falla la actualización (ej. tabla no existe) para no ocultar el error original.
        /// </summary>
        static void GuardarResultadoTrabajo(string connectionString, int idTrabajo, string resultado, string mensajeError)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                return;
            try
            {
                var trabajosService = new TrabajosService(connectionString);
                trabajosService.ActualizarResultadoEjecucion(idTrabajo, resultado, mensajeError);
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] No se pudo actualizar resultado en tabla Trabajos: {ex.Message}", 0);
            }
        }

        /// <summary>
        /// Inserta un registro histórico en TrabajosEjecucion (detalle, error, etapas ejecutadas, tipo ejecución).
        /// No lanza si falla para no ocultar el error original.
        /// </summary>
        static void GuardarHistorialEjecucion(
            string connectionString,
            int idTrabajo,
            DateTime fechaHoraInicio,
            DateTime fechaHoraFin,
            bool exito,
            string mensajeError,
            List<string> etapasEjecutadas,
            string detalleEjecucion,
            string tipoEjecucion = "Scheduler")
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                return;
            try
            {
                var servicio = new TrabajosEjecucionService(connectionString);
                servicio.Insertar(idTrabajo, fechaHoraInicio, fechaHoraFin, exito, mensajeError, etapasEjecutadas, detalleEjecucion, tipoEjecucion);
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] No se pudo guardar historial en TrabajosEjecucion: {ex.Message}", 0);
            }
        }

        /// <summary>
        /// Ejecuta la extracción de archivos desde Aconex usando FileExtractionWorker.
        /// Configura logging, eventos y registra la etapa "FileExtraction".
        /// </summary>
        private static async Task<FileExtractionResumen> EjecutarExtraccionArchivosAsync(
            string connectionString,
            TrabajoConfiguracion trabajoConfig,
            Credencial credAconex,
            Credencial credBd,
            List<string> etapasEjecutadas)
        {
            string projectId = trabajoConfig.IdProyecto ?? string.Empty;
            string projectName = ObtenerNombreProyectoParaCarpeta(connectionString, trabajoConfig);
            string basePath = !string.IsNullOrWhiteSpace(trabajoConfig.BasePath) ? trabajoConfig.BasePath.Trim() : null;

            SigmabotSync.Application.Common.Utilities.Wlog("Proyecto " + projectName + ".", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Configuración FileExtraction (IdTrabajo=" + trabajoConfig.IdTrabajo + "): Proyecto=" + projectName
                + ", IdProyecto=" + projectId + ", BasePath=" + (basePath ?? "(default)")
                + ", Credencial Aconex=" + credAconex.Nombre + " (" + credAconex.Aconex_Instancia + ")"
                + ", Credencial BD=" + credBd.Nombre, 1);
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);

            var config = FileExtractionConfig.FromCredencial(credAconex, projectId, basePath);
            config.ProjectName = projectName;
            var returnFields = trabajoConfig.ToReturnFields();
            if (returnFields != null && returnFields.Count > 0)
                config.ReturnFields = returnFields;

            using (var searchPort = new AconexRegisterSearchAdapter())
            using (var contentPort = new AconexRegisterDocumentContentAdapter())
            using (var worker = new FileExtractionWorker(config, searchPort, contentPort))
            {
                worker.OnProgress += (current, total) =>
                {
                    SigmabotSync.Application.Common.Utilities.Wlog(
                        $"[FileExtraction] Página {current} de {total} ({(current * 100 / total)}%)", 1);
                };

                worker.OnStatus += (status, nivel) =>
                {
                    string linea = nivel == 0 ? status : "[FileExtraction] " + status;
                    SigmabotSync.Application.Common.Utilities.Wlog(linea, nivel);
                };

                await worker.ProcessAllPagesAsync();
                etapasEjecutadas.Add("FileExtraction");
                return worker.LastRunSummary;
            }
        }

        /// <summary>
        /// Obtiene el nombre del proyecto para usar como carpeta raíz en FileExtraction.
        /// Prioriza la tabla Proyectos por ACXProjectId; si no hay dato, usa TrabajosConfiguracion.Proyecto.
        /// </summary>
        private static string ObtenerNombreProyectoParaCarpeta(string connectionString, TrabajoConfiguracion trabajoConfig)
        {
            string fallback = !string.IsNullOrWhiteSpace(trabajoConfig?.Proyecto) ? trabajoConfig.Proyecto.Trim() : "Proyecto";
            if (trabajoConfig == null || string.IsNullOrWhiteSpace(trabajoConfig.IdProyecto) || string.IsNullOrWhiteSpace(connectionString))
                return fallback;

            try
            {
                var trabajosService = new TrabajosService(connectionString);
                var nombre = trabajosService.GetNombreProyectoByAcxProjectId(trabajoConfig.IdProyecto.Trim());
                return !string.IsNullOrWhiteSpace(nombre) ? nombre : fallback;
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog($"[Aviso] No se pudo resolver nombre de proyecto desde Proyectos (ACXProjectId={trabajoConfig.IdProyecto}): {ex.Message}", 0);
                return fallback;
            }
        }

        /// <summary>
        /// Sincroniza la metadata de documentos en la base de datos indicada por la credencial BD.
        /// Registra la etapa "DocumentExtraction" si se ejecuta.
        /// </summary>
        private static DocumentExtractionResumen SincronizarMetadataDocumentos(
            TrabajoConfiguracion trabajoConfig,
            Credencial credAconex,
            Credencial credBd,
            List<string> etapasEjecutadas)
        {
            string projectId = trabajoConfig.IdProyecto ?? string.Empty;
            string projectName = !string.IsNullOrWhiteSpace(trabajoConfig.Proyecto) ? trabajoConfig.Proyecto.Trim() : "Proyecto";
            var documentFieldMappings = trabajoConfig.ToDocumentFieldMappings();

            // Tras descargar archivos, sincronizar metadata de documentos en la BD indicada por la credencial BD
            var connectionStringDocs = credBd.GetConnectionString();
            if (!string.IsNullOrWhiteSpace(connectionStringDocs))
            {
                SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                SigmabotSync.Application.Common.Utilities.Wlog("Actualizando la metadata de los documentos.", 0);
                AppState.ResetExtractionCounters();

                var docConfig = ExtractionConfig.FromCredenciales(
                    credAconex,
                    credBd,
                    projectName,
                    documentFieldMappings
                );

                using (var registerSearchPort = new AconexRegisterSearchAdapter())
                {
                    var docWorker = new DocumentExtractionWorker(docConfig.ToDictionary(), connectionStringDocs, registerSearchPort);
                    docWorker.DocumentosParaUsuario(projectId);
                    docWorker.EscribirResumenMetadataUsuario();
                }

                etapasEjecutadas.Add("DocumentExtraction");
                var resumenDocs = new DocumentExtractionResumen
                {
                    DocumentosAconex = AppState.TotDoctosAconex,
                    DocumentosDescargados = AppState.totDoctosDescar,
                    Errores = AppState.erroresDocumentos
                };
                string bdLabel = !string.IsNullOrWhiteSpace(credBd.BD_BaseDatos)
                    ? $"{credBd.BD_Servidor}/{credBd.BD_BaseDatos}"
                    : (credBd.Nombre ?? "BD");
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Detalle metadata: aconex=" + resumenDocs.DocumentosAconex
                    + ", persistidos=" + resumenDocs.DocumentosDescargados
                    + ", errores=" + resumenDocs.Errores
                    + ", tabla Documentos (" + bdLabel + ")", 1);
                return resumenDocs;
            }
            else
            {
                SigmabotSync.Application.Common.Utilities.Wlog("No se actualizó la metadata: el trabajo no tiene base de datos.", 0);
            }

            return null;
        }

        /// <summary>
        /// Ejecuta ProjectSync: lee transmitals (inbox lado 1 / sentbox lado 2) y sincroniza en el otro registro.
        /// </summary>
        private static async Task<EjecucionResumen> EjecutarProjectSyncAsync(
            TrabajoConfiguracion trabajoConfig,
            Credencial credAconex,
            Credencial credBd,
            List<string> etapasEjecutadas)
        {
            var proyectos = trabajoConfig.GetProyectosSync();
            string auth = SigmabotSync.Application.Common.Utilities.EncodeTexto(
                (credAconex.Aconex_Usuario ?? "") + ":" + (credAconex.Aconex_Clave ?? ""));
            string baseUrl = AconexAuthSession.ResolveApiBaseUrl(credAconex.GetAconexBaseUrl());
            int diasLookback = trabajoConfig.ResolverDiasLookbackTransmittal();
            string bdConnection = credBd.GetConnectionString();

            string nombres = string.Join(" y ", proyectos.Select(p => p.Label));
            SigmabotSync.Application.Common.Utilities.Wlog("Sincronizando " + nombres + ".", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Configuración ProjectSync (IdTrabajo=" + trabajoConfig.IdTrabajo + "): "
                + string.Join("; ", proyectos.Select(p => p.Label + "=" + p.ProjectId))
                + ", DiasLookbackTransmittal=" + diasLookback, 1);
            if (!string.IsNullOrWhiteSpace(trabajoConfig.IdEstatusDocumentoDestino))
                SigmabotSync.Application.Common.Utilities.Wlog(
                    $"  IdEstatusDocumentoDestino={trabajoConfig.IdEstatusDocumentoDestino.Trim()} (allowlist status vuelta; idEstatus)", 1);
            if (!string.IsNullOrWhiteSpace(trabajoConfig.SubjectFiltroTransmittalVuelta))
                SigmabotSync.Application.Common.Utilities.Wlog(
                    $"  SubjectFiltroTransmittalVuelta={trabajoConfig.SubjectFiltroTransmittalVuelta.Trim()}", 1);
            var camposRegistroDestino = trabajoConfig.ToReturnFieldsRegistroDestino();
            if (camposRegistroDestino != null && camposRegistroDestino.Count > 0)
                SigmabotSync.Application.Common.Utilities.Wlog(
                    $"  CamposConsultaRegistroDestino (Codelco)={camposRegistroDestino.Count} campo(s)", 1);
            var camposRegistroDestinoSalfa = trabajoConfig.ToReturnFieldsRegistroDestinoSalfa();
            if (camposRegistroDestinoSalfa != null && camposRegistroDestinoSalfa.Count > 0)
                SigmabotSync.Application.Common.Utilities.Wlog(
                    $"  CamposConsultaRegistroDestinoSalfa={camposRegistroDestinoSalfa.Count} campo(s)", 1);
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);

            var httpGet = new AconexHttpGetAdapter();
            IMailTransmittalReadPort mailRead = new AconexMailTransmittalAdapter(httpGet);
            ITransmittalSyncStatePort syncState = new TransmittalSyncStateService(bdConnection);
            ITransmittalSyncFieldMapPort fieldMap = new TransmittalSyncFieldMapService(bdConnection);
            IAconexDocumentCatalogPort documentCatalog = new AconexDocumentCatalogService(bdConnection);

            using (var registerWritePort = new AconexRegisterWriteAdapter())
            using (var contentPort = new AconexRegisterDocumentContentAdapter())
            using (var registerSearchPort = new AconexRegisterSearchAdapter())
            using (var registerMetadataPort = new AconexRegisterMetadataAdapter())
            {
                var syncService = new TransmittalSyncService(
                    mailRead, registerWritePort, contentPort, registerSearchPort, registerMetadataPort, fieldMap, syncState, documentCatalog);
                var syncWorker = new TransmittalSyncWorker(syncService);

                syncWorker.OnStatus += (status, nivel) =>
                {
                    string linea = nivel == 0 ? status : "[ProjectSync] " + status;
                    SigmabotSync.Application.Common.Utilities.Wlog(linea, nivel);
                };

                var request = new TransmittalSyncRunRequest
                {
                    IdTrabajo = trabajoConfig.IdTrabajo,
                    BaseUrl = baseUrl,
                    AuthorizationHeaderBase64 = auth,
                    IntegrationId = credAconex.Aconex_IntegrationId ?? "",
                    OrgId = credAconex.Aconex_OrganizationId ?? "",
                    UserId = credAconex.Aconex_UserId ?? "",
                    DiasLookback = diasLookback,
                    Proyectos = proyectos,
                    IdEstatusDocumentoDestino = trabajoConfig.IdEstatusDocumentoDestino?.Trim(),
                    IdProyectoEstatusFijo = string.IsNullOrWhiteSpace(trabajoConfig.IdProyecto)
                        ? null
                        : trabajoConfig.IdProyecto.Trim(),
                    SubjectFiltroTransmittalVuelta = trabajoConfig.SubjectFiltroTransmittalVuelta?.Trim(),
                    IdProyecto2 = string.IsNullOrWhiteSpace(trabajoConfig.IdProyecto2)
                        ? null
                        : trabajoConfig.IdProyecto2.Trim(),
                    CamposConsultaRegistroDestino = camposRegistroDestino,
                    CamposConsultaRegistroDestinoSalfa = camposRegistroDestinoSalfa
                };

                var syncResults = await syncWorker.RunAsync(request);
                etapasEjecutadas.Add("ProjectSync");

                var direcciones = syncResults?
                    .Select(EjecucionResumenSerializer.FromTransmittalResult)
                    .Where(d => d != null)
                    .ToList() ?? new List<ProjectSyncDireccionResumen>();

                return new EjecucionResumen
                {
                    Tipo = TipoTrabajoIds.ProjectSync,
                    Direcciones = direcciones
                };
            }
        }

        /// <summary>
        /// Ejecuta BechtelSync: lee transmittals de Bechtel y crea o actualiza documentos en SALFA.
        /// </summary>
        private static async Task<EjecucionResumen> EjecutarBechtelSyncAsync(
            TrabajoConfiguracion trabajoConfig,
            Credencial credAconex,
            Credencial credBd,
            List<string> etapasEjecutadas)
        {
            string auth = SigmabotSync.Application.Common.Utilities.EncodeTexto(
                (credAconex.Aconex_Usuario ?? "") + ":" + (credAconex.Aconex_Clave ?? ""));
            string baseUrl = AconexAuthSession.ResolveApiBaseUrl(credAconex.GetAconexBaseUrl());
            int diasLookback = trabajoConfig.ResolverDiasLookbackTransmittal();
            string bdConnection = credBd.GetConnectionString();
            string bechtelLabel = string.IsNullOrWhiteSpace(trabajoConfig.Proyecto) ? "Bechtel" : trabajoConfig.Proyecto.Trim();
            string salfaLabel = string.IsNullOrWhiteSpace(trabajoConfig.Proyecto2) ? "SALFA" : trabajoConfig.Proyecto2.Trim();

            SigmabotSync.Application.Common.Utilities.Wlog(
                "Sincronizando " + bechtelLabel + " → " + salfaLabel + " por transmittals, y " + salfaLabel + " → " + bechtelLabel + " por workflows.", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Configuración BechtelSync (IdTrabajo=" + trabajoConfig.IdTrabajo + "): Bechtel="
                + trabajoConfig.IdProyecto + ", SALFA=" + trabajoConfig.IdProyecto2
                + ", BandejaOrigen=" + (string.IsNullOrWhiteSpace(trabajoConfig.BandejaOrigen) ? "inbox" : trabajoConfig.BandejaOrigen.Trim())
                + ", CorrTypeIdOrigen=" + trabajoConfig.CorrTypeIdOrigen
                + ", DiasLookbackTransmittal=" + diasLookback, 1);
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);

            var httpGet = new AconexHttpGetAdapter();
            IMailTransmittalReadPort mailRead = new AconexMailTransmittalAdapter(httpGet);
            IWorkflowReadPort workflowRead = new AconexWorkflowAdapter(httpGet);
            ITransmittalSyncStatePort syncState = new TransmittalSyncStateService(bdConnection);

            using (var registerWritePort = new AconexRegisterWriteAdapter())
            using (var contentPort = new AconexRegisterDocumentContentAdapter())
            using (var registerSearchPort = new AconexRegisterSearchAdapter())
            using (var registerMetadataPort = new AconexRegisterMetadataAdapter())
            {
                var syncService = new BechtelSyncService(
                    mailRead, registerWritePort, contentPort, registerSearchPort, registerMetadataPort, syncState);
                var returnService = new BechtelReturnSyncService(
                    workflowRead, registerWritePort, contentPort, registerSearchPort, registerMetadataPort, syncState);

                var request = new BechtelSyncRunRequest
                {
                    IdTrabajo = trabajoConfig.IdTrabajo,
                    BaseUrl = baseUrl,
                    AuthorizationHeaderBase64 = auth,
                    IntegrationId = credAconex.Aconex_IntegrationId ?? "",
                    OrgId = credAconex.Aconex_OrganizationId ?? "",
                    UserId = credAconex.Aconex_UserId ?? "",
                    DiasLookback = diasLookback,
                    BechtelProjectId = trabajoConfig.IdProyecto.Trim(),
                    BechtelLabel = bechtelLabel,
                    SalfaProjectId = trabajoConfig.IdProyecto2.Trim(),
                    SalfaLabel = salfaLabel,
                    BandejaOrigen = trabajoConfig.BandejaOrigen,
                    CorrTypeIdOrigen = trabajoConfig.CorrTypeIdOrigen.Value,
                    CampoCodigoBechtel = trabajoConfig.CampoCodigoBechtel,
                    CampoCodigoCliente = trabajoConfig.CampoCodigoCliente,
                    CamposConsultaOrigen = trabajoConfig.CamposConsulta,
                    IdEstatusDocumentoDestino = trabajoConfig.IdEstatusDocumentoDestino
                };

                Action<string, int> log = (status, nivel) =>
                {
                    string linea = nivel == 0 ? status : "[BechtelSync] " + status;
                    SigmabotSync.Application.Common.Utilities.Wlog(linea, nivel);
                };

                var ida = await syncService.RunAsync(request, log);
                etapasEjecutadas.Add("BechtelSync");

                var vuelta = await returnService.RunAsync(request, log);
                etapasEjecutadas.Add("BechtelSyncVuelta");

                var direcciones = new List<ProjectSyncDireccionResumen>();
                var resumenIda = EjecucionResumenSerializer.FromTransmittalResult(ida);
                var resumenVuelta = EjecucionResumenSerializer.FromTransmittalResult(vuelta);
                if (resumenIda != null)
                    direcciones.Add(resumenIda);
                if (resumenVuelta != null)
                    direcciones.Add(resumenVuelta);

                return new EjecucionResumen
                {
                    Tipo = TipoTrabajoIds.BechtelSync,
                    Direcciones = direcciones
                };
            }
        }

        /// <summary>
        /// Ejecuta FullExtraction: Documentos, ProcessIncidents, Correos y FlujosdeTrabajo (workers de Extraction).
        /// </summary>
        private static Task<EjecucionResumen> EjecutarFullExtractionAsync(
            TrabajoConfiguracion trabajoConfig,
            Credencial credAconex,
            Credencial credBd,
            List<string> etapasEjecutadas)
        {
            string projectId = trabajoConfig.IdProyecto ?? string.Empty;
            string projectName = !string.IsNullOrWhiteSpace(trabajoConfig.Proyecto) ? trabajoConfig.Proyecto.Trim() : "Proyecto";
            var documentFieldMappings = trabajoConfig.ToDocumentFieldMappings();
            var connectionStringDocs = credBd.GetConnectionString();

            if (string.IsNullOrWhiteSpace(connectionStringDocs))
            {
                throw new InvalidOperationException("FullExtraction requiere credencial BD con Servidor/BaseDatos configurado.");
            }

            string bdLabel = !string.IsNullOrWhiteSpace(credBd.BD_BaseDatos)
                ? $"{credBd.BD_Servidor}/{credBd.BD_BaseDatos}"
                : (credBd.Nombre ?? "BD");
            int diasLookbackCorreos = trabajoConfig.ResolverDiasLookbackCorreos();

            SigmabotSync.Application.Common.Utilities.Wlog("Proyecto " + projectName + ".", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Configuración FullExtraction (IdTrabajo=" + trabajoConfig.IdTrabajo + "): Proyecto=" + projectName
                + ", IdProyecto=" + projectId
                + ", Credencial Aconex=" + credAconex.Nombre + " (" + credAconex.Aconex_Instancia + ")"
                + ", Credencial BD=" + credBd.Nombre + " → " + bdLabel
                + ", DiasLookbackCorreos=" + diasLookbackCorreos, 1);
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);

            AppState.ResetExtractionCounters();

            var docConfig = ExtractionConfig.FromCredenciales(
                credAconex,
                credBd,
                projectName,
                documentFieldMappings);
            docConfig.DiasLookbackCorreos = diasLookbackCorreos;
            var configDict = docConfig.ToDictionary();

            using (var registerSearchPort = new AconexRegisterSearchAdapter())
            using (var httpGetPort = new AconexHttpGetAdapter())
            {
                SigmabotSync.Application.Common.Utilities.Wlog("Actualizando los documentos.", 0);
                var docWorker = new DocumentExtractionWorker(configDict, connectionStringDocs, registerSearchPort);
                docWorker.DocumentosParaUsuario(projectId, comoDocumentos: true);
                docWorker.EscribirResumenMetadataUsuario();
                etapasEjecutadas.Add("Documentos");
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Detalle documentos: aconex=" + AppState.TotDoctosAconex
                    + ", persistidos=" + AppState.totDoctosDescar
                    + ", errores=" + AppState.erroresDocumentos
                    + ", tabla Documentos (" + bdLabel + ")", 1);

                SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                SigmabotSync.Application.Common.Utilities.Wlog("Actualizando los correos.", 0);
                var mailWorker = new MailExtractionWorker(configDict, connectionStringDocs, httpGetPort);
                mailWorker.Correos(projectId);
                etapasEjecutadas.Add("Correos");
                EscribirResumenCorreos(mailWorker);
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Detalle correos: inbox aconex=" + AppState.totalCorreosRecibidosAconex
                    + " nuevos=" + AppState.totalCorreosRecibidosProcesados
                    + " ya estaban=" + AppState.totalCorreosRecibidosDescartados
                    + "; enviados aconex=" + AppState.totalCorreosEnviadosAconex
                    + " nuevos=" + AppState.totalCorreosEnviadosProcesados
                    + " ya estaban=" + AppState.totalCorreosEnviadosDescartados
                    + "; errores=" + AppState.erroresCorreos
                    + " (" + bdLabel + ")", 1);

                SigmabotSync.Application.Common.Utilities.Wlog("", 0);
                SigmabotSync.Application.Common.Utilities.Wlog("Actualizando los flujos de trabajo.", 0);
                var workflowWorker = new WorkflowExtractionWorker(configDict, connectionStringDocs, httpGetPort);
                workflowWorker.FlujosdeTrabajo(projectId);
                etapasEjecutadas.Add("FlujosdeTrabajo");
                EscribirResumenFlujos(workflowWorker);
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Detalle flujos: flujos aconex=" + AppState.totFlujosAconex
                    + " persistidos=" + AppState.totFlujosDescar
                    + "; pasos aconex=" + AppState.totPasosFlujosAconex
                    + " persistidos=" + AppState.totPasosFlujosDescar
                    + "; errores=" + AppState.erroresFlujos
                    + " (" + bdLabel + ")", 1);
            }

            var fullResumen = new FullExtractionResumen
            {
                DocumentosAconex = AppState.TotDoctosAconex,
                DocumentosDescargados = AppState.totDoctosDescar,
                CorreosRecibidosAconex = AppState.totalCorreosRecibidosAconex,
                CorreosRecibidosProcesados = AppState.totalCorreosRecibidosProcesados,
                CorreosRecibidosDescartados = AppState.totalCorreosRecibidosDescartados,
                CorreosEnviadosAconex = AppState.totalCorreosEnviadosAconex,
                CorreosEnviadosProcesados = AppState.totalCorreosEnviadosProcesados,
                CorreosEnviadosDescartados = AppState.totalCorreosEnviadosDescartados,
                FlujosAconex = AppState.totFlujosAconex,
                FlujosDescargados = AppState.totFlujosDescar,
                PasosFlujosAconex = AppState.totPasosFlujosAconex,
                PasosFlujosDescargados = AppState.totPasosFlujosDescar,
                ErroresDocumentos = AppState.erroresDocumentos,
                ErroresCorreos = AppState.erroresCorreos,
                ErroresFlujos = AppState.erroresFlujos,
                Errores = AppState.erroresDocumentos + AppState.erroresCorreos + AppState.erroresFlujos
            };

            SigmabotSync.Application.Common.Utilities.Wlog(
                "Detalle extracción: docs=" + fullResumen.DocumentosDescargados + "/" + fullResumen.DocumentosAconex
                + ", correos recibidos=" + fullResumen.CorreosRecibidosProcesados + "/" + fullResumen.CorreosRecibidosAconex
                + " (ya estaban=" + fullResumen.CorreosRecibidosDescartados + ")"
                + ", enviados=" + fullResumen.CorreosEnviadosProcesados + "/" + fullResumen.CorreosEnviadosAconex
                + " (ya estaban=" + fullResumen.CorreosEnviadosDescartados + ")"
                + ", flujos=" + fullResumen.FlujosDescargados + "/" + fullResumen.FlujosAconex
                + ", pasos=" + fullResumen.PasosFlujosDescargados + "/" + fullResumen.PasosFlujosAconex
                + ", errores=" + fullResumen.Errores, 1);

            return Task.FromResult(new EjecucionResumen
            {
                Tipo = TipoTrabajoIds.FullExtraction,
                FullExtraction = fullResumen
            });
        }

        private static void EscribirResumenCorreos(MailExtractionWorker worker)
        {
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Recibidos: " + AppState.totalCorreosRecibidosAconex
                + ". Nuevos: " + AppState.totalCorreosRecibidosProcesados
                + ". Ya estaban: " + AppState.totalCorreosRecibidosDescartados + ".", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Enviados: " + AppState.totalCorreosEnviadosAconex
                + ". Nuevos: " + AppState.totalCorreosEnviadosProcesados
                + ". Ya estaban: " + AppState.totalCorreosEnviadosDescartados + ".", 0);
            long nuevos = AppState.totalCorreosRecibidosProcesados + AppState.totalCorreosEnviadosProcesados;
            if (AppState.erroresCorreos == 0)
            {
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Resultado: correos completados. Nuevos: " + nuevos + ". Errores: 0.", 0);
                return;
            }

            SigmabotSync.Application.Common.Utilities.Wlog("Con error: " + AppState.erroresCorreos + ".", 0);
            worker.EscribirErroresUsuario();
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Resultado: correos completados con errores. Nuevos: " + nuevos + ". Errores: " + AppState.erroresCorreos + ".", 0);
        }

        private static void EscribirResumenFlujos(WorkflowExtractionWorker worker)
        {
            SigmabotSync.Application.Common.Utilities.Wlog("Flujos actualizados: " + AppState.totFlujosDescar + ".", 0);
            SigmabotSync.Application.Common.Utilities.Wlog("Pasos actualizados: " + AppState.totPasosFlujosDescar + ".", 0);
            if (AppState.erroresFlujos == 0)
            {
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Resultado: flujos completados. Flujos: " + AppState.totFlujosDescar
                    + ". Pasos: " + AppState.totPasosFlujosDescar + ". Errores: 0.", 0);
                return;
            }

            SigmabotSync.Application.Common.Utilities.Wlog("Con error: " + AppState.erroresFlujos + ".", 0);
            worker.EscribirErroresUsuario();
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Resultado: flujos completados con errores. Flujos: " + AppState.totFlujosDescar
                + ". Pasos: " + AppState.totPasosFlujosDescar + ". Errores: " + AppState.erroresFlujos + ".", 0);
        }

        /// <summary>
        /// Ejecuta FileUploadWithMetadata: lee DocumentosMetadata + DocumentosPath (CredencialBD) y envía a Aconex.
        /// </summary>
        private static async Task<EjecucionResumen> EjecutarFileUploadWithMetadataAsync(
            TrabajoConfiguracion trabajoConfig,
            Credencial credAconex,
            Credencial credBd,
            List<string> etapasEjecutadas)
        {
            string projectId = trabajoConfig.IdProyecto ?? string.Empty;
            string projectName = !string.IsNullOrWhiteSpace(trabajoConfig.Proyecto) ? trabajoConfig.Proyecto.Trim() : "Proyecto";
            string basePath = !string.IsNullOrWhiteSpace(trabajoConfig.BasePath) ? trabajoConfig.BasePath.Trim() : null;
            string tablaMetadata = FileUploadWithMetadataDefaults.ResolverTablaMetadata(trabajoConfig.TablaMetadata);
            string tablaPaths = FileUploadWithMetadataDefaults.ResolverTablaPaths(trabajoConfig.TablaPaths);

            SigmabotSync.Application.Common.Utilities.Wlog("Proyecto " + projectName + ".", 0);
            SigmabotSync.Application.Common.Utilities.Wlog(
                "Configuración FileUploadWithMetadata (IdTrabajo=" + trabajoConfig.IdTrabajo + "): Proyecto=" + projectName
                + ", IdProyecto=" + projectId + ", TablaMetadata=" + tablaMetadata + ", TablaPaths=" + tablaPaths
                + ", TablaHomologacion=" + FileUploadWithMetadataDefaults.ResolverTablaHomologacion(trabajoConfig.TablaHomologacion)
                + ", Pep=" + (trabajoConfig.Pep ?? "").Trim()
                + ", Credencial Aconex=" + credAconex.Nombre + " (" + credAconex.Aconex_Instancia + ")"
                + ", Credencial BD=" + credBd.Nombre + " → " + credBd.BD_Servidor + "/" + credBd.BD_BaseDatos, 1);
            SigmabotSync.Application.Common.Utilities.Wlog("", 0);

            using (var registerWritePort = new AconexRegisterWriteAdapter())
            {
                var worker = new FileUploadWithMetadataWorker(trabajoConfig, credAconex, credBd, registerWritePort);
                worker.OnProgress += (current, total) =>
                {
                    SigmabotSync.Application.Common.Utilities.Wlog($"[Progreso] {current} de {total}", 1);
                };
                worker.OnStatus += (status, nivel) =>
                {
                    string linea = nivel == 0 ? status : "[FileUpload] " + status;
                    SigmabotSync.Application.Common.Utilities.Wlog(linea, nivel);
                };

                await worker.RunAsync();
                etapasEjecutadas.Add("FileUploadWithMetadata");

                return new EjecucionResumen
                {
                    Tipo = TipoTrabajoIds.FileUploadWithMetadata,
                    FileUpload = worker.LastRunSummary
                };
            }
        }

        /// <summary>
        /// Lee settings.json sin validar (para inicializar log antes de mensajes de error).
        /// </summary>
        private static AconexSettings CargarSettings()
        {
            var settingsService = new SettingsService();
            return settingsService.Load();
        }

        /// <summary>
        /// Valida settings.json: conexión BD y clave de cifrado de credenciales (misma que la API).
        /// </summary>
        private static string InicializarDesdeSettings(AconexSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings?.DatabaseConnectionString))
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: DatabaseConnectionString no está configurado en settings.json", 0);
                SigmabotSync.Application.Common.Utilities.Wlog("Configura la conexión a la base de datos donde están las tablas Credenciales, Trabajos y TrabajosConfiguracion.", 0);
                return null;
            }

            _claveProtector = CredencialClaveProtectorFactory.CreateOptional(settings.Credenciales?.EncryptionKey);
            if (_claveProtector.IsEnabled)
                SigmabotSync.Application.Common.Utilities.Wlog("Cifrado credenciales: activo (Credenciales:EncryptionKey en settings.json).", 0);
            else
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Cifrado credenciales: sin EncryptionKey; claves en BD deben estar en texto plano (enc:v1: requiere la misma clave que la API).", 0);

            return ConnectionStringHelper.AsegurarTrustServerCertificate(settings.DatabaseConnectionString.Trim());
        }

        /// <summary>
        /// Obtiene la configuración del trabajo desde la base de datos y valida los datos mínimos requeridos.
        /// Devuelve null si no es posible continuar.
        /// </summary>
        private static TrabajoConfiguracion ObtenerYValidarConfiguracionTrabajo(int idTrabajo, string connectionString)
        {
            var trabajosService = new TrabajosService(connectionString);
            TrabajoConfiguracion trabajoConfig = trabajosService.GetConfiguracionByIdTrabajo(idTrabajo);

            if (trabajoConfig == null)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: No hay configuración en TrabajosConfiguracion para IdTrabajo=" + idTrabajo + " o el trabajo no está en estado 'Activo' en la tabla Trabajos. Configure IdProyecto y el resto de parámetros en esas tablas.", 0);
                return null;
            }
            if (!trabajoConfig.CredencialAconexId.HasValue)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: Falta CredencialAconex en TrabajosConfiguracion (Id de la credencial en tabla Credenciales).", 0);
                return null;
            }
            if (!trabajoConfig.CredencialBDId.HasValue)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: Falta CredencialBD en TrabajosConfiguracion (Id de la credencial en tabla Credenciales).", 0);
                return null;
            }

            string tipoTrabajo = (trabajoConfig.TipoTrabajo ?? "").Trim();
            if (tipoTrabajo == TipoTrabajoIds.FileUploadWithMetadata)
            {
                string tablaMetadata = FileUploadWithMetadataDefaults.ResolverTablaMetadata(trabajoConfig.TablaMetadata);
                string tablaPaths = FileUploadWithMetadataDefaults.ResolverTablaPaths(trabajoConfig.TablaPaths);
                string tablaHomologacion = FileUploadWithMetadataDefaults.ResolverTablaHomologacion(trabajoConfig.TablaHomologacion);
                if (!string.Equals(tablaMetadata, FileUploadWithMetadataDefaults.TablaMetadata, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(tablaPaths, FileUploadWithMetadataDefaults.TablaPaths, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(tablaHomologacion, FileUploadWithMetadataDefaults.TablaHomologacion, StringComparison.OrdinalIgnoreCase))
                {
                    SigmabotSync.Application.Common.Utilities.Wlog(
                        "ERROR: FileUploadWithMetadata requiere TablaMetadata=" + FileUploadWithMetadataDefaults.TablaMetadata
                        + ", TablaPaths=" + FileUploadWithMetadataDefaults.TablaPaths
                        + " y TablaHomologacion=" + FileUploadWithMetadataDefaults.TablaHomologacion + ".", 0);
                    return null;
                }
                if (string.IsNullOrWhiteSpace(trabajoConfig.Pep))
                {
                    SigmabotSync.Application.Common.Utilities.Wlog(
                        "ERROR: Falta Pep en TrabajosConfiguracion. Es el valor de DocumentosMetadata.PEP que se va a cargar (ej. 10031671).", 0);
                    return null;
                }
            }

            if (tipoTrabajo == TipoTrabajoIds.BechtelSync)
            {
                if (string.IsNullOrWhiteSpace(trabajoConfig.IdProyecto2))
                {
                    SigmabotSync.Application.Common.Utilities.Wlog("ERROR: BechtelSync requiere IdProyecto (Bechtel) e IdProyecto2 (SALFA).", 0);
                    return null;
                }
                if (!trabajoConfig.CorrTypeIdOrigen.HasValue || trabajoConfig.CorrTypeIdOrigen.Value <= 0)
                {
                    SigmabotSync.Application.Common.Utilities.Wlog("ERROR: BechtelSync requiere CorrTypeIdOrigen, el tipo de correspondencia de los transmittals Bechtel.", 0);
                    return null;
                }
            }

            return trabajoConfig;
        }

        /// <summary>
        /// Obtiene las credenciales de Aconex y de BD asociadas a la configuración del trabajo y valida que existan.
        /// Devuelve false si no es posible continuar.
        /// </summary>
        private static bool ObtenerYValidarCredenciales(
            TrabajoConfiguracion trabajoConfig,
            string connectionString,
            out Credencial credAconex,
            out Credencial credBd)
        {
            credAconex = null;
            credBd = null;

            var credService = new CredencialesService(connectionString, _claveProtector);
            credAconex = credService.GetById(trabajoConfig.CredencialAconexId.Value);
            credBd = credService.GetById(trabajoConfig.CredencialBDId.Value);

            if (credAconex == null)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: No se encontró Credencial Id=" + trabajoConfig.CredencialAconexId + " en la tabla Credenciales (CredencialAconex).", 0);
                return false;
            }
            if (credBd == null)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: No se encontró Credencial Id=" + trabajoConfig.CredencialBDId + " en la tabla Credenciales (CredencialBD).", 0);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Activa OAuth user-bound si hay Client ID y secreto; si no, deja Basic.
        /// </summary>
        private static bool ConfigurarAutenticacionAconex(Credencial credAconex)
        {
            AconexAuthSession.Configure(_settings?.AconexOAuth, credAconex);
            if (!AconexAuthSession.IsOAuthEnabled)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("Autenticación Aconex: Basic. OAuth no está configurado.", 0);
                return true;
            }

            try
            {
                AconexAuthSession.GetAccessToken();
                SigmabotSync.Application.Common.Utilities.Wlog(
                    "Autenticación Aconex: OAuth user-bound. API " + AconexAuthSession.ResourceServer + ".", 0);
                return true;
            }
            catch (Exception ex)
            {
                SigmabotSync.Application.Common.Utilities.Wlog("ERROR: No se pudo autenticar con OAuth de Aconex. " + ex.Message, 0);
                return false;
            }
        }
    }
}
