# Comunicación SOAP con SUNAT: respuesta y seguridad de reenvío

## Respuesta de sendBill
OmniStock reconoce los campos binarios `applicationResponse` y `document`
dentro de la respuesta SOAP de `sendBill`. Ambos pueden contener el ZIP CDR.
La extracción se limita al SOAP Body y no acepta coincidencias del Header.

Una respuesta HTTP 200 no demuestra aceptación. La aceptación se registra
solo después de decodificar el ZIP y procesar una CDR con código `0`.

## Envío de facturas
Antes de iniciar la llamada de red se persiste `SubmittedAtUtc`. Si la llamada
termina sin una CDR verificable, el comprobante pasa a `ReviewRequired` y no
se reenvía automáticamente. En producción se intenta consultar la CDR cuando
el servicio está disponible. En Beta no se presupone que `getStatusCdr` esté publicado.

## Resumen diario
Antes de `sendSummary` se persiste el inicio del envío en el resumen y en el
comprobante. Si se pierde la respuesta que contenía el ticket, se bloquea el
reenvío automático. Cuando ya existe ticket, los intentos posteriores consultan
`getStatus` con ese ticket, sin generar otro resumen.

## Diagnóstico y datos sensibles
Los logs incluyen método, host, estado HTTP, tipo de contenido, duración,
nombres de elementos directos del SOAP Body y SOAP Fault saneado. No registran
cuerpos SOAP, credenciales, certificados, XML firmado, ZIP, CDR ni base64.

## Límites
Una falla de transporte, HTTP 200 sin CDR o ausencia de ticket no permite
inferir aceptación o rechazo. El documento queda en revisión para conciliación.
