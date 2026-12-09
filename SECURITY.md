# Guía de Seguridad y Operación — OmniStock API

## 1. Gestión de `Security:EncryptionKey` (Cifrado SMTP AES-256-GCM)
- **Generación:** Generar una clave aleatoria de al menos 32 bytes (256 bits), independiente de `Jwt:Key`:
  ```powershell
  [Convert]::ToBase64String((1..32 | ForEach-Object { [byte](Get-Random -Minimum 0 -Maximum 256) }))
  ```

## 2. Sesiones y credenciales
- Los refresh tokens son opacos; en la base de datos se almacena su hash, no el valor original.
- La rotación de un refresh token bloquea la fila correspondiente en PostgreSQL durante la transacción. Una segunda renovación concurrente no puede reutilizar el hash que ya fue rotado.
- Cuando Gestión de usuarios reenvía credenciales temporales y el proveedor confirma el envío, se revocan las sesiones activas de ese usuario en esa empresa. Si el envío falla, se restauran las credenciales anteriores y no se revocan las sesiones.
- La recuperación de contraseña completada invalida las sesiones y tokens anteriores según la fecha de emisión.

## 3. Roles de sistema y permisos
- Los roles de sistema 1 (Desarrollador) y 2 (Administrador) no admiten cambios en su matriz de permisos. La restricción se aplica tanto en HTTP como en la capa de servicio.
- La matriz de roles personalizados (ID mayor que 2) se administra desde el rol Desarrollador.
- Las comprobaciones de permisos complementan, pero no sustituyen, los filtros por empresa y propietario en cada consulta o mutación.

## 4. Rutas con información de alcance empresarial
- El historial de auditoría y el historial global de anulaciones requieren `VIEW_MASTER_INVENTORY`.
- La consulta externa de DNI requiere `MANAGE_MASTER_CATALOG`, ya que devuelve datos personales utilizados en el alta de clientes.
- El ámbito de empresa procede del claim `CompanyId` de la sesión autenticada; no se acepta un identificador de empresa suministrado por el cliente para ampliar el acceso.
