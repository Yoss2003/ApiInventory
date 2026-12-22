# Diseño de órdenes de pago y reservas de inventario para QR

**Fecha:** 2026-12-03  
**Fase:** 1 — auditoría de impacto y diseño del dominio.  
**Relacionado:** `docs/payments/IZIPAY-INTEGRATION-OMNISTOCK.md`  
**Estado:** diseño propuesto para revisión; sin cambios productivos.

## 1. Decisión central: una orden de pago no será todavía una venta

La revisión del código confirma que muchos consumidores actuales interpretan cada fila de `Sales` y cada movimiento de salida de venta como una operación ya registrada y finalizada.

Por eso, el QR no debe crear una fila `Sale` antes de tener el pago aprobado. Se propone persistir primero una **PaymentOrder (orden de pago / checkout)** independiente. Solo cuando la API valide que Izipay aprobó el cobro se convertirá esa orden en una venta real:

- Antes del pago: existe una PaymentOrder y una reserva de stock. No existe todavía una Sale ni un movimiento de venta.
- Después de la confirmación: se crea Sale, SaleDetail, Movement, ArticleUnitOperation (si corresponde), historial de beneficios y cualquier relación aplicable; se consume la reserva.
- Ante fallo o expiración confirmada: se libera la reserva sin crear una Sale ni un movimiento.
- Ante resultado ambiguo o pago tardío: la orden queda en un estado de revisión; nunca se debe crear una segunda solicitud de cobro a ciegas.

Esta separación reduce el impacto sobre ventas históricas, reportes y consultas actuales, y evita presentar una venta pendiente como cobrada.

## 2. Auditoría del flujo actual de ventas

### 2.1 Venta rápida POS

Archivos revisados:
- `Controllers/SalesController.cs`
- `Services/IServices/ISaleService.cs`
- `Services/SaleService.cs`
- `Services/SalePaymentResolver.cs`
- `Models/Sale.cs`
- `Models/DTO/SaleDtos.cs`
- WebInventory: `src/app/features/movements/quick-sale-form/quick-sale-form.ts`
- WebInventory: `src/app/core/services/sales.ts`

El flujo de `POST /Sales/quick` recibe un artículo, cantidad, precio, cliente, beneficio, método de pago, clave idempotente y, para artículos serializados, IDs de las unidades.

La API:
1. Resuelve el método de pago y valida el ámbito de la empresa.
2. Recalcula precio/beneficio y comprueba el cliente; no debe confiar en el total calculado por Angular.
3. Abre una transacción y bloquea la fila de Article usando `FOR UPDATE`.
4. Valida stock y disponibilidad de las series.
5. Crea inmediatamente Sale y SaleDetail.
6. Descuenta `Article.Stock`.
7. Registra uso de beneficio, Movement con `DocumentNumber = VENTA-{saleId}`, ArticleUnitOperation para series y SaleOperation para idempotencia.
8. Confirma la transacción y devuelve `saleId`.

Este endpoint no tiene un estado de cobro pendiente: una respuesta exitosa significa que la venta y el descuento de inventario ya fueron registrados.

### 2.2 Segundo camino de creación de ventas

También existe `POST /Sales`, que llama a `CreateAuthorizedSaleAsync` y `ProcessSaleAsync`. Este camino bloquea los artículos, crea Sale, descuenta stock y registra movimientos en una transacción.

Por tanto, no basta con cambiar el componente QuickSaleForm. Al introducir Izipay deben auditarse y protegerse ambos caminos para impedir que una petición nueva registre Yape/Plin/Bim como pago completado sin confirmación externa.

### 2.3 Métodos de pago heredados

`SalePaymentResolver` permite Yape, Plin y Bim dentro del grupo Billetera digital. `GET /Sales/payment-methods` también publica esos tres valores.

La nueva experiencia debe presentar una única opción de cobro QR interoperable de Izipay, no pedir al cajero que seleccione una billetera. Los valores de enum y las ventas antiguas se conservarán para lectura histórica; las nuevas ventas QR deben quedar vinculadas al proveedor y a su transacción real.

Las rutas de creación de venta directa no deben aceptar esos métodos heredados como ventas pagadas una vez habilitado el flujo automático. La contingencia manual Yape tendrá un camino separado y auditado.

## 3. Impacto en listados, historial e informes

### 3.1 Vista «Salidas, asignaciones y ventas»

WebInventory `SalidasComponent` obtiene los movimientos y filtra:
- Ventas: `ActionId === 2`, con `PaymentMethod` informado y distinto de `N/A`.
- Traspasos/retiros: `ActionId === 3` o salidas sin método de pago.

La tabla de ventas deriva de movimientos y reconoce el ID con `DocumentNumber = VENTA-{saleId}`. Por eso, crear un movimiento al iniciar el QR haría que el POS muestre como venta registrada un cobro todavía pendiente.

Con PaymentOrder independiente, la vista actual seguirá mostrando solo ventas confirmadas porque el movimiento de venta se crea después del webhook validado. Más adelante puede agregarse una vista separada de «Cobros pendientes» si el negocio la necesita, sin contaminar el historial de ventas.

### 3.2 Historial de ventas y consultas de detalle

- `GET /Sales` devuelve ventas visibles desde `SaleService.GetVisibleSalesAsync`.
- `GET /SaleDetails` se conserva como ruta de compatibilidad y devuelve los detalles de las ventas visibles para el usuario; la implementación vive en `SalesController` y reutiliza el mismo ámbito de inventarios que `GET /Sales`.
- La vista Salidas usa `GET /Movements`, consulta cancelaciones y calcula las ventas a partir de movimientos.
- `CustomerBenefitService.GetPurchaseHistoryAsync` consulta `Sales` para el historial de compras de cada cliente.
- El detalle de venta en el POS usa el movimiento y su referencia `VENTA-{id}`; las ventas a cuotas consultan además sus cronogramas.

Al crear Sale solo tras el pago aprobado, estos consumidores continúan recibiendo ventas finalizadas y no necesitan contabilizar órdenes pendientes. De todos modos se requiere revisar consultas adicionales y pruebas de regresión durante la implementación.

### 3.3 Caché del frontend

`ApiCacheService` asigna una caché breve a rutas `/movements`, `/sales` y `/assignments`. Los endpoints nuevos de estado de pago deben ser `no-store`/sin caché. Al confirmar el pago, el frontend debe invalidar o refrescar los datos de movimientos/ventas sin depender de esperar el TTL existente.

## 4. Diseño propuesto del dominio

### 4.1 PaymentOrder (orden de pago)

Representa el checkout que el POS inicia. Debe almacenar, como mínimo:

- ID interno y referencia pública no adivinable.
- CompanyId y UserId que iniciaron el cobro.
- Estado de la orden y fechas de creación, vencimiento, aprobación/cancelación.
- Clave idempotente de OmniStock.
- Importe final calculado por API y moneda.
- Datos de cliente necesarios para materializar la venta.
- Snapshot de precio, descuento y beneficio aplicado (no recalcular un precio diferente cuando llegue el webhook).
- Observaciones y metadatos de la venta.
- SaleId nullable, que se establece solo cuando la venta se materializa.

La orden debe persistir todos los datos que la API necesita para finalizar la venta sin depender de que el navegador siga abierto ni de que Angular vuelva a enviar datos modificables.

### 4.2 PaymentOrderItem (línea reservada)

Debe guardar ArticleId, cantidad, precio unitario final y el snapshot necesario para crear SaleDetail. Para series, debe relacionarse con IDs concretos de `ArticleDetails`.

Aunque el POS actual crea una venta rápida de un artículo, conviene que el modelo de orden admita varias líneas para no limitar la arquitectura futura.

### 4.3 PaymentAttempt (intento en el proveedor)

Una orden puede necesitar más de un intento cuando uno termina definitivamente rechazado y todavía no ha expirado la orden. Cada intento debe registrar:

- PaymentOrderId, CompanyId, proveedor y cuenta comercial utilizada.
- Clave/referencia de idempotencia de OmniStock.
- Identificadores externos devueltos por Izipay.
- Importe y moneda esperados.
- Estado normalizado, vencimiento y marcas de tiempo.
- Resumen de respuesta y códigos necesarios para soporte, sin guardar datos sensibles innecesarios.

No se debe crear otro intento mientras el resultado del anterior sea desconocido o pueda terminar en cobro. El mecanismo para consultar/reintentar con la misma referencia depende de lo que Izipay confirme.

### 4.4 CompanyPaymentAccount (afiliación por empresa)

Cada afiliación Izipay se asociará a una CompanyId. Guardará identificador/código de comercio, ambiente, estado de conexión y referencias a secretos cifrados. Los secretos no se incluirán en DTOs de lectura ni se entregarán a Angular.

El diseño debe permitir más de una afiliación por empresa solo si Izipay confirma que una empresa puede operar múltiples códigos/terminales; no se impondrá una restricción de cardinalidad que contradiga el contrato comercial definitivo.

### 4.5 Registro de eventos/IPN

El receptor de notificaciones debe permitir idempotencia y auditoría:
- Identidad del evento/transacción del proveedor.
- Cuenta comercial/empresa y PaymentAttempt correlacionados.
- Resultado de verificación de autenticidad.
- Fecha de recepción y procesamiento.
- Estado de procesamiento y hash/resumen saneado.

El índice único utilizará el identificador estable que Izipay entregue para esa versión. No se inventará un formato de firma ni de evento antes de recibir la especificación particular.

## 5. Estrategia de reserva de inventario

### 5.1 Por qué no mantener un bloqueo SQL durante el pago

No se debe conservar una transacción ni un `SELECT FOR UPDATE` abierto mientras el cliente escanea el QR y espera la respuesta bancaria. El pago puede tardar, y mantener una conexión/lock durante ese tiempo bloquearía operaciones legítimas y haría frágil el sistema.

### 5.2 Reserva persistente independiente

Se propone una reserva con vencimiento ligada a PaymentOrder y detalles de reserva para cada artículo/unidad:

- Artículos estándar o a granel: reservar una cantidad decimal.
- Artículos serializados: reservar cada `ArticleDetailId` seleccionado, no solo una cantidad.
- La reserva permanece activa mientras el pago pueda completarse.
- La reserva se consume cuando se materializa una venta aprobada.
- La reserva se libera solo cuando el intento fue rechazado/cancelado o la expiración esté confirmada de manera definitiva por el proveedor.

La columna `Article.Stock` seguirá representando el stock físico contabilizado. El disponible para nuevas operaciones será stock físico menos reservas activas de cantidad; para serializados también se excluirán las series reservadas.

No se recomienda disminuir `Article.Stock` al abrir el QR: eso mezclaría una reserva temporal con un movimiento/venta real y podría dejar el kardex inconsistente.

### 5.3 Concurrencia y orden de bloqueo

El alta, consumo y liberación de reservas deben ocurrir en transacciones breves. Para reservar:
1. Agrupar líneas por ArticleId y ordenar los IDs ascendentemente.
2. Bloquear cada artículo con el mecanismo existente de `PessimisticLockRepository.LockArticleAsync`.
3. Recalcular reservas activas dentro de la transacción.
4. Comprobar stock disponible y permisos de inventario.
5. En serializados, validar cada serie activa, no vendida/asignada y no reservada por otra orden.
6. Persistir orden, líneas y reserva en la misma transacción.

Todos los caminos que consumen o reducen stock deberán respetar el mismo bloqueo de Article y la misma fórmula de stock disponible. Si un escritor no consulta reservas, podría vender, asignar o retirar una unidad ya reservada para un QR. No será suficiente proteger solo QuickSale.

### 5.4 Escrituras que deben integrarse con las reservas

La auditoría encontró estos caminos:
- `SaleService.QuickSaleAsync`: venta POS inmediata.
- `SaleService.ProcessSaleAsync`: creación de venta por `POST /Sales`.
- `AssignmentService.AssignAsync`: descuenta stock y reserva series en custodia.
- `MovementService.CreateAsync`: permite entradas/salidas manuales y descuenta stock en salidas.
- `ArticleService.UpdateArticleAsync`: permite ajustar stock de artículos no serializados; debe impedir reducirlo por debajo de las reservas vigentes.
- `SerialUnitService.DecommissionUnitAsync`: da de baja una serie; debe rechazar una unidad reservada por un pago pendiente.
- `MovementService.CancelStockMovementAsync`: una reversión de entrada puede reducir stock; debe proteger la parte comprometida por reservas.
- Lectura de unidades: `SerialUnitService.GetAvailableUnitsAsync` debe excluir series reservadas además de las que ya tienen `ArticleUnitOperation` vigente.

Operaciones que incrementan stock (nueva entrada, alta de series) deben conservar su semántica, pero continuar usando el bloqueo del artículo. La importación actual rechaza códigos de artículos ya existentes y crea artículos nuevos; no sustituye stock de artículos existentes, pero debe mantener validaciones de stock inicial.

### 5.5 Vencimiento y pagos tardíos

No se liberará stock solo porque el temporizador de Angular llegue a cero. La API debe conocer el vencimiento efectivo que Izipay atribuye al QR y, de acuerdo con el contrato, consultar/recibir un estado definitivo antes de liberar la reserva.

Si llega una confirmación de pago después de que la reserva se liberó:
- Verificar primero la autenticidad, importe, moneda, comercio y referencia.
- Comprobar si aún puede materializarse la venta sin romper el stock disponible.
- Si no hay stock disponible o existe cualquier inconsistencia, registrar el dinero recibido en estado de revisión y seguir el procedimiento de devolución/reconciliación que Izipay confirme.
- Nunca ignorar un pago aprobado ni crear una venta con stock negativo.

No se permitirá activar Yape manual si un intento Izipay está en estado desconocido; primero debe reconciliarse para evitar doble cobro.

## 6. Confirmación atómica de pago y venta

Al recibir IPN:
1. Identificar la afiliación y PaymentAttempt sin confiar en un CompanyId enviado por el navegador.
2. Validar la autenticidad del mensaje conforme a la guía específica de Izipay.
3. Comparar comercio, referencia, importe, moneda y estado final con los datos almacenados.
4. Insertar/deduplicar el evento.
5. Bloquear PaymentOrder y artículos de forma ordenada.
6. Si la orden no fue procesada antes y la reserva sigue válida, crear Sale y SaleDetails a partir del snapshot persistido.
7. Consumir stock físico y reservas; crear movimientos `VENTA-{saleId}`, usos de beneficios y operaciones de serie.
8. Asociar SaleId a PaymentOrder, marcarla pagada y confirmar la transacción.
9. Después del commit, publicar la actualización al POS.

La materialización debe ser idempotente: una notificación repetida, dos workers simultáneos o una reentrega de IPN no pueden crear dos ventas, dos movimientos ni descontar stock dos veces.

Si el proveedor notifica un pago no aprobado, no se crea la venta. Los cambios de estado deben ser monotónicos y protegidos frente a eventos tardíos.

## 7. Cancelaciones y devoluciones

`SaleService.CancelSaleAsync` revierte el stock y registra una cancelación de venta. Para una venta pagada por Izipay, no se puede tratar la anulación interna como si el dinero ya hubiera sido devuelto.

Antes de habilitar cancelación automática de esas ventas, debe existir un flujo que:
- Verifique si el proveedor permite void/refund para la operación y en qué ventana.
- Solicite la devolución mediante el producto habilitado, si corresponde.
- Espere y registre la confirmación real de la devolución.
- Separe el estado comercial de la venta del estado financiero de la devolución.
- Evite revertir stock dos veces o declarar reembolsado un pago que sigue liquidado.

Mientras no esté implementado el proceso financiero, el endpoint de cancelación deberá bloquear o derivar a un estado de revisión las ventas con pago Izipay, sin marcar una devolución inexistente. La regla definitiva se ajustará al contrato de Izipay.

## 8. Contingencia Yape

El campo actual `CompanySettings.QrBilletera` y los contratos relacionados se conservarán durante la transición. No se elimina ni se renombra en una migración inicial hasta disponer del nuevo camino y de una estrategia de migración.

Si se mantiene Yape como contingencia:
- Se migrará después a una configuración explícita separada, por ejemplo `ManualFallbackQr`.
- No aparecerá como opción cotidiana al lado del QR automático.
- Su activación requerirá usuario autorizado y razón de contingencia.
- La operación tendrá estado `PendingManualVerification`.
- Se registrará quién comprobó el abono, cuándo y por qué importe.
- La venta no se confirmará por captura, sonido de notificación o pantalla del pagador; solo tras verificar el abono en el canal receptor.
- El sistema impedirá pasar a contingencia mientras Izipay tenga un resultado desconocido.

## 9. Tiempo real y recuperación

En la API actual no se identificó registro de `AddSignalR` ni mapeo de un Hub en `Program.cs`. La implementación necesitará incorporar SignalR con grupos aislados por empresa y por usuario/operación, autorizados a partir de claims del servidor.

SignalR solo comunica el cambio; la fuente de verdad será un endpoint de estado autenticado y sin caché. Si el navegador cierra, pierde conexión o se reconecta, debe poder recuperar el estado y continuar sin generar otra orden de pago.

El POS no declarará pago por una respuesta del SDK o redirección web. La fuente final será el estado persistido por el backend después de validar Izipay.

## 10. Pruebas necesarias

### Reservas e inventario
- Dos intentos simultáneos con stock insuficiente combinado: solo uno puede reservar.
- Reservas concurrentes de series: una unidad no puede pertenecer a dos PaymentOrder.
- Las salidas manuales, ventas tradicionales y asignaciones respetan reservas activas.
- La edición de stock no puede reducirlo por debajo de lo comprometido.
- La baja de una serie reservada debe rechazarse.
- La expiración/liberación repetida no incrementa stock ni altera el stock físico.

### Pagos e idempotencia
- Notificación válida confirma exactamente una venta.
- Notificación duplicada no duplica operaciones.
- Firma inválida, comercio distinto, importe distinto, moneda distinta o referencia desconocida no confirman.
- Timeout al crear el cobro deja el intento reconciliable y no permite abrir otro QR a ciegas.
- Webhook tardío y pago tras expiración se manejan en revisión/devolución según disponibilidad de stock y reglas del proveedor.
- Pago fallido no produce Sale ni Movement.
- La reconexión del navegador recupera estado por API.

### Regresión
- Efectivo, tarjeta, transferencia y ventas a cuotas conservan su comportamiento actual.
- Las ventas históricas permanecen consultables.
- El historial de compras de clientes no cuenta PaymentOrder pendientes como compras.
- La vista Salidas muestra una venta solo después de crear su Sale/Movement confirmados.
- La anulación de ventas Izipay no informa devolución sin confirmación financiera.
- Aislamiento estricto de empresas para afiliaciones, intentos, notificaciones y reservas.

## 11. Condiciones pendientes del proveedor

El diseño de dominio y reservas es independiente del contrato de Izipay. El adaptador final y las reglas de transición que dependan del proveedor requieren confirmación de:
- Producto QR exacto para POS.
- Modelo SaaS multiempresa y credenciales individuales.
- Referencia/idempotencia soportada al crear una operación.
- Semántica de expiración y tratamiento de pagos tardíos.
- IPN: identidad de evento, firma, reintentos y orden de entrega.
- API de consulta de estado.
- Anulación/devolución y sus estados.
- Límites de importe, moneda y tiempos de pago.

No se implementarán endpoints, campos de firma, plazos de expiración ni garantías de reintentos por suposición.

## 12. Resultado de esta fase

La implementación debe comenzar con un núcleo independiente del proveedor: PaymentOrder, PaymentAttempt, CompanyPaymentAccount, reservas de stock/series, máquina de estados, validación multiempresa, idempotencia y pruebas.

Después se agregará el adaptador Izipay cuando el proveedor entregue la documentación específica. La migración del POS y la retirada visible del QR estático se harán cuando el flujo nuevo esté integrado y probado en Sandbox, no antes.
