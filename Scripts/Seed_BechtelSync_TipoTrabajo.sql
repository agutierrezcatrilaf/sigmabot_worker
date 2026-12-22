-- Alta del tipo BechtelSync. No crea el trabajo: el IdTrabajo, los proyectos y CorrTypeIdOrigen se configuran aparte.
-- IdProyecto = Bechtel, IdProyecto2 = SALFA.

IF OBJECT_ID(N'dbo.TiposTrabajo', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.TiposTrabajo WHERE Codigo = N'BechtelSync')
BEGIN
    INSERT INTO dbo.TiposTrabajo (Codigo, Nombre, Descripcion, Orden, Activo)
    VALUES (
        N'BechtelSync',
        N'Sincronización Bechtel → SALFA',
        N'Lee transmittals de Bechtel y crea o actualiza documentos en SALFA. No usa las reglas de ProjectSync Codelco-SALFA.',
        50,
        1);
    PRINT 'Tipo BechtelSync insertado.';
END
ELSE
    PRINT 'Tipo BechtelSync ya existe o la tabla TiposTrabajo no está en esta base.';
GO
