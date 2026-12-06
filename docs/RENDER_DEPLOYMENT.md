# Despliegue de InventoryAPI en Render

## Estado de despliegue

La API se publica como Web Service desde Docker, usando el Dockerfile de la raíz del repositorio.

- Runtime: .NET 10 / ASP.NET Core.
- Puerto interno: 8080 (ASPNETCORE_HTTP_PORTS).
- Health check de proceso: /health/live.
- Base de datos: PostgreSQL externo. Este repositorio no crea una base temporal.

La API aplica las migraciones de Entity Framework Core durante el arranque y prepara los datos iniciales. Por ello, el contenedor puede compilar correctamente sin una base de datos, pero el servicio no llegará a estar disponible hasta configurar una conexión PostgreSQL válida. No apuntar a una base con datos existentes sin revisar primero el plan de migración y respaldo.

## Variables de entorno

Configurar los valores sensibles en Render > servicio > Environment. No guardar secretos en Git ni en archivos versionados.

### Obligatorias para iniciar

| Variable de Render | Uso |
| --- | --- |
| ConnectionStrings__DefaultConnection | Cadena de conexión PostgreSQL. |
| Jwt__Key | Clave JWT de al menos 32 caracteres en producción. |
| Jwt__Issuer | Emisor esperado por la validación JWT. |
| Jwt__Audience | Audiencia esperada por la validación JWT. |
| Cors__AllowedOrigins__0 | Origen HTTPS exacto del frontend publicado. |

### Almacenamiento privado de archivos

- Supabase__Url
- Supabase__SecretKey
- Supabase__Bucket

La clave secreta solo debe estar en el entorno del servidor. El bucket debe existir y conservar su configuración privada.

### Correo saliente (SMTP)

La configuración preferida usa:

- Email__SmtpHost
- Email__SmtpPort (por defecto 587)
- Email__SenderEmail
- Email__SenderName (opcional; por defecto OmniStock)
- Email__SmtpUser
- Email__SmtpPassword
- Email__EnableSsl (por defecto true)

El código mantiene compatibilidad con las claves heredadas bajo PasswordRecovery__*.

### Otras integraciones

Revisar Security__EncryptionKey, PaymentCredentials__*, Decolecta__Token, DecolectaApi__* y cualquier integración habilitada antes de abrir el servicio al público. Configurar solo credenciales reales y necesarias; nunca usar valores de desarrollo en Production.

Firebase se inicializa de forma opcional si existe firebase-key.json junto al contenido publicado. No incluir ese archivo en el repositorio. Antes de habilitar notificaciones push en producción, definir una estrategia segura de provisión de credenciales y validar el flujo.

## Configuración del servicio en Render

1. Crear un Web Service dentro del proyecto OmniStock, entorno Production.
2. Conectar el repositorio Yoss2003/ApiInventory, rama main.
3. Seleccionar Docker y usar ./Dockerfile.
4. Elegir una región cercana a la base PostgreSQL que se conectará (Supabase está en Ohio).
5. Configurar el health check path /health/live.
6. No habilitar tráfico público de producción hasta que la base de datos y las variables obligatorias estén configuradas y verificadas.

## Comprobaciones previas a producción

- Ejecutar build y pruebas de la solución en CI.
- Verificar conectividad PostgreSQL y aplicar migraciones en un entorno controlado.
- Confirmar que el origen CORS coincide exactamente con el dominio HTTPS del frontend.
- Configurar secretos de correo, almacenamiento, cifrado y proveedores que realmente se habilitarán.
- Revisar logs de inicio y confirmar que las tareas de migración y seed son seguras para el esquema destino.
- Probar autenticación, recuperación de contraseña, carga/descarga de archivos y flujos de pago en sandbox.
