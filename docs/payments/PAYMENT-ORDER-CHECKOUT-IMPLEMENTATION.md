# Implementación del checkout QR y reservas de inventario

**Fecha:** 2026-12-04  
**Fase:** núcleo de creación de PaymentOrder.  
**Relacionado:** `IZIPAY-INTEGRATION-OMNISTOCK.md` y `PAYMENT-ORDER-STOCK-RESERVATION-DESIGN.md`.

## Alcance implementado

Esta fase incorpora una API de checkout independiente de la venta final:

- `POST /api/PaymentOrders`: valida la solicitud, recalcula el precio en el backend, genera un snapshot de venta inmutable, persiste `PaymentOrder` y `PaymentOrderItem`, y reserva inventario dentro de la misma transacción.
- `GET /api/PaymentOrders/{publicId}`: consulta el estado y las líneas mediante referencia pública, limitando el acceso al creador o al rol desarrollador.
- `POST /api/PaymentOrders/{publicId}/cancel`: permite cancelar y liberar reservas solo si el estado de los intentos permite la liberación segura.

El cliente envía una clave idempotente (`OperationKey`). La API calcula una huella de la solicitud normalizada y devuelve la orden existente cuando la misma clave se repite con los mismos datos. Reutilizarla con datos diferentes o desde otro usuario se rechaza.

## Integridad comercial

- El importe y el precio unitario final se calculan con la lógica actual de Quick Sale, incluidos cliente y beneficios aplicables.
- El snapshot incluye datos originales necesarios para validar idempotencia y los valores calculados que necesitará una futura materialización.
- Se guardan las series seleccionadas para que la reserva corresponda a unidades concretas.
- No se crea `Sale`, `SaleDetail`, `Movement` ni `ArticleUnitOperation` al iniciar el checkout.
- El stock físico no cambia. Las reservas activas reducen el disponible.
- Se añadió `PaymentType.IzipayQr` al final del enum para conservar los valores históricos. Los endpoints de venta directa y el procesador interno rechazan ese valor: solo la futura confirmación de proveedor podrá materializarlo como venta.

## Afiliación y vencimiento

La creación requiere al menos una afiliación Izipay activa y completa para la empresa. Puede haber una afiliación activa en Sandbox y otra en Production al mismo tiempo: `PaymentOrder` no elige ni fija el ambiente. La fase de inicio de `PaymentAttempt` deberá recibir el ambiente explícitamente y vincular el intento a la cuenta exacta de ese ambiente. Este endpoint no lee, descifra ni devuelve credenciales.

La reserva usa una ventana interna inicial de **10 minutos**, definida en la API. Este valor NO representa ni pretende anticipar el TTL de un QR Izipay. La futura integración debe ajustar el vencimiento al dato confirmado por el proveedor. No se debe liberar por el reloj del navegador; la liberación debe pasar por la verificación del estado del intento.

## Fuera de alcance intencional

- No se genera QR, enlace de pago ni solicitud HTTP a Izipay.
- No se crea un `PaymentAttempt` ni se marca un cobro como aprobado.
- No se materializa una venta desde una confirmación del proveedor.
- No se implementa IPN/webhook, consulta de estado, firma ni reconciliación.
- No se habilita Yape como pago manual alternativo.
- No hay cambios en Angular/POS.

Estos puntos requieren la siguiente fase del adaptador, con la especificación técnica real de Izipay. Una redirección del navegador, una captura o el tiempo transcurrido no se considerarán confirmación.

## Seguridad y pruebas

Las rutas son autenticadas y usan el ámbito de empresa derivado de los claims; nunca aceptan `CompanyId` desde el body. La lectura no devuelve `SaleSnapshotJson`, credenciales ni información protegida.

Las pruebas cubren creación con stock reservado sin venta/movimiento, idempotencia, reutilización conflictiva de clave, cuenta Izipay activa, reserva serializada, cancelación y permisos de lectura. Las pruebas unitarias InMemory validan reglas; la concurrencia real de `FOR UPDATE` se debe verificar posteriormente contra PostgreSQL.
