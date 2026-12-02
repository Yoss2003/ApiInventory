# Correo saliente global de OmniStock

## Responsabilidad y seguridad

El correo saliente es un servicio de plataforma, no una preferencia empresarial. Host, puerto, remitente, usuario, contraseña y TLS se leen exclusivamente desde la configuración segura del backend. No se aceptan credenciales SMTP desde Angular y no se guardan en PostgreSQL.

Todos los flujos de correo deben usar `IEmailSender`. `SystemNetSmtpTransport` contiene únicamente la comunicación SMTP; `SmtpEmailSender` valida la configuración global y los mensajes.

## Variables de entorno

Claves preferidas:

| Clave de configuración | Uso |
| --- | --- |
| `Email__SmtpHost` | Servidor SMTP |
| `Email__SmtpPort` | Puerto (por defecto 587) |
| `Email__SenderEmail` | Dirección del remitente visible |
| `Email__SenderName` | Nombre visible (por defecto OmniStock) |
| `Email__SmtpUser` | Usuario de autenticación SMTP |
| `Email__SmtpPassword` | Contraseña o clave de aplicación SMTP |
| `Email__EnableSsl` | Activar TLS/SSL (por defecto true) |

Para no romper el despliegue actual, durante esta transición se aceptan como fallback las claves `PasswordRecovery__SmtpHost`, `PasswordRecovery__SmtpPort`, `PasswordRecovery__SenderEmail`, `PasswordRecovery__SmtpUser` y `PasswordRecovery__SmtpPassword`. `PasswordRecovery__EnableSsl` también se acepta como fallback. Una clave `Email__*` no vacía tiene prioridad sobre la correspondiente `PasswordRecovery__*`.

El transporte integrado usa STARTTLS con `System.Net.Mail.SmtpClient`; configura el puerto STARTTLS del proveedor (habitualmente 587), no un endpoint que requiera TLS implícito. El puerto se valida y, si se omite, se usa 587.

Las variables `PasswordRecovery__DeveloperEmail` y `PasswordRecovery__FrontendBaseUrl` siguen siendo necesarias para las notificaciones y enlaces del proceso de recuperación. No contienen credenciales SMTP.

No guardar valores reales en `appsettings.json`, archivos versionados ni Angular. Configurar secretos mediante variables de entorno o el almacén de secretos del hosting. Las claves antiguas pueden mantenerse sin cambios hasta completar la prueba real y el cambio del despliegue.

## Comprobar configuración y enviar una prueba real

Ambos endpoints requieren autenticación de desarrollador (rol 1):

1. `GET /api/Email/status` devuelve `{ "configured": true|false }`. Comprueba que las claves requeridas tienen formato completo; no abre conexión ni autentica contra el servidor.
2. `POST /api/Email/test` recibe únicamente `{ "email": "destino@dominio.com" }` y envía un mensaje de prueba utilizando la configuración global del servidor. Está limitado por la política de autenticación/rate limit.

Una respuesta `200` significa que el servidor SMTP aceptó el mensaje para entrega. No garantiza que el buzón final lo haya mostrado en Recibidos: revisar también Spam/No deseado y cualquier política de cuarentena del proveedor. Un error `503` indica configuración incompleta; un error `502` indica que el transporte SMTP falló. Los detalles técnicos se guardan en los logs del backend y no se devuelven al cliente.

### Secuencia de validación operativa

- Comprobar `GET /api/Email/status` con una sesión de desarrollador.
- Enviar una prueba a un buzón que puedas consultar y revisar Recibidos y Spam.
- Probar alta de administrador inicial y alta de colaborador; confirmar `emailSent` y el correo real.
- Simular un correo no válido o un SMTP no disponible; verificar que la cuenta y su inventario se mantienen creados y se puede usar Gestión de usuarios para corregir el correo y reenviar credenciales.
- Probar el reenvío de credenciales con un destinatario válido y con un servidor no disponible. Si no se confirma el envío, el email y la contraseña anteriores deben conservarse.
- Aprobar un usuario y comprobar la notificación de activación. Si falla el correo, la cuenta sigue activada y la respuesta avisa del problema.
- Solicitar recuperación, aprobarla y comprobar el enlace de un solo uso. Si falla el envío, la aprobación/token temporal se revierte y la solicitud permanece disponible para reintentar.
- Volver a probar todos los flujos tras reiniciar la API para comprobar que la configuración procede del entorno y no de memoria/local storage.

## Flujos conectados

- Alta de usuario y administrador inicial: `ManagedUserRegistration` y `UserCredentialMailer`.
- Reenvío de credenciales: `UserManagementService` y `UserCredentialMailer`.
- Notificación de activación: `UserService`.
- Recuperación: `PasswordRecoveryService`.

Los mensajes con credenciales temporales escapan los valores dinámicos antes de incluirlos en HTML. Las excepciones del proveedor se registran sin devolver al usuario el contenido del error ni los secretos.

## Retirada del SMTP empresarial

La migración `20261202150000_RemoveCompanySmtpSettings` elimina `SmtpEmail`, `SmtpPassword` y `SmtpApproverEmail` de `CompanySettings` y `Profiles`. Las contraseñas SMTP almacenadas por empresa dejan de usarse; la migración `Down` solo reconstruye columnas vacías y no puede recuperar sus valores. Tomar una copia de seguridad antes de aplicar la migración si necesitas conservar esos datos históricos.

La migración se aplica al iniciar la API mediante `Database.MigrateAsync()` (salvo entorno `Testing`). No ejecutar el SQL manualmente. El actual `Security:EncryptionKey` deja de ser obligatorio si su único consumidor era el cifrado SMTP retirado; si existe en el entorno, puede permanecer sin efecto.

