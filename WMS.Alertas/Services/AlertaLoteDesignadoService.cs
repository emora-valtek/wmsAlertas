using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Alertas.Models;

namespace WMS.Alertas.Services;

/// <summary>
/// Consulta las cargas de lotes designados (Lotes RIQAS) sin aviso y registra el
/// resultado del correo de cada una.
/// </summary>
public class AlertaLoteDesignadoService
{
    private readonly IConfiguration _configuration;

    public AlertaLoteDesignadoService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public async Task<List<LoteDesignadoCargado>> ObtenerPendientes(int minutosAntiguedad)
    {
        using var connection = CrearConexion();
        var lotes = await connection.QueryAsync<LoteDesignadoCargado>(
            "dbo.spAlertaLoteDesignadoObtener",
            new { MinutosAntiguedad = minutosAntiguedad },
            commandType: CommandType.StoredProcedure);
        return lotes.ToList();
    }

    /// <summary>Sin error queda avisada; con error sigue pendiente para el próximo intento.</summary>
    public async Task Marcar(int cargaId, string? error = null)
    {
        using var connection = CrearConexion();
        await connection.ExecuteAsync(
            "dbo.spAlertaLoteDesignadoMarcar",
            new { CargaId = cargaId, Error = error?.Length > 500 ? error[..500] : error },
            commandType: CommandType.StoredProcedure);
    }

    private SqlConnection CrearConexion() =>
        new(_configuration.GetConnectionString("DefaultConnection"));
}
