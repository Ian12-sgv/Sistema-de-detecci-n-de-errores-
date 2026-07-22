# AlertaDatos.Web

App web interna para revisar y gestionar productos con existencia en tiendas que no aparecen en ninguna bodega.

## Conexion

Define la conexion en PowerShell antes de iniciar la web:

```powershell
$env:ALERTA_DB_CONNECTION="Server=SERVIDOR;Database=BODEGA_DATOS;User ID=USUARIO;Password=CLAVE;TrustServerCertificate=True;Encrypt=True"
```

No guardes credenciales reales en archivos del proyecto.

## Ejecutar

Desde la carpeta raiz de la solucion:

```powershell
dotnet run --project AlertaDatos.Web --urls http://localhost:5088
```

Luego abre:

```text
http://localhost:5088
```

## Funciones

- Dashboard de alertas por estado.
- Resumen de productos sin registro en bodegas.
- Filtros por estado, situacion y busqueda libre.
- Paginacion de alertas.
- Detalle de alerta.
- Cambio de estado: `Pendiente`, `Revisada`, `Resuelta`, `Ignorada`.
- Notas de seguimiento.
- Boton para ejecutar una nueva revision.

## Endpoints principales

- `GET /api/dashboard`
- `GET /api/alerts`
- `GET /api/alerts/{id}`
- `PATCH /api/alerts/{id}`
- `POST /api/scan`
