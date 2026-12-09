# Correo saliente global de OmniStock

## Responsabilidad y seguridad

El correo saliente es un servicio de plataforma, no una preferencia empresarial. El proveedor, la clave API y el remitente se leen exclusivamente desde la configuración segura del backend. No se aceptan credenciales desde Angular y no se guardan en PostgreSQL.

Todos los flujos de correo usan `IEmailSender`; los servicios de negocio no conocen el proveedor. El adaptador de producción envía correos transaccionales mediante la API HTTPS de Brevo (`POST https://api.brevo.com/v3/smtp/email`). No utiliza sockets SMTP ni requiere abrir los puertos 25, 465 o 587.

## Variables de entorno para Render

Configurar en Render > servicio de API > Environment:

| Variable | Requerida | Uso |
| --- | --- | --- |
| `Email__BrevoApiKey` | Sí | API key transaccional de Brevo. Mantenerla como secreto. |
| `Email__SenderEmail` | Sí | Remitente verificado/autorizado en Brevo. |
| `Email__SenderName` | No | Nombre visible; por defecto `OmniStock`. |

Durante la transición, si `Email__SenderEmail` no existe, se acepta `PasswordRecovery__SenderEmail` como fallback. La clave API no tiene fallback SMTP: debe configurarse como `Email__BrevoApiKey`.

La cuenta de Brevo debe tener habilitado el envío transaccional y el remitente debe estar registrado/verificado. La clave API nunca debe colocarse en Angular, en el repositorio ni en archivos de configuración versionados.

## Pruebas

Los endpoints de diagnóstico existentes conservan su contrato:

1. `GET /api/Email/status` indica si la configuración requerida está presente. No realiza un envío.
2. `POST /api/Email/test` envía un correo de prueba al destino indicado, utilizando el proveedor global.

Una respuesta satisfactoria del endpoint significa que Brevo aceptó la solicitud de envío; no garantiza por sí sola que el mensaje haya llegado a la bandeja principal. Revisar también Spam/No deseado y los eventos de entrega de Brevo.

Los fallos HTTP del proveedor se registran en los logs con su código de estado. La respuesta al cliente no expone la clave API ni el cuerpo de error del proveedor.

## Flujos conectados

- Alta de usuario y administrador inicial: `ManagedUserRegistration` y `UserCredentialMailer`.
- Reenvío de credenciales: `UserManagementService` y `UserCredentialMailer`.
- Notificación de activación: `UserService`.
- Recuperación: `PasswordRecoveryService`.

Todos permanecen desacoplados del proveedor porque consumen `IEmailSender`.

## Configuración SMTP heredada

Las clases y claves SMTP heredadas se conservan temporalmente para compatibilidad de código y pruebas históricas, pero ya no están registradas como proveedor de `IEmailSender`. No configurar puertos SMTP en Render para el envío global de OmniStock.
