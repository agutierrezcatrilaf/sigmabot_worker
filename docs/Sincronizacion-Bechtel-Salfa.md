# Sincronización Bechtel ↔ SALFA

Tipo de trabajo: `BechtelSync`.

La ida lee transmittals del proyecto Bechtel y crea o actualiza el documento en SALFA. El número SALFA lo asigna Aconex. El Document No de Bechtel queda en el campo Código Bechtel.

La vuelta lee workflows completados de SALFA. Si el documento SALFA tiene Código Bechtel, actualiza ese documento en Bechtel: revisión, estatus homologado, fecha y archivo. No crea documentos nuevos en Bechtel.

ProjectSync Codelco–SALFA no cambia.

## Autenticación Aconex

El worker pide un token OAuth user-bound al Lobby de Oracle y llama la API con `Authorization: Bearer`. El servidor de recursos es `https://api.aconex.com`.

En `settings.json`, sección `AconexOAuth`:

- `ClientId` y `ClientSecret` del cliente user-bound.
- `UserId` y `UserSite` solo si la cuenta Lobby tiene más de una cuenta Aconex. Ese `UserId` es el de la cuenta Aconex ligada al Lobby, y puede no coincidir con `Aconex_UserId` de la credencial.
- También se pueden usar las variables `ACONEX_CLIENT_ID` y `ACONEX_CLIENT_SECRET`.

Si esa sección no está, el worker sigue usando Basic con usuario y clave de la credencial. El token dura 1 hora y se renueva pidiendo uno nuevo; este flujo no entrega refresh token.

## Qué ya hace la ida

- Busca transmittals de Bechtel por bandeja, `corrtypeid` y días de lookback.
- Omite un mail ya procesado y una revisión ya sincronizada.
- Lee metadata y registro del documento Bechtel.
- Homologa estatus, disciplina y Client Doc Type con la hoja V3 del 2026-12-17.
- Arma el tipo SALFA con la clase del Client Doc Type: Plano → Plano Externo, Documento → Documento Externo.
- Calcula CMA con los 4 dígitos del código Bechtel. Ejemplo: `26801-220-C0-0870-00006` → `0870`.
- Completa los valores por omisión de la hoja de campos.
- Si el documento no existe en SALFA, lo crea. Si ya existe, publica revisión nueva y solo cambia revisión, estatus, fecha y archivo.

## Qué ya hace la vuelta

- Busca workflows SALFA en estado complete, con `updated_after` según los días de lookback.
- Toma cada documento del workflow.
- Omite el documento si no tiene Código Bechtel.
- Si `IdEstatusDocumentoDestino` tiene valores, solo sigue con esos estatus SALFA.
- Homologa el estatus SALFA de vuelta a Bechtel con la misma hoja V3.
- Busca en Bechtel el Document No guardado en Código Bechtel y publica una revisión nueva.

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
| IdEstatusDocumentoDestino | Vuelta: estatus SALFA permitidos, separados por coma. Vacío = no filtra. |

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
12. Confirmar qué estatus SALFA deben disparar la vuelta. Hoy, si `IdEstatusDocumentoDestino` está vacío, vuelve cualquier estatus que tenga homologación a Bechtel.
13. No está definido si un transmittal Bechtel se filtra por asunto o por estatus del documento.
14. Falta crear el trabajo en base, con credenciales, y probar un transmittal real.
15. El configurador web todavía no muestra el tipo `BechtelSync`; el worker sí lo ejecuta.
16. Las homologaciones van en el worker. Todavía no se pueden editar desde tablas sin volver a publicar.
