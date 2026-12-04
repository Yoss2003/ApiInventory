# Preparación del adaptador de pagos

**Estado:** frontera provider-neutral registrada; contrato específico de Izipay aún pendiente.  
**Alcance:** no implementa llamadas HTTP, SDK, token, QR ni firma de Izipay.

## Frontera de adaptadores

- `IPaymentProviderAdapter` define el punto de extensión para crear una sesión de checkout.
- `IPaymentProviderAdapterRegistry` resuelve el adaptador por código de proveedor, sin acoplar servicios de aplicación a Izipay.
- `PaymentProviderAdapterRegistry` valida códigos vacíos y registros duplicados al construirse; la resolución no distingue mayúsculas/minúsculas.
- `PaymentProviderCheckoutRequest` es un contrato interno backend. Puede transportar credenciales descifradas únicamente dentro del proceso API; no es un DTO HTTP y no debe serializarse ni registrarse en logs.
- `PaymentProviderCheckoutSession` normaliza los valores de sesión requeridos por el checkout público (`authorization` y `keyRSA` según la documentación pública Web Core), sin exponer credenciales de afiliación.

La API registra el resolver, pero no registra un adaptador Izipay ficticio. El proveedor no se considera disponible hasta que exista una implementación real basada en el contrato autenticado de la afiliación.

## Punto de despacho persistente

`IPaymentAttemptDispatchService.MarkPendingForDispatchAsync` es la frontera que debe invocar el futuro adaptador inmediatamente antes de su primer envío externo.

- Bloquea primero la `PaymentOrder` con `FOR UPDATE`, siguiendo el orden de concurrencia del módulo.
- Comprueba que la orden y todas las reservas sigan activas y vigentes.
- Comprueba que la afiliación exacta asociada al intento siga activa.
- Rechaza datos externos ya presentes en un intento `Created`.
- Persiste `Pending` en una transacción y solo después devuelve el control al adaptador.
- Rechaza una segunda transición para el mismo intento. `Pending` significa enviado o resultado potencialmente desconocido y requiere conciliación; nunca se reinicia a `Created` por timeout.

Este servicio no hace I/O de red, no descifra credenciales y no acepta llamadas desde Angular. La siguiente capa específica de Izipay deberá obtener el token antes de devolver datos públicos al checkout, manteniendo los secretos siempre en el backend.

## Concurrencia PostgreSQL en CI

La suite levanta PostgreSQL 17 como servicio. `PostgreSqlPaymentOrderLockTests` comprueba que el `FOR UPDATE` de `PessimisticLockRepository` realmente bloquea una segunda transacción hasta que la primera confirma.

Para ejecutar esa prueba localmente, define:

```bash
OMNISTOCK_TEST_POSTGRES="Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=postgres"
dotnet test InventoryAPI.sln -c Release
```

La prueba de bloqueo se omite localmente si la variable no está configurada. En GitHub Actions siempre se configura el servicio PostgreSQL.

## Pendiente de la documentación de Izipay

No se agregan contratos especulativos. Al recibir la especificación por afiliación se implementarán, en una fase separada, el token, la carga del SDK, el QR exclusivo, la autenticación IPN, las consultas de estado y la reconciliación con los campos y algoritmos oficiales.
