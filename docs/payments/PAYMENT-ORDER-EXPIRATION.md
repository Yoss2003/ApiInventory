# Expiración automática de órdenes de pago

## Comportamiento

La API revisa cada minuto las órdenes que cumplen todas estas condiciones:

- Estado `AwaitingPayment`.
- `ExpiresAtUtc` definido y vencido.
- Sin intentos de pago pendientes de reconciliación.

El barrido procesa como máximo 100 órdenes por ciclo, en orden de vencimiento. Cada lote usa un scope nuevo y, por tanto, un `AppDbContext` nuevo.

## Protección de intentos ambiguos

Los intentos `Created` todavía no se han enviado al proveedor y pueden cancelarse al expirar la orden. Los estados `Rejected`, `Expired` y `Cancelled` son terminales no aprobados.

Un intento `Pending`, `Approved` o `ReviewRequired` impide la expiración automática. La reserva se conserva hasta que una futura integración de consulta/IPN permita reconciliar el resultado externo. El worker no marca ese intento como fallido, no vuelve a enviarlo y no libera su stock.

## Concurrencia y atomicidad

El procesador selecciona candidatos sin modificarlos. Luego delega cada cierre a `IInventoryReservationService.ReleaseAsync`, que vuelve a comprobar el estado dentro de la transacción y bloquea primero la orden de pago. La misma regla de bloqueo se comparte con el despacho del intento.

Así, si el despacho gana la carrera, la expiración detecta el intento pendiente y conserva la reserva. Si la expiración gana, cierra la orden y cancela el intento local `Created`, por lo que el despacho posterior ya no puede iniciarse.

La liberación actualiza las reservas y el estado de la orden en la misma transacción. No cambia el stock físico, no crea ventas ni movimientos.

## Límites actuales

La frecuencia de barrido es de un minuto; el tamaño de lote es 100 órdenes. Los intentos enviados o de resultado desconocido seguirán reteniendo el stock hasta que se implemente la reconciliación específica del proveedor. Este comportamiento es deliberado para evitar vender unidades que todavía podrían haberse cobrado.
