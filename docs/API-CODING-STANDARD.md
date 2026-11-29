# Estándar de codificación — ApiInventory

**Estado:** estándar vigente para nuevas funcionalidades y código refactorizado  
**Arquitectura:** monolito modular con arquitectura en capas  
**Plataforma:** ASP.NET Core Web API, C#, Entity Framework Core y PostgreSQL

Este documento define cómo debe organizarse, escribirse, probarse y mantenerse el código de ApiInventory. Su objetivo es consolidar la arquitectura existente sin reemplazarla ni modificar innecesariamente los contratos HTTP utilizados por WebInventory.

## 1. Arquitectura oficial

ApiInventory mantiene una arquitectura en capas. El flujo esperado es:

`HTTP → Controller → Service Interface → Service → Persistence / External Integration`

Las dependencias se resuelven mediante inyección de dependencias. Los controladores no deben acceder directamente a la base de datos ni implementar reglas de negocio.

### Responsabilidad por carpeta

| Ubicación | Responsabilidad |
| --- | --- |
| `Controllers/` | Endpoints HTTP, autorización de la operación, validación de entrada y traducción del resultado a HTTP. |
| `Services/` | Casos de uso, reglas de negocio y coordinación de operaciones. |
| `Services/IServices/` | Contratos públicos de los servicios y resultados específicos de aplicación. |
| `Models/` | Entidades persistidas y objetos de dominio. |
| `Models/DTO/` | Contratos de entrada y salida de la API. |
| `Data/` | `AppDbContext`, configuración del modelo y persistencia EF Core. |
| `Repositories/` | Abstracciones genéricas de persistencia y coordinación de unidad de trabajo heredada. |
| `Security/` | Autenticación, autorización, políticas de acceso, validadores y protección criptográfica. |
| `DependencyInjection/` | Registro de servicios, persistencia y autenticación en el contenedor DI. |
| `Helpers/` | Utilidades puras y reutilizables; no debe contener lógica de negocio. |
| `Migrations/` | Migraciones generadas y mantenidas por EF Core. |
| `InventoryAPI.Tests/` | Pruebas unitarias, de integración, aislamiento multiempresa y convenciones arquitectónicas. |
| `docs/` | Decisiones técnicas, contratos y documentación de mantenimiento. |

## 2. Reglas de dependencias

1. Un controlador depende de interfaces de servicios, políticas de autorización y servicios propios del límite HTTP.
2. Un controlador nunca inyecta `AppDbContext`, `DbContext`, repositorios ni ejecuta consultas EF Core.
3. Un servicio no depende de clases de Controllers ni de `IActionResult`.
4. Los servicios se registran por interfaz, salvo componentes internos o infraestructura que no necesiten contrato público.
5. Las integraciones externas (correo, Storage, RENIEC, Firebase y otros proveedores) se encapsulan detrás de servicios con responsabilidades específicas.
6. Las políticas de seguridad compartidas se centralizan en `Security/`; no se duplican verificaciones incompatibles entre endpoints.

## 3. Persistencia: política para el patrón actual

El proyecto conserva Repository / Unit of Work por compatibilidad. Se permite el acceso directo a `AppDbContext` desde un servicio cuando el caso de uso necesita consultas EF Core complejas, proyecciones, bloqueos, concurrencia o transacciones explícitas.

- Para operaciones CRUD genéricas heredadas, se puede utilizar `WorkContainer<T>` y `IWorkFlow`.
- Para consultas de dominio complejas o transacciones explícitas, se puede inyectar `AppDbContext` en el servicio.
- No se debe introducir otro repositorio genérico que duplique `GenericRepository<T>`.
- No se debe inyectar simultáneamente `IWorkFlow` y `AppDbContext` por comodidad: ambos deben tener una necesidad concreta en ese servicio.
- Toda consulta o mutación multiempresa debe aplicar el ámbito de `CompanyId` en la consulta de persistencia, no solamente después de recuperar el registro.
- Las entidades y operaciones de inventario deben aplicar además las reglas de acceso al inventario correspondiente.

La coexistencia de ambos mecanismos es una transición explícita del sistema, no una autorización para utilizar persistencia de forma arbitraria.

## 4. Controladores

Los controladores deben ser delgados y heredar de `BaseApiController`.

Pueden:
- Leer claims mediante los métodos seguros de `BaseApiController`.
- Comprobar la autorización de la operación mediante las políticas compartidas.
- Validar el contrato recibido y responder con códigos HTTP.
- Convertir `ServiceResult` mediante `FromServiceResult`.

No deben:
- Consultar o modificar `AppDbContext`.
- Crear transacciones ni coordinar varios repositorios.
- Implementar reglas de licencia, inventario, permisos de negocio o aislamiento.
- Generar JWT, gestionar hash de tokens o aplicar lógica de sesiones.
- Construir correos ni llamar directamente a proveedores externos.

Se mantienen las rutas y nombres JSON publicados mientras WebInventory dependa de ellos. Una mejora interna no justifica romper un endpoint sin una migración coordinada.

## 5. Servicios y contratos

- Cada servicio debe representar una responsabilidad funcional coherente.
- La interfaz pública se declara en `Services/IServices/`; la implementación en `Services/`.
- No se deben añadir métodos a servicios grandes por simple proximidad temática. Cuando una responsabilidad tenga ciclo de vida, seguridad o dependencias propias, se separa en un servicio específico.
- Para operaciones de negocio nuevas o migradas, el contrato preferido es `Task<ServiceResult>`. Las respuestas tipadas específicas se pueden definir como records DTO.
- Los retornos heredados (`bool`, tuplas y `object`) se mantienen temporalmente cuando migrarlos implicaría cambiar varios consumidores a la vez. Los controladores deben adaptar esos resultados a respuestas HTTP explícitas; no deben crear nuevos estilos de retorno sin razón.
- Un resultado desconocido o no contemplado nunca debe convertirse silenciosamente en HTTP 200.
- Los servicios no deben filtrar excepciones internas, credenciales, tokens, cadenas de conexión o respuestas crudas de proveedores al cliente.

## 6. DTO y mapeos

- Los endpoints nuevos reciben DTO de entrada y devuelven DTO de salida.
- No se exponen entidades EF directamente si contienen navegación, secretos, campos internos o datos no destinados al consumidor.
- El mapeo debe ser explícito y mantenerse en un lugar consistente por funcionalidad: preferentemente en el servicio o en un mapper dedicado cuando sea reutilizado.
- Los DTO deben tener validación declarativa cuando sea posible y validación de reglas de negocio dentro del servicio.
- Evitar DTO duplicados que representen exactamente el mismo contrato.

Convención recomendada para tipos nuevos: `FeatureCreateRequest`, `FeatureUpdateRequest`, `FeatureResponse` o `FeatureDto`. No renombrar contratos existentes sin verificar primero sus consumidores.

## 7. Seguridad y aislamiento multiempresa

- Nunca confiar en `CompanyId`, `UserId`, `RoleId` o permisos enviados por el cliente como autoridad.
- El ámbito autenticado debe obtenerse de los claims validados.
- El servicio debe aplicar el ámbito empresarial y comprobar que el recurso pertenece a la empresa antes de leerlo o modificarlo.
- Las operaciones compartidas entre inventarios deben utilizar las políticas de `InventoryAccessPolicy` y los servicios de alcance existentes.
- No devolver información que permita confirmar la existencia de recursos de otra empresa.
- Los secretos se leen desde configuración segura/variables de entorno/almacén de secretos; nunca se versionan.
- Los logs deben aportar contexto operativo sin incluir contraseñas, JWT, refresh tokens, claves SMTP o claves administrativas.

## 8. Errores y respuestas HTTP

- Las excepciones no controladas se procesan en `GlobalExceptionHandler`.
- Las validaciones de entrada devuelven 400; recursos no encontrados 404; conflictos de estado 409; autenticación/autorización 401/403.
- Los errores funcionales controlados se expresan mediante `ServiceResult` y se mapean en `BaseApiController.FromServiceResult`.
- No se capturan excepciones para ignorarlas. Si se recupera un error, debe registrarse y devolverse un resultado seguro y explícito.
- Los mensajes públicos deben ser útiles sin revelar detalles internos de infraestructura.

## 9. Convenciones C#

- Usar PascalCase para clases, interfaces, métodos y propiedades; interfaces con prefijo `I`.
- Usar camelCase para parámetros y variables locales.
- Usar `_camelCase` para campos privados.
- Preferir namespaces de archivo en código nuevo.
- Preferir llaves incluso en instrucciones de una sola línea.
- Ordenar los `using` de forma consistente y eliminar los que no se utilizan.
- Preferir nombres en inglés para nuevos identificadores de código. Los mensajes al usuario pueden estar en español.
- Mantener nombres públicos existentes cuando renombrarlos pueda afectar contratos o consumidores.
- Utilizar `CancellationToken` en nuevas operaciones asíncronas que realizan I/O y propagarlo a EF Core, HTTP y streams.
- Usar UTC para instantes persistidos y comparaciones temporales del servidor. Las conversiones a hora local se hacen en el límite de presentación.
- No usar `async void`, trabajo fire-and-forget sin supervisión ni bloqueos síncronos sobre tareas.
- No agregar comentarios que repitan literalmente el código. Documentar decisiones, invariantes y riesgos.

Las reglas base se configuran en el archivo raíz `.editorconfig`.

## 10. Configuración y arranque

- `Program.cs` compone la aplicación; no debe ser un catálogo extenso de registros DI.
- Los registros de persistencia, servicios y autenticación viven en `DependencyInjection/`.
- La configuración se valida al arrancar cuando la ausencia de un valor impediría operar de forma segura.
- Desarrollo, pruebas y producción deben tener comportamientos explícitos; no incluir credenciales por defecto en archivos versionados.
- Las migraciones y las tareas de inicialización deben ser idempotentes y estar separadas de los controladores.

## 11. Pruebas obligatorias

Para cambios de negocio:
- Prueba del camino correcto.
- Pruebas de validación y estados de error.
- Pruebas de aislamiento entre empresas.
- Pruebas de autorización para los roles/permisos relevantes.
- Pruebas de transacción/concurrencia cuando afecten stock, ventas, asignaciones o saldos.

Para cambios arquitectónicos:
- Compilación Release.
- Suite automatizada completa.
- Pruebas de convenciones que eviten dependencias prohibidas en Controllers.

Los cambios no se consideran terminados únicamente porque compilan. La validación funcional debe cubrir los flujos afectados y preservar los contratos existentes.

## 12. Migración del código heredado

Este estándar se aplica inmediatamente a código nuevo y a código que se modifique. Los patrones anteriores no se reescriben masivamente sin pruebas y sin verificar consumidores.

Prioridad de migración:
1. Eliminar acceso directo a EF Core desde Controllers.
2. Separar autenticación/sesiones y reducir servicios con múltiples responsabilidades.
3. Aplicar contratos uniformes de resultados a los servicios migrados.
4. Reducir progresivamente dependencias heredadas de Repository / Unit of Work donde ya no aporten valor.
5. Ampliar pruebas arquitectónicas y de aislamiento.

Toda excepción temporal debe quedar justificada en el PR correspondiente y no convertirse en patrón para funcionalidades nuevas.
