# Sistema de detección de errores

Sistema interno para detectar inconsistencias de inventario: productos con existencia en tiendas activas que no tienen registro en ninguna bodega activa.

## Componentes

- `AlertaDatos.Web`: aplicación ASP.NET Core que expone la API y sirve el frontend.
- `AlertaDatos.Probe`: herramienta de consola para validar la regla y ejecutar revisiones manuales.

## Requisitos

- .NET 9 SDK.
- SQL Server con las tablas de inventario requeridas.

## Configuración

Define la conexión a SQL Server sin guardarla en el repositorio:

```powershell
$env:ALERTA_DB_CONNECTION="Server=SERVIDOR;Database=BASE;User ID=USUARIO;Password=CLAVE;Encrypt=True;TrustServerCertificate=True"
```

## Ejecución

```powershell
dotnet run --project AlertaDatos.Web --urls http://localhost:5088
```

Luego abre `http://localhost:5088`.

Consulta los README de cada proyecto para conocer los endpoints y comandos disponibles.
