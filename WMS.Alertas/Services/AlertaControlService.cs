using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.Alertas.Models;

namespace WMS.Alertas.Services;

/// <summary>Consulta los correos de Lotes Controles por enviar y registra el resultado de cada uno.</summary>
public class AlertaControlService
{
    private readonly IConfiguration _configuration;

    public AlertaControlService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public async Task<List<AvisoControl>> ObtenerPendientes(int minutosAntiguedad)
    {
        using var connection = CrearConexion();
        var avisos = await connection.QueryAsync<AvisoControl>(
            "dbo.spAlertaControlObtener",
            new { MinutosAntiguedad = minutosAntiguedad },
            commandType: CommandType.StoredProcedure);
        return avisos.ToList();
    }

    /// <summary>Sin error queda enviado; con error sigue pendiente para el próximo intento.</summary>
    public async Task Marcar(int id, string? error = null)
    {
        using var connection = CrearConexion();
        await connection.ExecuteAsync(
            "dbo.spAlertaControlMarcar",
            new { Id = id, Error = error?.Length > 500 ? error[..500] : error },
            commandType: CommandType.StoredProcedure);
    }

    private SqlConnection CrearConexion() =>
        new(_configuration.GetConnectionString("DefaultConnection"));
}
