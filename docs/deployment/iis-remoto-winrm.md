# Despliegue a IIS remoto por WinRM

Nuevo tipo de destino `IISRemote` para publicar en un servidor Windows/IIS remoto
(accedido por IP/host + usuario y contraseña de máquina), reutilizando el mismo
motor de reglas, respaldos, manifiesto y rollback que Azure App Service.

## Cómo funciona

1. `DeployRunnerService` extrae el paquete y aplica las `DeployRule` activas igual que
   para cualquier otro destino, calculando la ruta destino absoluta:
   `RootPath` + `DestinationPath` de la regla (o la ruta relativa del archivo).
2. `WinRmIisDeployTarget.BackupAsync` conecta por WinRM, copia los archivos existentes
   a `%TEMP%` del servidor, los comprime y los descarga. El runner los guarda en el
   respaldo de rollback y en el ZIP de respaldo, igual que con Azure/FTPS.
3. `WinRmIisDeployTarget.DeployAsync` empaqueta los archivos a publicar en un ZIP
   (con un `manifest.json` de rutas destino), lo sube con `Copy-Item -ToSession`,
   lo descomprime en el servidor y copia cada archivo respetando la acción de la regla
   (`copy_overwrite`, `backup_and_copy`, `copy_if_not_exists`, `delete_and_copy`).
   Al terminar **siempre recicla el Application Pool** con `appcmd`.
4. Si falla la copia, el runner invoca `RollbackAsync`, que restaura los archivos
   respaldados y recicla el App Pool.

Toda la ejecución remota ocurre en un script de PowerShell generado en tiempo de
ejecución; la contraseña se pasa por variable de entorno, nunca por línea de comandos,
y se redacta de los mensajes de error.

## Requisitos en el servidor IIS

- **WinRM habilitado** y accesible desde la API (App Service Windows).
  - HTTPS (recomendado, puerto 5986):
    ```powershell
    winrm quickconfig -transport:https
    # o con certificado propio:
    # New-WSManInstance -ResourceURI winrm/config/Listener -SelectorSet @{Address="*";Transport="HTTPS"} -ValueSet @{Hostname="servidor";CertificateThumbprint="<thumbprint>"}
    ```
  - HTTP (puerto 5985) solo dentro de una red privada/VPN.
- **Firewall** abierto para el puerto elegido (5985/5986).
- **Cuenta de despliegue** con permiso de escritura en `RootPath` y permiso para
  reciclar el App Pool (`appcmd recycle apppool` requiere pertenecer a
  `IIS_IUSRS`/administradores o delegación equivalente).
- **Application Pool** existente cuyo nombre coincida con el configurado en el sitio.

## Requisitos en DeployManager (App Service Windows)

- Conectividad saliente al servidor IIS en 5985/5986. Si el servidor está en una red
  on-premise, usar **integración de VNet** (o VPN/ExpressRoute) en el App Service.
  App Service bloquea SMB (445), por eso este destino usa WinRM y no UNC.
- La app debe correr en un plan **Windows** (necesita `powershell.exe`).
- Habilitar **Always On** en el App Service: el despliegue se ejecuta en segundo plano
  dentro de la instancia de la API, y el reciclado por inactividad lo interrumpiría.

## Configuración del sitio

| Campo | Descripción |
| --- | --- |
| `TargetType` | `IISRemote` |
| `RootPath` | Ruta local del servidor, ej. `C:\inetpub\miapp` |
| `ServerAddress` | IP o hostname del servidor |
| `AppPoolName` | Nombre del Application Pool a reciclar |
| `Username` | Cuenta Windows (`dominio\usuario` o `SERVIDOR\usuario`) |
| `Password` | Contraseña de la cuenta |
| `WinRmPort` | Opcional; por defecto 5986 (HTTPS) o 5985 (HTTP) |
| `UseSsl` | `true` para WinRM sobre HTTPS (5986) |

## Limitaciones conocidas

- `ExistsAsync`/`DeleteAsync` no están soportados para destinos remotos (igual que
  FTPS). En un rollback manual, los archivos creados por el despliegue se marcan como
  omitidos en lugar de eliminarse; los archivos respaldados sí se restauran.
- El respaldo se descarga temporalmente a la API antes de archivarse; requiere
  espacio en `%TEMP%` proporcional al tamaño de los archivos respaldados.
- Si el App Pool bloquea archivos (DLLs), el reciclado ocurre al final. Para archivos
  bloqueados durante la copia, detener el App Pool manualmente o desplegar en una
  ventana de mantenimiento.
