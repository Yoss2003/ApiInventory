# Ciclo de vida interno de PaymentAttempt

**Fase:** preparación local de intentos.  
**Estado:** sin llamadas al proveedor, sin QR y sin confirmación de pago.

## Contrato implementado

- POST /api/PaymentOrders/{publicId}/attempts: prepara un intento para el ambiente explícito Sandbox o Production.
- GET /api/PaymentOrders/{publicId}/attempts/{attemptId}: consulta metadatos del intento dentro del ámbito de la orden y de la empresa.

La empresa y el usuario se obtienen del JWT. El cliente no puede enviar CompanyId, CompanyPaymentAccountId, importe, moneda ni estado del intento.

## Validaciones del backend

Antes de crear el intento, la API:

1. Bloquea la PaymentOrder con el mismo bloqueo pesimista que usa el módulo de reservas.
2. Comprueba que el usuario sea el creador de la orden o un desarrollador.
3. Resuelve idempotencia por empresa y OperationKey. Reutilizar la clave con otra orden o ambiente produce conflicto.
4. Exige que la orden siga AwaitingPayment, no esté pagada y su ventana interna no haya vencido.
5. Verifica que todas las reservas de inventario de la orden sigan activas.
6. Impide un nuevo intento cuando existe otro en Created, Pending, Approved o ReviewRequired. Solo Rejected, Expired y Cancelled permiten preparar otro intento.
7. Selecciona la afiliación Izipay por empresa y ambiente solicitado; exige estado Active.
8. Descifra y autentica las credenciales con el contexto de empresa, proveedor, ambiente y comercio. El plaintext no se devuelve ni se registra.
9. Persiste el importe y moneda de la orden, sin aceptar valores de pago desde Angular.

## Significado de estados

- Created: preparación local persistida. No se ha enviado ninguna solicitud al proveedor.
- Pending: la integración externa ya inició una operación o su resultado puede ser desconocido. Bloquea nuevos intentos y la liberación de reservas.
- Approved: estado que solo podrá establecer una confirmación autenticada y reconciliada del proveedor.
- Rejected, Expired, Cancelled: estados terminales reconciliados que permiten evaluar un intento posterior.
- ReviewRequired: estado ambiguo que bloquea nuevos intentos y liberación hasta revisión.

La siguiente implementación del adaptador deberá persistir Pending antes de ejecutar una llamada de red. Si hay timeout o se desconoce si Izipay aceptó el cobro, el intento no puede volver a Created ni tratarse como rechazado sin consultar/reconciliar la operación.

Al cancelar o expirar una orden, un intento que permanezca en Created se considera no enviado y se cierra como Cancelled dentro de la misma transacción que libera las reservas. Los estados Pending, Approved y ReviewRequired nunca se cancelan automáticamente.

## Protección de producción

Payments:AllowProductionAttempts controla la preparación de intentos Production. Su valor por defecto en appsettings.json es false; se requiere habilitación explícita en la configuración segura del backend. Esta compuerta no activa cobros por sí sola: este módulo no hace solicitudes HTTP al proveedor.

## Límites

- No se generan QR, links, tokens ni referencias externas.
- No se implementa cliente HTTP Izipay, webhook/IPN, firma ni consulta de estado.
- No se cambia PaymentOrder a Paid ni se crea Sale, Movement o descuento de stock.
- No se cambia el TTL interno de reserva ni se asume que represente el vencimiento del QR de Izipay.
- No se exponen ProviderResponseJson, credenciales cifradas o plaintext.

La integración externa se construirá contra los documentos oficiales específicos de la afiliación y ambiente correspondiente.
