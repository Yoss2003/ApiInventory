# Revisión del contrato público Izipay Web Core

**Fecha de revisión:** 2026-12-04  
**Estado:** documentación pública revisada; contrato REST de la afiliación todavía pendiente.  
**Objetivo:** separar los datos confirmados públicamente de los detalles que deben confirmarse en la documentación personalizada de cada comercio.

## 1. Fuentes oficiales revisadas

- API REST: https://developers.izipay.pe/api/
- Inicio rápido Web Core: https://developers.izipay.pe/web-core/quickstart/
- Caso de uso de pago y respuestas (incluye ejemplo QR): https://developers.izipay.pe/web-core/use-cases/pay/
- Servicio de notificaciones/IPN: https://developers.izipay.pe/web-core/notifications/
- Producto Pago con QR: https://developers.izipay.pe/products/pay-with-qr/
- Credenciales del comercio: https://developers.izipay.pe/credentials/
- Integración Android recomendada (referencia complementaria para el modelo ConfigRequest): https://developers.izipay.pe/android-core/integration-with-android/recommended-integration/

## 2. Datos confirmados en documentación pública

### 2.1 Web Core y ambientes

La guía Web Core publica estos scripts del SDK:

- Sandbox: `https://sandbox-checkout.izipay.pe/payments/v1/js/index.js`
- Producción: `https://checkout.izipay.pe/payments/v1/js/index.js`

La inicialización de ejemplo utiliza `Izipay({ config })` y `LoadForm`. El ejemplo de configuración de pago contiene:

- `transactionId`
- `action: 'pay'`
- `merchantCode`
- `order.orderNumber`
- `order.currency`
- `order.amount`
- `order.processType`
- `order.merchantBuyerId`
- `order.dateTimeTransaction`

El método `LoadForm` requiere `authorization` y `keyRSA`; `callbackResponse` es opcional. La documentación indica que el token de sesión debe generarse desde el backend. La llave RSA pública se obtiene desde el panel del comercio.

### 2.2 QR

La documentación de producto confirma que Izipay soporta pagos QR y describe un QR único asociado al monto de la transacción.

El caso de uso Web Core `pay` incluye un ejemplo de respuesta cuyo `response.payMethod` es `QR`. Ese ejemplo contiene, dentro de `response.order`, valores como `orderNumber`, `currency`, `amount`, `stateMessage`, `dateTransaction`, `timeTransaction`, `uniqueId` y `referenceNumber`.

**Límite:** el ejemplo confirma una respuesta QR, pero no basta para definir cómo forzar exclusivamente QR en la solicitud Web Core, cómo se presenta el QR, cuánto dura ni cómo se consulta su estado. No se debe inferir esos detalles a partir del ejemplo de respuesta.

### 2.3 Notificaciones/IPN

La guía pública de notificaciones define:

- Método HTTP: `POST`
- Protocolo: REST
- Formato: JSON
- URL destino: la indicada mediante `urlIPN` en la configuración de entrada.
- Header requerido: `transactionId`
- Campos requeridos en el cuerpo: `code`, `message`, `messageUser`, `messageUserEng`, `response`, `payloadHttp`, `signature` y `transactionId`.

La documentación describe `payloadHttp` como el mensaje original utilizado para generar la firma y `signature` como el hash del payload expresado en Base64.

**Límite de seguridad:** esta página pública no especifica el algoritmo exacto, los bytes canónicos, codificación, secreto/clave a utilizar ni procedimiento de comparación de firma. Por eso no se implementará una verificación criptográfica inferida. Recibir `code = 00`, un `stateMessage` de autorización o un callback de JavaScript no será suficiente para marcar una orden como pagada.

### 2.4 API REST y credenciales

La página pública de REST API indica las siguientes bases:

- Sandbox/desarrollo: `https://sandbox-api-pw.izipay.pe`
- Producción: `https://api-pw.izipay.pe`

La misma página advierte que la API puede variar por cuenta y que para consultar la documentación personalizada de la versión asignada al comercio se debe iniciar sesión.

La documentación pública de credenciales identifica, entre otros, el código de comercio, la clave API del nuevo botón de pagos, la clave Hash y la llave pública Izipay (RSA) para la conexión/API.

## 3. Información que falta para implementar el adaptador real

Se requiere obtener del panel o del equipo técnico/comercial de Izipay la especificación correspondiente al producto habilitado para cada comercio:

1. **Generate Token:** método HTTP, ruta completa, headers, esquema de autenticación, body exacto, respuesta, campo del token, expiración y reglas de uso/reutilización.
2. **Credenciales:** correspondencia exacta entre las credenciales del panel y los campos requeridos por Generate Token; confirmar qué secreto sirve para autenticar la solicitud y cuál interviene en la firma IPN.
3. **QR Web Core:** configuración exacta para habilitar exclusivamente QR, formato de salida/renderizado, datos del QR, expiración/TTL, estados y comportamiento cuando vence.
4. **IPN:** algoritmo y versión de firma, entrada exacta utilizada para calcularla, codificación, clave correspondiente, canonicalización, headers relevantes, respuesta HTTP esperada, política de reintentos y protección contra replay.
5. **Consulta y conciliación:** endpoint de consulta de una transacción, parámetros, respuesta y estados definitivos; debe existir un camino de reconciliación para timeout o notificaciones tardías.
6. **Cancelación/reverso/devolución:** operaciones disponibles y sus reglas para pagos QR.
7. **Multiempresa/SaaS:** confirmación comercial y técnica de que cada comercio afiliado puede usar su propia cuenta desde una plataforma SaaS multi-tenant, con credenciales, notificaciones y liquidación separadas.

## 4. Diseño de integración para OmniStock

La arquitectura ya implementada conserva:

- `PaymentOrder` como snapshot de venta y reserva de inventario.
- `PaymentAttempt` como intento local, idempotente y vinculado a una cuenta Izipay y ambiente concretos.
- Credenciales cifradas AES-256-GCM y ligadas por AAD a empresa, proveedor, ambiente y comercio.
- `Created` como intento local no enviado. Antes de cualquier llamada de red, el adaptador debe persistir `Pending`; un timeout no debe habilitar otro cobro.
- `Pending` o `ReviewRequired` bloquean nuevo intento y liberación de reserva.
- La venta se materializará únicamente después de confirmar de forma autenticada y reconciliada el pago, dentro de la transacción que consume las reservas.

Flujo objetivo una vez recibida la especificación:

1. Angular solicita a OmniStock preparar el intento para Sandbox o Production.
2. La API recupera y descifra la afiliación de esa empresa y genera el token de sesión conforme al contrato exacto de Izipay.
3. La API devuelve a Angular únicamente el token de sesión, la llave pública RSA que corresponda y la configuración pública necesaria del checkout; nunca la API key ni la clave Hash.
4. Angular carga el SDK del ambiente correspondiente y presenta el método QR autorizado por la cuenta.
5. El callback del navegador solo actualiza la experiencia visual; no confirma por sí solo la venta.
6. Izipay notifica a la URL IPN. La API valida la firma con el algoritmo confirmado, verifica merchant, ambiente, transactionId, orderNumber, importe, moneda e idempotencia, y persiste el resultado.
7. La API reconcilia notificaciones duplicadas/tardías y materializa la venta y consume la reserva una sola vez.

## 5. Decisión de implementación

La documentación pública ya permite preparar la integración Web Core y reconocer la estructura general de respuesta e IPN. **No permite implementar de forma segura Generate Token ni la validación de firma IPN para una afiliación concreta.**

Por tanto, no se agregan URLs de token, headers de autenticación, JSON de credenciales, algoritmo de firma, TTL QR ni endpoints de consulta inventados. La implementación del adaptador real empieza cuando se reciba la documentación personalizada o una confirmación técnica escrita de Izipay para esas operaciones.
