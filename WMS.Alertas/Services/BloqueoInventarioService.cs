using Dapper;
using Microsoft.Data.SqlClient;

namespace WMS.Alertas.Services;

/// <summary>
/// Determina si los procesos automáticos que modifican inventario deben
/// suspenderse por un inventario anual vigente. Lo usan ControlVencimientos
/// (envío a revisión), ActualizacionProductosManager y LoteReservadoMinimo.
/// </summary>
public sealed class BloqueoInventarioService
{
    private readonly IConfiguration _configuration;

    public BloqueoInventarioService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public async Task<BloqueoInventario?> ObtenerBloqueo()
    {
        await using var connection = new SqlConnection(
            _configuration.GetConnectionString("DefaultConnection"));

        const string sql = """
            SELECT TOP (1)
                 Estado
                ,FechaInicioProgramada
            FROM dbo.INV_Inventario
            WHERE Activo = 1
              -- Solo el inventario anual, el mismo criterio de dbo.spInventarioEstadoObtener en el WMS:
              -- el de control (Tipo 2) y el simulacro (Tipo 3) no suspenden estos procesos.
              AND Tipo = 1
              AND
              (
                  Estado = 2
                  OR
                  (
                      Estado = 5
                      AND FechaInicioProgramada <= CONVERT(date, GETDATE())
                  )
              )
            ORDER BY FechaInicioProgramada DESC;
            """;

        return await connection.QuerySingleOrDefaultAsync<BloqueoInventario>(sql);
    }
}

public sealed class BloqueoInventario
{
    public int Estado { get; init; }
    public DateTime? FechaInicioProgramada { get; init; }

    public string Descripcion => Estado == 2
        ? "inventario en curso"
        : $"inventario activado desde el {FechaInicioProgramada:dd-MM-yyyy}";
}
