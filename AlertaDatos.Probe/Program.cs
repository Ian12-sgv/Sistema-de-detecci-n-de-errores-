using Microsoft.Data.SqlClient;
using System.Data;

const string RuleCode = "INV_EXISTENCIA_TIENDA_SIN_BODEGA";
const string RuleName = "Producto con existencia en tienda sin registro en ninguna bodega";

var options = Options.Parse(args);

if (options.ShowHelp)
{
    PrintHelp();
    return;
}

var connectionString = options.ConnectionString
    ?? Environment.GetEnvironmentVariable("ALERTA_DB_CONNECTION");

if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Falta la conexion SQL Server.");
    Console.Error.WriteLine("Define ALERTA_DB_CONNECTION o usa --connection \"Server=...;Database=...;Trusted_Connection=True;TrustServerCertificate=True\"");
    Environment.ExitCode = 1;
    return;
}

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync();

switch (options.Command)
{
    case "summary":
        await PrintSummaryAsync(connection);
        break;
    case "missing":
        await PrintMissingAsync(connection, options.Top);
        break;
    case "init":
        await EnsureAlertSchemaAsync(connection);
        Console.WriteLine("Esquema Alertas listo.");
        break;
    case "scan":
        await EnsureAlertSchemaAsync(connection);
        await RunScanAsync(connection);
        break;
    default:
        Console.Error.WriteLine($"Comando no reconocido: {options.Command}");
        PrintHelp();
        Environment.ExitCode = 1;
        break;
}

static async Task PrintSummaryAsync(SqlConnection connection)
{
    const string sql = """
        WITH StoreProducts AS
        (
            SELECT DISTINCT
                i.dimID_Inventario
            FROM dbo.tbHecInventario ht
            INNER JOIN dbo.tbDimTiendas tt
                ON tt.dimID_Tienda = ht.dimid_tienda
            INNER JOIN dbo.tbDimInventario i
                ON i.dimID_Inventario = ht.dimid_inventario
            WHERE
                tt.Tipo = 1
                AND tt.Status = 1
                AND ht.Existencia > 0
        ),
        ProductFlags AS
        (
            SELECT
                sp.dimID_Inventario,
                CASE
                    WHEN EXISTS
                    (
                        SELECT 1
                        FROM dbo.tbHecInventario hb
                        INNER JOIN dbo.tbDimTiendas tb
                            ON tb.dimID_Tienda = hb.dimid_tienda
                        WHERE
                            hb.dimid_inventario = sp.dimID_Inventario
                            AND tb.Tipo = 0
                            AND tb.Status = 1
                            AND LTRIM(RTRIM(CONVERT(VARCHAR(20), tb.dimID_Tienda))) <> '2010'
                    )
                    THEN 1
                    ELSE 0
                END AS TieneAlgunaBodega
            FROM StoreProducts sp
        )
        SELECT
            COUNT(1) AS ProductosEnTiendas,
            SUM(TieneAlgunaBodega) AS ProductosConAlgunaBodega,
            SUM(CASE WHEN TieneAlgunaBodega = 0 THEN 1 ELSE 0 END) AS ProductosSinNingunaBodega
        FROM ProductFlags;
        """;

    await using var command = NewCommand(sql, connection);
    await using var reader = await command.ExecuteReaderAsync();

    Console.WriteLine("Resumen de productos en tiendas vs bodegas");
    Console.WriteLine("ProductosEnTiendas\tProductosConAlgunaBodega\tProductosSinNingunaBodega");

    while (await reader.ReadAsync())
    {
        Console.WriteLine(
            $"{reader["ProductosEnTiendas"]}\t{reader["ProductosConAlgunaBodega"]}\t{reader["ProductosSinNingunaBodega"]}");
    }
}

static async Task PrintMissingAsync(SqlConnection connection, int top)
{
    const string sql = """
        WITH StoreProducts AS
        (
            SELECT
                i.dimID_Inventario,
                i.CodigoBarra,
                i.Nombre,
                i.Referencia,
                COUNT(DISTINCT tt.dimID_Tienda) AS TiendasConExistencia
            FROM dbo.tbHecInventario ht
            INNER JOIN dbo.tbDimTiendas tt
                ON tt.dimID_Tienda = ht.dimid_tienda
            INNER JOIN dbo.tbDimInventario i
                ON i.dimID_Inventario = ht.dimid_inventario
            WHERE
                tt.Tipo = 1
                AND tt.Status = 1
                AND ht.Existencia > 0
            GROUP BY
                i.dimID_Inventario,
                i.CodigoBarra,
                i.Nombre,
                i.Referencia
        )
        SELECT TOP (@Top)
            sp.dimID_Inventario,
            sp.CodigoBarra,
            sp.Nombre,
            sp.Referencia,
            sp.TiendasConExistencia
        FROM StoreProducts sp
        WHERE NOT EXISTS
        (
            SELECT 1
            FROM dbo.tbHecInventario hb
            INNER JOIN dbo.tbDimTiendas tb
                ON tb.dimID_Tienda = hb.dimid_tienda
            WHERE
                hb.dimid_inventario = sp.dimID_Inventario
                AND tb.Tipo = 0
                AND tb.Status = 1
                AND LTRIM(RTRIM(CONVERT(VARCHAR(20), tb.dimID_Tienda))) <> '2010'
        )
        ORDER BY
            sp.Nombre;
        """;

    await using var command = NewCommand(sql, connection);
    command.Parameters.Add("@Top", SqlDbType.Int).Value = top;

    await using var reader = await command.ExecuteReaderAsync();

    Console.WriteLine($"Primeros {top} productos con existencia en tiendas y sin ninguna bodega");
    Console.WriteLine("InventarioId\tCodigoBarra\tNombre\tReferencia\tTiendasConExistencia");

    while (await reader.ReadAsync())
    {
        Console.WriteLine(
            $"{reader["dimID_Inventario"]}\t{reader["CodigoBarra"]}\t{reader["Nombre"]}\t{reader["Referencia"]}\t{reader["TiendasConExistencia"]}");
    }
}

static async Task EnsureAlertSchemaAsync(SqlConnection connection)
{
    const string sql = """
        IF SCHEMA_ID(N'Alertas') IS NULL
            EXEC(N'CREATE SCHEMA Alertas');

        IF OBJECT_ID(N'Alertas.AlertRules', N'U') IS NULL
        BEGIN
            CREATE TABLE Alertas.AlertRules
            (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AlertRules PRIMARY KEY,
                Code NVARCHAR(80) NOT NULL CONSTRAINT UQ_AlertRules_Code UNIQUE,
                Name NVARCHAR(200) NOT NULL,
                Description NVARCHAR(1000) NOT NULL,
                IsActive BIT NOT NULL CONSTRAINT DF_AlertRules_IsActive DEFAULT (1),
                CreatedAt DATETIME2(0) NOT NULL CONSTRAINT DF_AlertRules_CreatedAt DEFAULT (SYSDATETIME())
            );
        END;

        IF NOT EXISTS (SELECT 1 FROM Alertas.AlertRules WHERE Code = @RuleCode)
        BEGIN
            INSERT INTO Alertas.AlertRules (Code, Name, Description)
            VALUES
            (
                @RuleCode,
                @RuleName,
                N'Todo producto con existencia mayor a 0 en al menos una tienda activa debe tener al menos un registro en una bodega activa. Si no aparece en ninguna bodega, se genera una alerta.'
            );
        END;

        IF OBJECT_ID(N'Alertas.AlertRuns', N'U') IS NULL
        BEGIN
            CREATE TABLE Alertas.AlertRuns
            (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AlertRuns PRIMARY KEY,
                RuleCode NVARCHAR(80) NOT NULL,
                StartedAt DATETIME2(0) NOT NULL CONSTRAINT DF_AlertRuns_StartedAt DEFAULT (SYSDATETIME()),
                FinishedAt DATETIME2(0) NULL,
                DetectedCount INT NOT NULL CONSTRAINT DF_AlertRuns_DetectedCount DEFAULT (0),
                NewCount INT NOT NULL CONSTRAINT DF_AlertRuns_NewCount DEFAULT (0),
                ExistingCount INT NOT NULL CONSTRAINT DF_AlertRuns_ExistingCount DEFAULT (0),
                Status NVARCHAR(30) NOT NULL CONSTRAINT DF_AlertRuns_Status DEFAULT (N'Running'),
                ErrorMessage NVARCHAR(2000) NULL
            );
        END;

        IF OBJECT_ID(N'Alertas.Alerts', N'U') IS NULL
        BEGIN
            CREATE TABLE Alertas.Alerts
            (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Alerts PRIMARY KEY,
                RuleCode NVARCHAR(80) NOT NULL,
                FirstRunId BIGINT NOT NULL,
                LastRunId BIGINT NOT NULL,
                DimIdInventario INT NOT NULL,
                CodigoBarra NVARCHAR(80) NULL,
                Nombre NVARCHAR(300) NULL,
                Referencia NVARCHAR(120) NULL,
                Tiendas NVARCHAR(MAX) NULL,
                BodegaId INT NOT NULL,
                Bodega NVARCHAR(200) NOT NULL,
                Region NVARCHAR(120) NULL,
                Status NVARCHAR(30) NOT NULL CONSTRAINT DF_Alerts_Status DEFAULT (N'Pendiente'),
                FirstDetectedAt DATETIME2(0) NOT NULL CONSTRAINT DF_Alerts_FirstDetectedAt DEFAULT (SYSDATETIME()),
                LastDetectedAt DATETIME2(0) NOT NULL CONSTRAINT DF_Alerts_LastDetectedAt DEFAULT (SYSDATETIME()),
                ResolvedAt DATETIME2(0) NULL,
                Notes NVARCHAR(1000) NULL
            );

            CREATE UNIQUE INDEX UX_Alerts_Rule_Product_Bodega
                ON Alertas.Alerts (RuleCode, DimIdInventario, BodegaId);

            CREATE INDEX IX_Alerts_Status_Bodega
                ON Alertas.Alerts (Status, BodegaId, LastDetectedAt);

            CREATE INDEX IX_Alerts_CodigoBarra
                ON Alertas.Alerts (CodigoBarra);
        END;

        IF OBJECT_ID(N'Alertas.Alerts', N'U') IS NOT NULL
           AND COL_LENGTH(N'Alertas.Alerts', N'Tiendas') IS NULL
        BEGIN
            ALTER TABLE Alertas.Alerts
                ADD Tiendas NVARCHAR(MAX) NULL;
        END;
        """;

    await using var command = NewCommand(sql, connection);
    command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = RuleCode;
    command.Parameters.Add("@RuleName", SqlDbType.NVarChar, 200).Value = RuleName;
    await command.ExecuteNonQueryAsync();
}

static async Task RunScanAsync(SqlConnection connection)
{
    const string sql = """
        SET XACT_ABORT ON;

        BEGIN TRANSACTION;

        DECLARE @RunIdTable TABLE (Id BIGINT NOT NULL);

        INSERT INTO Alertas.AlertRuns (RuleCode)
        OUTPUT INSERTED.Id INTO @RunIdTable
        VALUES (@RuleCode);

        DECLARE @RunId BIGINT = (SELECT TOP (1) Id FROM @RunIdTable);

        WITH StoreProductStores AS
        (
            SELECT
                i.dimID_Inventario,
                CONVERT(NVARCHAR(80), i.CodigoBarra) AS CodigoBarra,
                CONVERT(NVARCHAR(300), i.Nombre) AS Nombre,
                CONVERT(NVARCHAR(120), i.Referencia) AS Referencia,
                tt.dimID_Tienda,
                CONVERT
                (
                    NVARCHAR(300),
                    CONCAT
                    (
                        LTRIM(RTRIM(CONVERT(VARCHAR(20), tt.dimID_Tienda))),
                        N' - ',
                        tt.Nombre,
                        N' (Exist: ',
                        CONVERT(DECIMAL(18,2), SUM(CASE WHEN ht.Existencia < 0 THEN 0 ELSE ht.Existencia END)),
                        N')'
                    )
                ) AS Tienda
            FROM dbo.tbHecInventario ht
            INNER JOIN dbo.tbDimTiendas tt
                ON tt.dimID_Tienda = ht.dimid_tienda
            INNER JOIN dbo.tbDimInventario i
                ON i.dimID_Inventario = ht.dimid_inventario
            WHERE
                tt.Tipo = 1
                AND tt.Status = 1
            GROUP BY
                i.dimID_Inventario,
                i.CodigoBarra,
                i.Nombre,
                i.Referencia,
                tt.dimID_Tienda,
                tt.Nombre
            HAVING
                SUM(CASE WHEN ht.Existencia < 0 THEN 0 ELSE ht.Existencia END) > 0
        ),
        StoreProducts AS
        (
            SELECT
                dimID_Inventario,
                CodigoBarra,
                Nombre,
                Referencia,
                COUNT(1) AS TiendasConExistencia,
                STRING_AGG(CONVERT(NVARCHAR(MAX), Tienda), N', ') AS Tiendas
            FROM StoreProductStores
            GROUP BY
                dimID_Inventario,
                CodigoBarra,
                Nombre,
                Referencia
        )
        SELECT
            sp.dimID_Inventario,
            sp.CodigoBarra,
            sp.Nombre,
            sp.Referencia,
            sp.Tiendas,
            CONVERT(INT, 0) AS BodegaId,
            CONVERT(NVARCHAR(200), N'SIN REGISTRO EN BODEGAS') AS Bodega,
            CONVERT(NVARCHAR(120), CONCAT(N'EXISTENCIA EN ', sp.TiendasConExistencia, N' TIENDA(S)')) AS Region
        INTO #Detected
        FROM StoreProducts sp
        WHERE NOT EXISTS
        (
            SELECT 1
            FROM dbo.tbHecInventario hb
            INNER JOIN dbo.tbDimTiendas tb
                ON tb.dimID_Tienda = hb.dimid_tienda
            WHERE
                hb.dimid_inventario = sp.dimID_Inventario
                AND tb.Tipo = 0
                AND tb.Status = 1
                AND LTRIM(RTRIM(CONVERT(VARCHAR(20), tb.dimID_Tienda))) <> '2010'
        );

        DECLARE @DetectedCount INT = (SELECT COUNT(1) FROM #Detected);
        DECLARE @ExistingCount INT =
        (
            SELECT COUNT(1)
            FROM #Detected d
            INNER JOIN Alertas.Alerts a
                ON a.RuleCode = @RuleCode
               AND a.DimIdInventario = d.dimID_Inventario
               AND a.BodegaId = d.BodegaId
        );

        UPDATE a
        SET
            a.LastRunId = @RunId,
            a.LastDetectedAt = SYSDATETIME(),
            a.CodigoBarra = d.CodigoBarra,
            a.Nombre = d.Nombre,
            a.Referencia = d.Referencia,
            a.Tiendas = d.Tiendas,
            a.Bodega = d.Bodega,
            a.Region = d.Region,
            a.Status = CASE WHEN a.Status = N'Resuelta' THEN N'Pendiente' ELSE a.Status END,
            a.ResolvedAt = CASE WHEN a.Status = N'Resuelta' THEN NULL ELSE a.ResolvedAt END
        FROM Alertas.Alerts a
        INNER JOIN #Detected d
            ON a.RuleCode = @RuleCode
           AND a.DimIdInventario = d.dimID_Inventario
           AND a.BodegaId = d.BodegaId;

        INSERT INTO Alertas.Alerts
        (
            RuleCode,
            FirstRunId,
            LastRunId,
            DimIdInventario,
            CodigoBarra,
            Nombre,
            Referencia,
            Tiendas,
            BodegaId,
            Bodega,
            Region
        )
        SELECT
            @RuleCode,
            @RunId,
            @RunId,
            d.dimID_Inventario,
            d.CodigoBarra,
            d.Nombre,
            d.Referencia,
            d.Tiendas,
            d.BodegaId,
            d.Bodega,
            d.Region
        FROM #Detected d
        WHERE NOT EXISTS
        (
            SELECT 1
            FROM Alertas.Alerts a
            WHERE a.RuleCode = @RuleCode
              AND a.DimIdInventario = d.dimID_Inventario
              AND a.BodegaId = d.BodegaId
        );

        DECLARE @NewCount INT = @@ROWCOUNT;

        UPDATE Alertas.AlertRuns
        SET
            FinishedAt = SYSDATETIME(),
            DetectedCount = @DetectedCount,
            ExistingCount = @ExistingCount,
            NewCount = @NewCount,
            Status = N'Completed'
        WHERE Id = @RunId;

        SELECT
            @RunId AS RunId,
            @DetectedCount AS DetectedCount,
            @NewCount AS NewCount,
            @ExistingCount AS ExistingCount;

        COMMIT TRANSACTION;
        """;

    await using var command = NewCommand(sql, connection);
    command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = RuleCode;

    await using var reader = await command.ExecuteReaderAsync();
    if (await reader.ReadAsync())
    {
        Console.WriteLine("Revision completada");
        Console.WriteLine($"RunId: {reader["RunId"]}");
        Console.WriteLine($"Detectadas: {reader["DetectedCount"]}");
        Console.WriteLine($"Nuevas: {reader["NewCount"]}");
        Console.WriteLine($"Ya existentes: {reader["ExistingCount"]}");
    }
}

static SqlCommand NewCommand(string sql, SqlConnection connection)
{
    return new SqlCommand(sql, connection)
    {
        CommandTimeout = 300
    };
}

static void PrintHelp()
{
    Console.WriteLine("""
        Prueba tecnica del Sistema de Alertas de Integridad de Inventario

        Uso:
          dotnet run --project AlertaDatos.Probe -- summary
          dotnet run --project AlertaDatos.Probe -- missing --top 50
          dotnet run --project AlertaDatos.Probe -- init
          dotnet run --project AlertaDatos.Probe -- scan

        Conexion:
          Define la variable ALERTA_DB_CONNECTION o pasa --connection.

        Ejemplo PowerShell:
          $env:ALERTA_DB_CONNECTION="Server=SERVIDOR;Database=BASE;Trusted_Connection=True;TrustServerCertificate=True"
          dotnet run --project AlertaDatos.Probe -- summary
        """);
}

internal sealed record Options(string Command, int Top, string? ConnectionString, bool ShowHelp)
{
    public static Options Parse(string[] args)
    {
        var command = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "help";
        var top = 50;
        string? connection = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--top" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedTop))
            {
                top = parsedTop;
                i++;
                continue;
            }

            if (args[i] == "--connection" && i + 1 < args.Length)
            {
                connection = args[i + 1];
                i++;
            }
        }

        return new Options(
            command.ToLowerInvariant(),
            Math.Clamp(top, 1, 10_000),
            connection,
            command.Equals("help", StringComparison.OrdinalIgnoreCase)
                || args.Contains("--help")
                || args.Contains("-h"));
    }
}
