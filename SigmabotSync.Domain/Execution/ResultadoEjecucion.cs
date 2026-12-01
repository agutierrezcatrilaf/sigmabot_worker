namespace SigmabotSync.Domain.Execution
{
    /// <summary>
    /// Resultado de una ejecución que sí llegó a terminar, o que se interrumpió.
    /// <see cref="TerminadoConErrores"/> significa que el proceso completó la revisión
    /// y algunos elementos no se pudieron procesar. <see cref="Error"/> es una falla del proceso.
    /// </summary>
    public static class ResultadoEjecucion
    {
        public const string Exitoso = "Exitoso";
        public const string TerminadoConErrores = "Terminado con errores";
        public const string Error = "Error";
    }
}
