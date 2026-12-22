# Seguridad de recuperación de contraseñas y archivos privados

## Recuperación de contraseñas

- El endpoint público de solicitud no debe confirmar si una cuenta existe, está activa, tiene correo registrado o ya tiene una solicitud pendiente.
- Para entradas con formato válido, el servicio responde con el mismo estado HTTP y el mismo mensaje genérico en todos esos escenarios.
- El endpoint mantiene el rate limit de autenticación.
- Las solicitudes de un mismo usuario se serializan en PostgreSQL mediante un bloqueo advisory transaccional antes de comprobar solicitudes pendientes o crear una nueva.
- Los enlaces aprobados expirados se invalidan y dejan de bloquear una nueva solicitud.
- Los tokens de recuperación se almacenan como hash y se invalidan al completar el cambio de contraseña.

## Archivos privados

- Los archivos de clientes, artículos y evidencias no deben versionarse en Git.
- Los medios deben almacenarse en el bucket privado configurado y exponerse únicamente mediante endpoints autorizados.
- `PrivateFiles/` se ignora para impedir nuevas incorporaciones accidentales.
- La regla de ignore no elimina archivos que ya están versionados ni borra su historial. Antes de retirar un archivo legado del repositorio, debe confirmarse que ya no es necesario para la migración explícita de medios antiguos. La limpieza del historial Git es una operación separada que requiere coordinación porque cambia los identificadores de commits.
