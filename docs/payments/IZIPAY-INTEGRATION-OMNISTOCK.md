# Integración de pagos Izipay en OmniStock

**Fecha:** 2026-12-03  
**Estado:** decisión de arquitectura inicial; pendiente de confirmación técnica y comercial de Izipay.  
**Alcance:** API .NET y aplicación Angular WebInventory.

## 1. Objetivo

Sustituir el QR estático de billetera como flujo habitual del POS por cobros QR dinámicos iniciados a través de Izipay. Cada empresa de OmniStock debe tener su propia afiliación/cuenta comercial de Izipay y recibir directamente los fondos de sus operaciones.

OmniStock será el integrador tecnológico del comercio: no recibirá, custodiará ni distribuirá el dinero de las empresas. La API gestionará credenciales y transacciones; Angular nunca recibirá secretos del proveedor.

Izipay es el primer proveedor candidato. La integración no debe asumir capacidades que todavía no estén confirmadas para la modalidad de cuenta y producto que Izipay habilite a OmniStock.

## 2. Decisiones de producto

1. Izipay será el proveedor de QR automático de la primera versión.
2. Cada empresa conectará una afiliación comercial independiente, con credenciales y liquidaciones propias.
3. El QR de Izipay deberá ser dinámico, asociado a un importe y una referencia única de venta.
4. La venta solo se confirmará cuando el backend valide el resultado final de Izipay. La redirección del navegador o una respuesta visual del SDK no serán prueba suficiente.
5. El QR estático de Yape dejará de mostrarse en el flujo ordinario. Se conservará temporalmente el dato histórico durante la migración y, si se habilita, quedará como contingencia manual explícita.
6. Los pagos manuales de contingencia nunca se marcarán automáticamente como pagados. Requerirán verificación del abono por un usuario autorizado y trazabilidad de quién realizó la confirmación.
7. La arquitectura dejará espacio para un segundo proveedor automático, pero no se incorporará hasta que exista una necesidad comercial y una comparación de costos/beneficios.

## 3. Auditoría del estado actual

### 3.1 API (.NET)

- `Models/CompanySettings.cs` contiene `QrBilletera`; el dato pertenece a la configuración de empresa.
- `Controllers/CompanySettingsController.cs` expone `GET /CompanySettings/wallet-qr` y `GET/PUT /CompanySettings`.
- `Models/DTO/CompanySettingsDtos.cs` incluye `QrBilletera` en los contratos de lectura y escritura.
- `Models/Profile.cs` conserva también un campo histórico `QrBilletera`; no debe confundirse con la configuración empresarial vigente.
- `Models/Sale.cs` y `Services/SalePaymentResolver.cs` representan Yape, Plin y Bim como billeteras seleccionadas.
- `Services/SaleService.cs`, en `QuickSaleAsync`, crea inmediatamente la venta, descuenta el stock, crea el movimiento y registra la clave de idempotencia (`SaleOperation`) dentro de una transacción.
- `DependencyInjection/ServiceCollectionExtensions.cs` centraliza el registro de servicios de aplicación.
- `Program.cs` aplica migraciones EF Core al iniciar la API.

No existe actualmente un ciclo de vida de cobro externo (pendiente/aprobado/expirado), un registro de intentos de pago Izipay, una configuración de afiliación por empresa ni un endpoint IPN propio de este flujo.

### 3.2 Web (Angular)

- `CompanySettingsService` expone `getWalletQr()` y la configuración empresarial incluye `qrBilletera`.
- La vista de preferencias permite pegar contenido para generar una vista previa QR local.
- `QuickSaleFormComponent` consulta el QR de la empresa, genera la imagen localmente y advierte que la transferencia debe verificarse manualmente.
- Al confirmar, el POS llama a `SalesService.quickSale()`; la API devuelve la venta ya registrada y el frontend muestra que el stock fue actualizado.
- En el código revisado no se encontró una conexión SignalR configurada en la API.

### 3.3 Consecuencia

No es seguro sustituir la imagen actual por un QR de Izipay manteniendo el mismo `quickSale`: ese endpoint finaliza la venta y mueve inventario antes de tener una confirmación externa. La migración debe separar el inicio del cobro de la finalización de la venta.

## 4. Arquitectura objetivo

### 4.1 Componentes de backend

- **Payment provider contract:** contrato interno para iniciar un cobro QR, interpretar el resultado del proveedor, consultar estado y, si el producto lo permite, solicitar anulación/devolución.
- **Izipay adapter:** primera implementación del contrato. Toda particularidad de Izipay queda aislada en este adaptador.
- **Company payment account:** afiliación por empresa y proveedor, con código de comercio, ambiente, estado de conexión y secretos cifrados.
- **Payment attempt:** cada intento de cobro ligado a empresa, venta/checkout, importe, moneda, referencia de OmniStock, identificadores Izipay, estado, vencimiento y fechas de transición.
- **IPN endpoint:** receptor público de notificaciones Izipay; no utilizará autenticación JWT de usuario, pero validará la firma/autenticidad con el secreto de la afiliación identificada.
- **Payment status endpoint:** lectura autorizada del estado de un intento por la empresa autenticada.
- **Realtime notification:** SignalR para avisar al POS del cambio de estado. Al reconectar, Angular consultará el estado por API; SignalR será el aviso rápido, no la fuente de verdad.

### 4.2 Estados mínimos del cobro

- `Created`: solicitud persistida en OmniStock.
- `Pending`: Izipay aceptó iniciar el flujo y el cliente puede pagar.
- `Paid`: pago final confirmado por Izipay y validado por la API.
- `Failed`: intento rechazado o fallido.
- `Expired`: el intento venció sin pago confirmado.
- `Cancelled`: cancelación confirmada por el proveedor o por una regla segura.
- `ReviewRequired`: inconsistencia (importe, beneficiario, referencia, firma o resultado ambiguo) que requiere resolución; nunca confirma la venta.

Las transiciones serán controladas por el backend y protegidas contra concurrencia. Un estado final no podrá retroceder por una notificación tardía.

### 4.3 Ciclo de venta e inventario

El flujo actual de venta rápida finaliza la venta y reduce stock dentro de una sola llamada. Para el pago externo:

1. La API recalcula y valida el precio, beneficios, comprador, permisos, existencias y unidades serializadas; el cliente no determina el importe final.
2. Se crea un checkout/intento de pago con una referencia interna única.
3. La operación debe proteger el inventario mientras el pago está pendiente. Antes de implementar se debe elegir y probar una estrategia transaccional de reserva para artículos normales y serializados. No se debe permitir sobreventa ni duplicar una unidad serializada.
4. Solo al recibir y validar un resultado aprobado se confirma la venta, se registra el movimiento correspondiente y se deja constancia de la transacción.
5. En fallo, vencimiento o cancelación confirmada se libera la reserva de inventario de forma idempotente.
6. Si el resultado es ambiguo (timeout de creación, conexión caída o IPN pendiente), no se crea un segundo cobro ni se presenta la contingencia manual hasta consultar el estado del intento original.

Antes de agregar ventas pendientes al modelo actual se deben auditar todos los listados, reportes y consultas de ventas para garantizar que un registro pendiente no se contabilice como venta cobrada ni se muestre como finalizado. Los registros históricos deben conservar su interpretación de ventas ya registradas.

### 4.4 Seguridad y aislamiento multiempresa

- La empresa se obtiene exclusivamente del ámbito autenticado en las rutas de usuario; nunca de un `companyId` libre enviado por Angular.
- Las credenciales Izipay solo se leen y utilizan en el backend.
- Los secretos deben almacenarse cifrados mediante un mecanismo con clave de protección persistente entre reinicios y despliegues. No basta con cifrar usando una clave efímera ni guardar secretos en texto plano.
- La asociación entre una afiliación y una empresa debe ser única y explícita.
- El IPN se correlacionará con una afiliación y un intento previamente existentes.
- La API verificará la firma conforme al producto y versión habilitados por Izipay; además contrastará código de comercio, referencia/orden, importe, moneda, estado final y correlación del intento.
- No se confiará en la respuesta de Angular, en una captura del cliente ni en una URL de retorno para marcar pagado.
- Se impondrán índices únicos/idempotencia para evitar procesar dos veces la misma notificación o transacción.
- El IPN registrará metadatos útiles para auditoría sin persistir innecesariamente datos personales o payloads sensibles.
- La notificación en tiempo real solo se enviará al grupo correspondiente a la empresa y al intento.

## 5. Modelo de datos a evaluar

Las entidades y nombres finales se definirán tras revisar todas las consultas de venta e inventario. Como mínimo se requiere representar:

### Afiliación de proveedor por empresa

- Empresa.
- Proveedor (inicialmente Izipay).
- Código de comercio.
- Ambiente (sandbox/producción).
- Credenciales/secretos protegidos.
- Estado de conexión y fechas de última validación.
- Identificador externo no secreto para soporte.

Índice único por empresa y proveedor, salvo que Izipay confirme que una empresa necesita varias afiliaciones o terminales.

### Intento de pago

- Empresa y usuario que inició el cobro.
- Venta/checkout asociado.
- Clave idempotente de OmniStock.
- Proveedor y cuenta comercial utilizada.
- Importe y moneda calculados por la API.
- Referencia de orden e identificador de transacción externo.
- Estado, vencimiento, fechas de creación y confirmación.
- Resumen mínimo de respuesta para soporte/auditoría.

### Estado del pago de venta

Se debe poder distinguir una venta histórica/ordinaria ya registrada de una venta cuyo cobro externo sigue pendiente. El cambio de esquema deberá tener un valor predeterminado que mantenga como confirmadas las ventas antiguas.

## 6. Integración Angular

- Retirar el selector Yape/Plin/Bim del flujo QR automático; el método visible será un método uniforme como **QR interoperable (Izipay)**.
- El POS solicitará iniciar el cobro a la API y mostrará el componente/checkout/QR devuelto por el flujo oficialmente soportado por Izipay.
- Mostrar estados pendiente, confirmado, rechazado, vencido y error de conexión.
- No cerrar el modal ni mostrar venta completada hasta que el backend confirme el pago.
- Al recibir un evento SignalR, actualizar el estado; tras reconexión, consultar el endpoint de estado.
- El QR Yape estático no aparecerá en la experiencia normal. La contingencia tendrá una acción explícita, permiso y advertencia de validación manual.

## 7. Contingencia manual Yape

El valor histórico `QrBilletera` no debe eliminarse de inmediato. La migración debe conservarlo y, si se mantiene la contingencia, trasladarlo a una configuración separada con semántica explícita, por ejemplo `ManualFallbackQr`.

Reglas:
- Solo visible cuando un usuario autorizado habilite el modo de contingencia.
- Nunca se presenta como QR Izipay ni como interoperable.
- La venta queda pendiente de verificación manual.
- Solo un usuario autorizado puede registrar el abono recibido, con usuario, fecha, importe y evidencia/observación según política.
- No permitir activar contingencia mientras el intento Izipay anterior siga en estado ambiguo; primero consultar su resultado para evitar doble cobro.
- La contingencia no se usará como fallback silencioso ante cualquier error de red.

## 8. Confirmaciones necesarias de Izipay antes de codificar el adaptador

La documentación pública describe un QR interoperable, SDK Web con selección de métodos (incluido QR), modos de checkout y notificaciones IPN. Sin embargo, la API documenta variaciones por cuenta/versión y la documentación pública no resuelve todos los detalles del modelo SaaS multiempresa. Solicitar confirmación escrita de:

1. Que OmniStock puede integrarse como plataforma SaaS usando una afiliación Izipay separada para cada empresa cliente, y si se requiere un convenio de partner/facilitador o aprobación adicional.
2. Que cada empresa puede usar sus propias credenciales/código de comercio y recibir liquidaciones directamente a su cuenta bancaria.
3. Qué producto habilita QR dinámico interoperable para POS físico, con importe fijo y referencia única por venta.
4. Si se puede mostrar exclusivamente QR (sin exponer tarjetas u otros métodos) en el checkout del POS y si el SDK entrega el contenido/imagen QR o exige abrir un formulario/ventana Izipay.
5. Billeteras participantes compatibles, límites mínimos/máximos por operación y restricciones del producto.
6. Qué API/SDK y versión son aplicables, y qué campos se necesitan para crear la operación y correlacionarla con la venta de OmniStock.
7. Formato exacto del IPN, firma y algoritmo de validación para esa versión, reintentos, timeout y confirmación de recepción.
8. Endpoint de consulta de estado, comportamiento ante timeouts, duplicados, pagos tardíos y operaciones pendientes.
9. Posibilidad y procedimiento para expirar/cancelar/void/refund operaciones.
10. Sandbox por afiliación y procedimiento para certificar el flujo antes de producción.
11. Comisión porcentual, cargo fijo, IGV, mínimos, mensualidad, condiciones por volumen, tarifas QR y plazos de liquidación.
12. Requisitos documentarios/comerciales y responsabilidades regulatorias aplicables a Izipay y a OmniStock para este modelo.

**No se deben inventar endpoints, parámetros ni firmas de Izipay.** El adaptador se implementará contra la documentación específica del producto y versión que el proveedor entregue para la afiliación.

## 9. Fases de ejecución

### Fase 0 — Validación comercial y técnica
Enviar la consulta a Izipay y obtener respuesta/documentación para el modelo SaaS multiempresa. Comparar la oferta final y requisitos antes de contratar.

### Fase 1 — Auditoría de impacto y modelo de dominio
Completar la revisión de todas las consultas de ventas/inventario, cerrar la estrategia de reserva de stock y seriales, definir entidades/migraciones, idempotencia, seguridad de secretos y permisos.

### Fase 2 — Backend de pagos
Configurar cuentas Izipay por empresa, cliente/adaptador, creación de intentos, consulta de estado, webhook/IPN verificado, vencimiento y recuperación idempotente.

### Fase 3 — POS y tiempo real
Configurar la afiliación empresarial, iniciar cobros, mostrar QR/checkout, escuchar SignalR y consultar el estado al reconectar.

### Fase 4 — Contingencia manual
Migrar el QR antiguo a un espacio opcional y separado, con confirmación manual auditada y controles contra doble cobro.

### Fase 5 — Validación y producción
Pruebas de aislamiento entre empresas, importe alterado, firma incorrecta, callback duplicado, webhook tardío, timeout, expiración, devolución, caída de SignalR, recuperación de estado, stock concurrente, seriales y liquidación.

## 10. Criterios de aceptación

- Una empresa no puede usar, consultar ni modificar credenciales o transacciones de otra.
- Cada cobro se genera con la cuenta Izipay correspondiente a la empresa de la venta.
- El importe y la referencia vienen del backend.
- Ninguna venta QR se marca como pagada sin confirmación autenticada del proveedor.
- Las notificaciones duplicadas no duplican ventas, movimientos ni descuentos de stock.
- Un timeout no causa la creación de un segundo cobro sin resolver el primero.
- El POS se actualiza sin recargar y recupera el estado después de reconectarse.
- Una contingencia Yape nunca se presenta como pago automático.
- Las ventas históricas mantienen su interpretación y los flujos actuales de efectivo/tarjeta/cuotas no se rompen.
- Los tests unitarios, integración y CI de ambos repositorios pasan antes de fusionar los cambios productivos.

## 11. Referencias públicas de Izipay

- Empezando y afiliación: https://developers.izipay.pe/getting-started/
- Introducción al SDK Web y métodos disponibles: https://developers.izipay.pe/web-core/
- Pago con QR: https://developers.izipay.pe/products/pay-with-qr/
- Caso de uso de pago y respuesta QR: https://developers.izipay.pe/web-core/use-cases/pay/
- Notificaciones/IPN: https://developers.izipay.pe/web-core/notifications/
- API REST y documentación personalizada por cuenta: https://developers.izipay.pe/api/

**Nota:** esta especificación documenta la dirección y los controles requeridos; no constituye confirmación contractual de Izipay ni certificación regulatoria. La implementación depende de validar el producto, la modalidad SaaS y los documentos específicos de la cuenta.
