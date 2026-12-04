# Gestión segura de credenciales Izipay por empresa

**Alcance:** almacenamiento cifrado y administración de afiliaciones.  
**Estado:** las credenciales se guardan como pendientes de verificación; este módulo no acredita conectividad ni habilita cobros.

## Configuración de cifrado

El backend usa AES-256-GCM. La clave maestra es independiente de JWT y nunca se guarda en PostgreSQL ni se devuelve a Angular.

Variables de configuración:
- `PaymentCredentials__CurrentKeyId`: identificador de la clave utilizada para nuevos cifrados.
- `PaymentCredentials__Keys__<KeyId>`: clave Base64 de exactamente 32 bytes.

Generación de clave con PowerShell:
```powershell
$bytes = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
[Convert]::ToBase64String($bytes)
```

Configura el valor solo como secreto del entorno donde corre la API. No lo agregues a `appsettings.json`, archivos versionados, Angular, logs ni respuestas HTTP. Copia de seguridad del keyring y acceso restringido son necesarios: perder todas las claves impide descifrar afiliaciones previamente guardadas.

### Rotación

Cada ciphertext guarda la versión y el identificador de clave. Para rotar:
1. Agrega una nueva entrada en `PaymentCredentials:Keys`.
2. Cambia `PaymentCredentials:CurrentKeyId` al nuevo identificador.
3. Conserva las claves antiguas hasta que sus registros se hayan vuelto a cifrar y validado.
4. La API puede descifrar con las claves históricas presentes en el keyring y cifra siempre con la actual.

El cifrado usa datos autenticados asociados con empresa, proveedor, ambiente y código de comercio. Mover el ciphertext a otra empresa o cambiar esos metadatos invalida su autenticación.

## API de afiliaciones

Las rutas requieren el permiso existente `MANAGE_MASTER_CATALOG`. El ámbito de empresa viene del JWT, no del body.

- `GET /api/CompanyPaymentAccounts/izipay`: devuelve ambiente, código de comercio, estado, fechas y un indicador de credenciales configuradas. Nunca devuelve credenciales ni ciphertext.
- `PUT /api/CompanyPaymentAccounts/izipay`: recibe ambiente (`Sandbox` o `Production`), código de comercio y un objeto JSON de credenciales opaco de hasta 16 KB; lo cifra y almacena.
- `DELETE /api/CompanyPaymentAccounts/izipay/{environment}`: desconecta el ambiente sin exponer ni borrar el secreto.

Los nombres y campos del objeto JSON se mantienen opacos hasta recibir la especificación de afiliación correspondiente a la cuenta Izipay concreta.

## Estado y límites

Guardar o reemplazar credenciales deja la afiliación en `PendingSetup`. No existe endpoint para que Angular marque la cuenta como activa. La futura integración deberá probar las credenciales contra el ambiente correspondiente antes de activar la afiliación. Además, no se permite reemplazar credenciales ni desconectar una afiliación mientras tenga intentos no terminales (`Created`, `Pending` o `ReviewRequired`), ni mientras exista un intento `Approved` cuya orden todavía no tenga una venta materializada (`SaleId` y `PaidAtUtc`). Los intentos locales que aún no se enviaron deben cancelarse junto con su orden antes de modificar la afiliación; los enviados o ambiguos deben reconciliarse primero. Una vez materializada la venta de un intento aprobado, la afiliación puede rotarse o desconectarse.

Este trabajo no define firma IPN, endpoints Izipay, TTL de QR, campos de tokenización ni formato de respuesta del proveedor.
