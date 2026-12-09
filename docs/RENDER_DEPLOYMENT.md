# Despliegue de InventoryAPI en Render

## Estado de despliegue

La API se publica como Web Service desde Docker, usando el Dockerfile de la raíz del repositorio.

- Runtime: .NET 10 / ASP.NET Core.
- Puerto interno: 8080 (`ASPNETCORE_HTTP_PORTS`).
- Health check de proceso: `/health/live`.
- Base de datos: PostgreSQL externo. Este repositorio no crea una base temporal.

La API valida la cadena de conexión PostgreSQL, la clave JWT y el origen CORS al iniciar. También aplica las migraciones de Entity Framework Core y prepara datos iniciales. El contenedor puede compilar sin una base de datos, pero la aplicación no inicia ni pasa el health check hasta configurar una conexión PostgreSQL válida. No apuntar a una base con datos existentes sin revisar antes el plan de migración y respaldo.

## Variables de entorno

Configurar valores sensibles en Render > servicio > Environment. No guardar secretos en Git ni en archivos versionados.

### Obligatorias para iniciar

| Variable de Render | Uso |
| --- | --- |
| `ConnectionStrings__DefaultConnection` | Cadena de conexión PostgreSQL. |
| `Jwt__Key` | Clave JWT de al menos 32 caracteres en producción. |
| `Cors__AllowedOrigins__0` | Hostname u origen HTTPS exacto del frontend. |

`Jwt__Issuer` y `Jwt__Audience` tienen valores por defecto en `appsettings.json`; se pueden sobrescribir en Render si se desea usar identificadores propios.

La configuración CORS acepta tanto un origen completo (`https://app.example.com`) como un hostname sin esquema (`app.example.com`). El Blueprint usa referencias de servicio para entregar el hostname público del frontend; el backend lo normaliza a HTTPS y elimina rutas, query y fragmentos.

### Inicialización de la primera cuenta desarrollador

En una base de datos nueva, la API crea de forma idempotente los roles reservados 1 (Desarrollador) y 2 (Administrador). Si todavía no existe ningún usuario con rol 1, el arranque exige estas variables temporales:

| Variable de Render | Uso |
| --- | --- |
| `Bootstrap__Developer__Enabled` | Debe ser `true` únicamente para autorizar la creación inicial. |
| `Bootstrap__Developer__Username` | Usuario único, entre 3 y 50 caracteres, sin espacios. |
| `Bootstrap__Developer__Email` | Correo válido y único. |
| `Bootstrap__Developer__FirstName` | Nombres del desarrollador, hasta 100 caracteres. |
| `Bootstrap__Developer__LastName` | Apellidos del desarrollador, hasta 100 caracteres. |
| `Bootstrap__Developer__Password` | Contraseña elegida por el responsable, entre 16 y 128 caracteres. |

La cuenta se asocia a **Administración Central** (RUC `00000000000`), crea su ficha de empleado con los nombres y apellidos configurados, se guarda con hash PBKDF2 y no se envía por correo ni se devuelve en respuestas. No se crea un endpoint público de bootstrap. La API falla al iniciar si no existe un desarrollador y el bootstrap no está habilitado/configurado.

Después de confirmar que puedes iniciar sesión con la cuenta desarrollador, elimina las seis variables `Bootstrap__Developer__*` del servicio. La cuenta ya creada permanece; los siguientes arranques no vuelven a crearla ni cambian su contraseña. Si se pierde la contraseña, utiliza el proceso normal de recuperación/autorización, no vuelvas a habilitar el bootstrap para reemplazar una cuenta existente.

### Almacenamiento privado de archivos

- `Supabase__Url`
- `Supabase__SecretKey`
- `Supabase__Bucket`

La clave secreta solo debe estar en el entorno del servidor. El bucket debe existir y conservar su configuración privada.


### Protección de acceso a PostgreSQL

OmniStock utiliza PostgreSQL exclusivamente desde esta API .NET; Angular no consulta las tablas mediante la Data API de Supabase. La migración `20261206011500_SecureSupabasePublicSchema` cierra el esquema `public` para `anon`, `authenticated` y `service_role`, elimina los permisos predeterminados que Supabase concede a esos roles y habilita RLS en las tablas de la aplicación. Las futuras tablas creadas por EF Core también nacen sin permisos para esos roles.

Esta protección no afecta el bucket privado de Supabase Storage: la API continúa usando `Supabase__SecretKey` únicamente en el servidor. No agregar claves de Supabase al frontend ni conceder acceso directo a las tablas desde Angular.

### Correo saliente transaccional (Brevo API)

Configurar en Render > servicio de API > Environment:

- `Email__BrevoApiKey` (secreto API de Brevo).
- `Email__SenderEmail` (remitente verificado/autorizado en Brevo).
- `Email__SenderName` (opcional; por defecto OmniStock).

El backend envía mediante HTTPS a la API transaccional de Brevo (`POST https://api.brevo.com/v3/smtp/email`). No requiere puertos SMTP salientes, por lo que evita la restricción de SMTP de Render Free. La clave API solo existe en el servidor; nunca agregarla a Angular ni al repositorio. Durante la transición se admite `PasswordRecovery__SenderEmail` como fallback del remitente.

El envío depende de que la cuenta Brevo tenga habilitado el correo transaccional y de que el remitente esté registrado/verificado. Revisar `docs/GLOBAL-EMAIL.md` para la validación operativa y los flujos de correo.

### Otras integraciones

Revisar `Security__EncryptionKey`, `PaymentCredentials__*`, `Decolecta__Token`, `DecolectaApi__*` y cualquier integración habilitada antes de abrir el servicio al público. Configurar solo credenciales reales y necesarias; nunca usar valores de desarrollo en Production.

Firebase se inicializa de forma opcional si existe `firebase-key.json` junto al contenido publicado. No incluir ese archivo en el repositorio. Antes de habilitar notificaciones push en producción, definir una estrategia segura de provisión de credenciales y validar el flujo.

## Configuración declarativa de Render

El Blueprint del repositorio WebInventory declara `omnistock-api` y `omnistock-web` dentro del proyecto OmniStock / Production. La API usa Docker desde este repositorio, región Ohio y health check `/health/live`.

Los despliegues automáticos están desactivados hasta que la conexión PostgreSQL y las variables de producción estén configuradas. No desplegar la API antes de agregar `ConnectionStrings__DefaultConnection` y el origen CORS del frontend.

## Comprobaciones previas a producción

- Ejecutar build y pruebas de la solución en CI.
- Verificar conectividad PostgreSQL y aplicar migraciones en un entorno controlado.
- Confirmar que CORS coincide con el dominio HTTPS del frontend.
- Configurar secretos de correo, almacenamiento, cifrado y proveedores que realmente se habilitarán.
- Revisar logs de inicio y confirmar que las tareas de migración y seed son seguras para el esquema destino.
- Probar autenticación, recuperación de contraseña, carga/descarga de archivos y flujos de pago en sandbox.
- Usar planes que no se suspendan por inactividad para habilitar tráfico real y pagos.
