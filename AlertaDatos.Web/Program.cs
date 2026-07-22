using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Data.SqlClient;
using System.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<AlertRepository>();

var app = builder.Build();

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        var message = feature?.Error switch
        {
            InvalidOperationException invalidOperationException => invalidOperationException.Message,
            SqlException sqlException => $"No se pudo conectar o consultar SQL Server: {sqlException.Message}",
            Exception exception => exception.Message,
            _ => "Ocurrio un error inesperado."
        };

        return Results.Problem(message, statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(context);
    });
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/dashboard", async (AlertRepository repository) =>
{
    await using var connection = await repository.OpenConnectionAsync();
    await repository.EnsureAlertSchemaAsync(connection);

    var summary = await repository.GetDashboardAsync(connection);
    return Results.Ok(summary);
});

app.MapGet("/api/alerts", async (
    AlertRepository repository,
    string? status,
    int? bodegaId,
    string? search,
    int? page,
    int? pageSize) =>
{
    await using var connection = await repository.OpenConnectionAsync();
    await repository.EnsureAlertSchemaAsync(connection);

    var result = await repository.GetAlertsAsync(
        connection,
        status,
        bodegaId,
        search,
        Math.Max(page ?? 1, 1),
        Math.Clamp(pageSize ?? 50, 10, 200));

    return Results.Ok(result);
});

app.MapGet("/api/alerts/{id:long}", async (AlertRepository repository, long id) =>
{
    await using var connection = await repository.OpenConnectionAsync();
    await repository.EnsureAlertSchemaAsync(connection);

    var alert = await repository.GetAlertAsync(connection, id);
    return alert is null ? Results.NotFound() : Results.Ok(alert);
});

app.MapPost("/api/scan", async (AlertRepository repository) =>
{
    await using var connection = await repository.OpenConnectionAsync();
    await repository.EnsureAlertSchemaAsync(connection);

    var result = await repository.RunScanAsync(connection);
    return Results.Ok(result);
});

app.MapPatch("/api/alerts/{id:long}", async (
    AlertRepository repository,
    long id,
    UpdateAlertRequest request) =>
{
    await using var connection = await repository.OpenConnectionAsync();
    await repository.EnsureAlertSchemaAsync(connection);

    var updated = await repository.UpdateAlertAsync(connection, id, request);
    return updated ? Results.NoContent() : Results.NotFound();
});

app.Run();

internal sealed class AlertRepository(IConfiguration configuration)
{
    private static readonly string[] ValidStatuses = ["Pendiente", "Revisada", "Resuelta", "Ignorada"];

    public async Task<SqlConnection> OpenConnectionAsync()
    {
        var connectionString = configuration.GetConnectionString("AlertasDb")
            ?? Environment.GetEnvironmentVariable("ALERTA_DB_CONNECTION");

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Falta ALERTA_DB_CONNECTION o ConnectionStrings:AlertasDb.");
        }

        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task EnsureAlertSchemaAsync(SqlConnection connection)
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
        command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = AlertConstants.RuleCode;
        command.Parameters.Add("@RuleName", SqlDbType.NVarChar, 200).Value = AlertConstants.RuleName;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<DashboardResponse> GetDashboardAsync(SqlConnection connection)
    {
        var totals = new StatusTotals();
        var warehouses = new List<WarehouseSummary>();
        RunSummary? lastRun = null;

        const string totalsSql = """
            SELECT
                COUNT(1) AS Total,
                SUM(CASE WHEN Status = N'Pendiente' THEN 1 ELSE 0 END) AS Pendientes,
                SUM(CASE WHEN Status = N'Revisada' THEN 1 ELSE 0 END) AS Revisadas,
                SUM(CASE WHEN Status = N'Resuelta' THEN 1 ELSE 0 END) AS Resueltas,
                SUM(CASE WHEN Status = N'Ignorada' THEN 1 ELSE 0 END) AS Ignoradas
            FROM Alertas.Alerts
            WHERE RuleCode = @RuleCode;
            """;

        await using (var command = NewCommand(totalsSql, connection))
        {
            command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = AlertConstants.RuleCode;
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                totals = new StatusTotals(
                    ReadInt(reader, "Total"),
                    ReadInt(reader, "Pendientes"),
                    ReadInt(reader, "Revisadas"),
                    ReadInt(reader, "Resueltas"),
                    ReadInt(reader, "Ignoradas"));
            }
        }

        const string warehousesSql = """
            SELECT
                BodegaId,
                Bodega,
                Region,
                COUNT(1) AS Total,
                SUM(CASE WHEN Status = N'Pendiente' THEN 1 ELSE 0 END) AS Pendientes
            FROM Alertas.Alerts
            WHERE RuleCode = @RuleCode
            GROUP BY BodegaId, Bodega, Region
            ORDER BY Total DESC, Bodega;
            """;

        await using (var command = NewCommand(warehousesSql, connection))
        {
            command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = AlertConstants.RuleCode;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                warehouses.Add(new WarehouseSummary(
                    ReadInt(reader, "BodegaId"),
                    ReadString(reader, "Bodega"),
                    ReadString(reader, "Region"),
                    ReadInt(reader, "Total"),
                    ReadInt(reader, "Pendientes")));
            }
        }

        const string lastRunSql = """
            SELECT TOP (1)
                Id,
                StartedAt,
                FinishedAt,
                DetectedCount,
                NewCount,
                ExistingCount,
                Status
            FROM Alertas.AlertRuns
            WHERE RuleCode = @RuleCode
            ORDER BY Id DESC;
            """;

        await using (var command = NewCommand(lastRunSql, connection))
        {
            command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = AlertConstants.RuleCode;
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                lastRun = ReadRunSummary(reader);
            }
        }

        return new DashboardResponse(totals, warehouses, lastRun);
    }

    public async Task<PagedAlertsResponse> GetAlertsAsync(
        SqlConnection connection,
        string? status,
        int? bodegaId,
        string? search,
        int page,
        int pageSize)
    {
        var where = "WHERE RuleCode = @RuleCode";
        if (!string.IsNullOrWhiteSpace(status) && ValidStatuses.Contains(status))
        {
            where += " AND Status = @Status";
        }

        if (bodegaId is not null)
        {
            where += " AND BodegaId = @BodegaId";
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            where += """
                 AND
                (
                    CodigoBarra LIKE @Search
                    OR Nombre LIKE @Search
                    OR Referencia LIKE @Search
                    OR Tiendas LIKE @Search
                    OR Bodega LIKE @Search
                )
                """;
        }

        var offset = (page - 1) * pageSize;
        var items = new List<AlertListItem>();
        var total = 0;

        await using (var command = NewCommand($"SELECT COUNT(1) FROM Alertas.Alerts {where};", connection))
        {
            AddAlertFilterParameters(command, status, bodegaId, search);
            total = Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        var sql = $"""
            SELECT
                Id,
                DimIdInventario,
                CodigoBarra,
                Nombre,
                Referencia,
                Tiendas,
                BodegaId,
                Bodega,
                Region,
                Status,
                FirstDetectedAt,
                LastDetectedAt,
                ResolvedAt
            FROM Alertas.Alerts
            {where}
            ORDER BY
                CASE Status
                    WHEN N'Pendiente' THEN 0
                    WHEN N'Revisada' THEN 1
                    WHEN N'Ignorada' THEN 2
                    WHEN N'Resuelta' THEN 3
                    ELSE 4
                END,
                LastDetectedAt DESC,
                Id DESC
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;

        await using (var command = NewCommand(sql, connection))
        {
            AddAlertFilterParameters(command, status, bodegaId, search);
            command.Parameters.Add("@Offset", SqlDbType.Int).Value = offset;
            command.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                items.Add(new AlertListItem(
                    ReadLong(reader, "Id"),
                    ReadInt(reader, "DimIdInventario"),
                    ReadString(reader, "CodigoBarra"),
                    ReadString(reader, "Nombre"),
                    ReadString(reader, "Referencia"),
                    ReadString(reader, "Tiendas"),
                    ReadInt(reader, "BodegaId"),
                    ReadString(reader, "Bodega"),
                    ReadString(reader, "Region"),
                    ReadString(reader, "Status"),
                    ReadDateTime(reader, "FirstDetectedAt"),
                    ReadDateTime(reader, "LastDetectedAt"),
                    ReadNullableDateTime(reader, "ResolvedAt")));
            }
        }

        return new PagedAlertsResponse(items, total, page, pageSize);
    }

    public async Task<AlertDetail?> GetAlertAsync(SqlConnection connection, long id)
    {
        const string sql = """
            SELECT
                Id,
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
                Region,
                Status,
                FirstDetectedAt,
                LastDetectedAt,
                ResolvedAt,
                Notes
            FROM Alertas.Alerts
            WHERE Id = @Id;
            """;

        await using var command = NewCommand(sql, connection);
        command.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new AlertDetail(
            ReadLong(reader, "Id"),
            ReadString(reader, "RuleCode"),
            ReadLong(reader, "FirstRunId"),
            ReadLong(reader, "LastRunId"),
            ReadInt(reader, "DimIdInventario"),
            ReadString(reader, "CodigoBarra"),
            ReadString(reader, "Nombre"),
            ReadString(reader, "Referencia"),
            ReadString(reader, "Tiendas"),
            ReadInt(reader, "BodegaId"),
            ReadString(reader, "Bodega"),
            ReadString(reader, "Region"),
            ReadString(reader, "Status"),
            ReadDateTime(reader, "FirstDetectedAt"),
            ReadDateTime(reader, "LastDetectedAt"),
            ReadNullableDateTime(reader, "ResolvedAt"),
            ReadString(reader, "Notes"));
    }

    public async Task<ScanResponse> RunScanAsync(SqlConnection connection)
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
        command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = AlertConstants.RuleCode;

        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();

        return new ScanResponse(
            ReadLong(reader, "RunId"),
            ReadInt(reader, "DetectedCount"),
            ReadInt(reader, "NewCount"),
            ReadInt(reader, "ExistingCount"));
    }

    public async Task<bool> UpdateAlertAsync(SqlConnection connection, long id, UpdateAlertRequest request)
    {
        var status = string.IsNullOrWhiteSpace(request.Status) ? null : request.Status.Trim();
        if (status is not null && !ValidStatuses.Contains(status))
        {
            throw new InvalidOperationException("Estado invalido.");
        }

        const string sql = """
            UPDATE Alertas.Alerts
            SET
                Status = COALESCE(@Status, Status),
                Notes = @Notes,
                ResolvedAt =
                    CASE
                        WHEN @Status = N'Resuelta' THEN COALESCE(ResolvedAt, SYSDATETIME())
                        WHEN @Status IS NOT NULL AND @Status <> N'Resuelta' THEN NULL
                        ELSE ResolvedAt
                    END
            WHERE Id = @Id;

            SELECT @@ROWCOUNT;
            """;

        await using var command = NewCommand(sql, connection);
        command.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = (object?)status ?? DBNull.Value;
        command.Parameters.Add("@Notes", SqlDbType.NVarChar, 1000).Value = (object?)request.Notes ?? DBNull.Value;

        return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
    }

    private static void AddAlertFilterParameters(SqlCommand command, string? status, int? bodegaId, string? search)
    {
        command.Parameters.Add("@RuleCode", SqlDbType.NVarChar, 80).Value = AlertConstants.RuleCode;

        if (!string.IsNullOrWhiteSpace(status) && ValidStatuses.Contains(status))
        {
            command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = status;
        }

        if (bodegaId is not null)
        {
            command.Parameters.Add("@BodegaId", SqlDbType.Int).Value = bodegaId.Value;
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            command.Parameters.Add("@Search", SqlDbType.NVarChar, 300).Value = $"%{search.Trim()}%";
        }
    }

    private static SqlCommand NewCommand(string sql, SqlConnection connection)
    {
        return new SqlCommand(sql, connection)
        {
            CommandTimeout = 300
        };
    }

    private static RunSummary ReadRunSummary(SqlDataReader reader)
    {
        return new RunSummary(
            ReadLong(reader, "Id"),
            ReadDateTime(reader, "StartedAt"),
            ReadNullableDateTime(reader, "FinishedAt"),
            ReadInt(reader, "DetectedCount"),
            ReadInt(reader, "NewCount"),
            ReadInt(reader, "ExistingCount"),
            ReadString(reader, "Status"));
    }

    private static int ReadInt(SqlDataReader reader, string name)
    {
        var value = reader[name];
        return value == DBNull.Value ? 0 : Convert.ToInt32(value);
    }

    private static long ReadLong(SqlDataReader reader, string name)
    {
        var value = reader[name];
        return value == DBNull.Value ? 0L : Convert.ToInt64(value);
    }

    private static string ReadString(SqlDataReader reader, string name)
    {
        var value = reader[name];
        return value == DBNull.Value ? string.Empty : Convert.ToString(value) ?? string.Empty;
    }

    private static DateTime ReadDateTime(SqlDataReader reader, string name)
    {
        return Convert.ToDateTime(reader[name]);
    }

    private static DateTime? ReadNullableDateTime(SqlDataReader reader, string name)
    {
        var value = reader[name];
        return value == DBNull.Value ? null : Convert.ToDateTime(value);
    }
}

internal sealed record DashboardResponse(StatusTotals Totals, IReadOnlyList<WarehouseSummary> Warehouses, RunSummary? LastRun);
internal sealed record StatusTotals(int Total = 0, int Pendientes = 0, int Revisadas = 0, int Resueltas = 0, int Ignoradas = 0);
internal sealed record WarehouseSummary(int BodegaId, string Bodega, string Region, int Total, int Pendientes);
internal sealed record RunSummary(long Id, DateTime StartedAt, DateTime? FinishedAt, int DetectedCount, int NewCount, int ExistingCount, string Status);
internal sealed record PagedAlertsResponse(IReadOnlyList<AlertListItem> Items, int Total, int Page, int PageSize);
internal sealed record AlertListItem(long Id, int DimIdInventario, string CodigoBarra, string Nombre, string Referencia, string Tiendas, int BodegaId, string Bodega, string Region, string Status, DateTime FirstDetectedAt, DateTime LastDetectedAt, DateTime? ResolvedAt);
internal sealed record AlertDetail(long Id, string RuleCode, long FirstRunId, long LastRunId, int DimIdInventario, string CodigoBarra, string Nombre, string Referencia, string Tiendas, int BodegaId, string Bodega, string Region, string Status, DateTime FirstDetectedAt, DateTime LastDetectedAt, DateTime? ResolvedAt, string Notes);
internal sealed record ScanResponse(long RunId, int DetectedCount, int NewCount, int ExistingCount);
internal sealed record UpdateAlertRequest(string? Status, string? Notes);

internal static class AlertConstants
{
    public const string RuleCode = "INV_EXISTENCIA_TIENDA_SIN_BODEGA";
    public const string RuleName = "Producto con existencia en tienda sin registro en ninguna bodega";
}
