# Sincronización Bechtel → SALFA

Tipo de trabajo: `BechtelSync`.

La ida lee transmittals del proyecto Bechtel y crea o actualiza el documento en SALFA. El número SALFA lo asigna Aconex. El Document No de Bechtel queda en el campo Código Bechtel.

ProjectSync Codelco–SALFA no cambia.

## Qué ya hace la ida

- Busca transmittals de Bechtel por bandeja, `corrtypeid` y días de lookback.
- Omite un mail ya procesado y una revisión ya sincronizada.
- Lee metadata y registro del documento Bechtel.
- Homologa estatus, disciplina y Client Doc Type con la hoja V3 del 2026-12-17.
- Arma el tipo SALFA con la clase del Client Doc Type: Plano → Plano Externo, Documento → Documento Externo.
- Calcula CMA con los 4 dígitos del código Bechtel. Ejemplo: `26801-220-C0-0870-00006` → `0870`.
- Completa los valores por omisión de la hoja de campos.
- Si el documento no existe en SALFA, lo crea. Si ya existe, publica revisión nueva y solo cambia revisión, estatus, fecha y archivo.

## Configuración mínima

| Parámetro | Uso |
|---|---|
| IdProyecto | Proyecto Bechtel. En la muestra del Excel: `1207992077`. |
| IdProyecto2 | Proyecto SALFA destino. |
| CorrTypeIdOrigen | Tipo de correspondencia de los transmittals Bechtel. |
| BandejaOrigen | `inbox` o `sentbox`. Si falta, `inbox`. |
| CampoCodigoBechtel | Campo SALFA del número Bechtel. Si falta, se busca `CdigoBechtel_singleLineText`. |
| CampoCodigoCliente | Campo SALFA del Client Doc No. Si falta, se busca `CdigoCliente_singleLineText`. |
| DiasLookbackTransmittal | Días hacia atrás. Default 30. |
| CamposConsulta | Campos extra a leer del registro Bechtel, separados por coma. |

## Pendiente para cerrar la sincronización

1. Confirmar el proyecto SALFA destino. El Excel habla de ENTSCC02; falta el project id.
2. Confirmar bandeja y `corrtypeid` de los transmittals Bechtel. La muestra es `BECHTEL-TRN-005174`.
3. Confirmar el identificador real en SALFA de Código Bechtel, Código Cliente, Emisor, Notas adicionales, Confidencial y Estado Control As-built.
4. Definir qué hacer con los 40 Client Doc Type marcados NA. Hoy el documento se omite y el mail se reintenta.
5. Definir qué hacer con las disciplinas Marine, Nuclear y Rail Systems, marcadas NA. Hoy se omiten.
6. El Type Functional no tiene tipo SALFA. Si el Client Doc Type tampoco define Plano o Documento, el documento se omite.
7. La hoja de campos pone Emisor = Cliente. La hoja de carga pone Emisor = Salfa Montajes. La ida usa Salfa Montajes, como la carga.
8. La hoja de campos pide CWA General y CWP CWP00. La hoja de carga dejó CWA y CWP vacíos. La ida usa los valores por omisión.
9. Confirmar si CMA debe quedar solo con los 4 dígitos (`0870`) o con el nombre del área.
10. Origen no viene en la hoja. La ida usa Externo, igual que la ida Codelco–SALFA.
11. N° Transmittal se completa con el número del mail. Falta confirmar el campo SALFA; se envía `NDeDocumento3_singleLineText`.
12. No está la vuelta SALFA → Bechtel: campos, estatus que disparan el envío y número de documento.
13. No está definido si un transmittal Bechtel se filtra por asunto o por estatus del documento.
14. Falta crear el trabajo en base, con credenciales, y probar un transmittal real.
15. El configurador web todavía no muestra el tipo `BechtelSync`; el worker sí lo ejecuta.
16. Las homologaciones van en el worker. Todavía no se pueden editar desde tablas sin volver a publicar.
