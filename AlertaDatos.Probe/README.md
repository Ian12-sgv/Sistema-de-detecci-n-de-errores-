# AlertaDatos.Probe

Prueba tecnica para validar la regla principal del Sistema de Alertas de Integridad de Inventario.

## Regla actual

Todo producto/codigo con existencia mayor a `0` en al menos una tienda activa debe tener al menos un registro en una bodega activa.

La alerta se genera cuando:

- El producto aparece en `dbo.tbHecInventario` asociado a una tienda activa.
- La tienda tiene `Tipo = 1` y `Status = 1`.
- La existencia en al menos una tienda activa es mayor a `0`.
- Ese mismo producto no tiene ningun registro en `dbo.tbHecInventario` asociado a una bodega activa.

Condiciones de bodega valida:

```sql
t.Tipo = 0
AND t.Status = 1
AND LTRIM(RTRIM(CONVERT(VARCHAR(20), t.dimID_Tienda))) <> '2010'
```

## Conexion

Define la cadena de conexion en PowerShell:

```powershell
$env:ALERTA_DB_CONNECTION="Server=SERVIDOR;Database=BASE;User ID=USUARIO;Password=CLAVE;TrustServerCertificate=True;Encrypt=True"
```

No guardes claves en archivos del proyecto. Pegalas solo en la terminal donde vas a ejecutar la prueba.

## Comandos

Resumen general, solo lectura:

```powershell
dotnet run --project AlertaDatos.Probe -- summary
```

Primeros productos con existencia en tiendas y sin ninguna bodega, solo lectura:

```powershell
dotnet run --project AlertaDatos.Probe -- missing --top 50
```

Crear tablas propias del prototipo en el esquema `Alertas`:

```powershell
dotnet run --project AlertaDatos.Probe -- init
```

Ejecutar revision y guardar alertas:

```powershell
dotnet run --project AlertaDatos.Probe -- scan
```

## Como saber que funciono

`summary` debe mostrar:

```text
Resumen de productos con existencia en tiendas vs bodegas
ProductosEnTiendas    ProductosConAlgunaBodega    ProductosSinNingunaBodega
```

`missing --top 50` debe mostrar:

```text
InventarioId    CodigoBarra    Nombre    Referencia    TiendasConExistencia
```

`scan` debe mostrar algo parecido a:

```text
Revision completada
RunId: 3
Detectadas: X
Nuevas: X
Ya existentes: 0
```

Si ejecutas `scan` por segunda vez sin cambios en la base, deberia mostrar:

```text
Nuevas: 0
Ya existentes: X
```

Eso confirma que no duplica alertas.

## Tablas usadas

El prototipo crea estas tablas en el esquema `Alertas`:

- `Alertas.AlertRules`
- `Alertas.AlertRuns`
- `Alertas.Alerts`

No modifica las tablas principales `dbo.tbDimInventario`, `dbo.tbDimTiendas` ni `dbo.tbHecInventario`.
