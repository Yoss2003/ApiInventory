# Auditoría del contrato público Izipay Web Core para OmniStock

**Fecha:** 2026-12-04  
**Estado:** documentación pública auditada; contrato exacto Generate Token aún requiere documento específico de comercio.

## Conclusiones verificadas

- SDK Web Core es JavaScript y compatible con Angular/TypeScript.
- El script checkout usa Sandbox `https://sandbox-checkout.izipay.pe/payments/v1/js/index.js` o Producción `https://checkout.izipay.pe/payments/v1/js/index.js`.
- El SDK se instancia con config y se muestra mediante `LoadForm`; los parámetros requeridos que se publican son `authorization` (session token) y `keyRSA`; `callbackResponse` es opcional.
- El token de sesión debe solicitarse desde el backend, nunca desde Angular.
- El panel de comercio lista código de comercio, API key del nuevo botón de pagos (Generate Token), clave Hash (firma) y clave pública RSA para APIs.
- La REST API pública especifica que sus documentos difieren según la cuenta/versión; la documentación personalizada se consulta con acceso autenticado.
- SDK Web incluye QR entre métodos disponibles, pero eso no confirma por sí mismo QR-only ni el contrato del producto QR para la afiliación OmniStock.

## Flujo oficial (nivel público)

1. API backend genera el token de sesión mediante Generate Token con credenciales del comercio.
2. API devuelve token y datos públicos requeridos al frontend.
3. Angular carga SDK Web Core del ambiente correcto, instancia Izipay con la config de transacción y llama `LoadForm({ authorization, keyRSA, callbackResponse })`.
4. El checkout muestra el formulario y el callback devuelve respuesta al browser.
5. El callback browser NO es autoridad para completar venta; OmniStock debe verificar pago con canal oficial (IPN/consulta) y materializar venta idempotentemente.

No inferir el payload de Generate Token desde ejemplos de Android, plugins u otros productos.

## Entornos publicados

- API Sandbox: `https://sandbox-api-pw.izipay.pe`
- API Producción: `https://api-pw.izipay.pe`
- Script Sandbox: `https://sandbox-checkout.izipay.pe/payments/v1/js/index.js`
- Script Producción: `https://checkout.izipay.pe/payments/v1/js/index.js`

## Manejo de credenciales

| Credencial | Uso documentado | Tratamiento OmniStock |
|---|---|---|
| Merchant code | Identifica comercio | MerchantCode de la afiliación |
| API key del nuevo botón | Generate Token | ProtectedCredentials cifrado, solo backend |
| Hash key | Cálculo de firma | Cifrada; no usar hasta confirmar canonical bytes/algoritmo |
| Clave pública Izipay RSA | API/cifrado de datos sensibles según portal | Cifrada si el contrato la requiere; no asumir que es igual a LoadForm keyRSA |

La API ya tiene CompanyPaymentAccount, AES-256-GCM keyring, PaymentOrder/PaymentAttempt, despacho persistente Pending, settlement idempotente y expiración segura. El adapter debe apoyarse en esto y no duplicar estados ni filtrar secretos.

## Decisión técnica

**No implementar aún la petición HTTP Generate Token con un esquema adivinado.** La REST API accesible sin sesión no expone en forma verificable todos los headers, path, request/response fields y errores específicos de la cuenta. Un PR de código basado en suposiciones sería inseguro y podría requerir reemplazo.

Cuando tengamos contrato exacto de Generate Token, el siguiente PR debe incluir:
- Cliente HTTP tipado y configuración por ambiente.
- DTOs conformes al OpenAPI de la cuenta.
- Desencriptación exclusivamente backend.
- Secret/token redaction en logs.
- Timeouts y error handling que no reinicien intentos ambiguos.
- Endpoint autorizado para entregar únicamente session token y campos públicos al POS.
- Tests de serialización, respuesta, errores y HTTP simulado.
- Producción bloqueada hasta validación Sandbox.

## Pendientes de afiliación/documentación personalizada

1. HTTP method/path/headers/request/response del Generate Token, expiry y errores.
2. Correlación entre API key, Hash key, merchant code y environment.
3. Valor exacto que el comercio debe entregar como `keyRSA` de LoadForm.
4. Configuración de transacción y QR-only.
5. Firma/IPN/consulta como fuente autoritativa de pago.
6. Autorización contractual para modelo SaaS multiempresa.

## Fuentes oficiales

- https://developers.izipay.pe/getting-started/
- https://developers.izipay.pe/web-core/quickstart/
- https://developers.izipay.pe/web-core/
- https://developers.izipay.pe/api/
- https://developers.izipay.pe/credentials/
- https://developers.izipay.pe/web-core/diagram/
- https://developers.izipay.pe/web-core/modalidades/parameters/

Este documento no certifica contrato de la cuenta ni habilita cobros. No inventar rutas, parámetros, firma, vencimiento ni reglas QR; probar Sandbox de punta a punta antes de Producción.
