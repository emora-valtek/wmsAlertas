using System.Net;
using System.Text;
using Hangfire;
using WMS.Alertas.Global;
using WMS.Alertas.Interfaces;
using WMS.Alertas.Models;
using WMS.Alertas.Services;

namespace WMS.Alertas.Jobs;

/// <summary>
/// Avisa por correo cada planilla de lotes RIQAS cargada en el WMS: un correo por carga,
/// a los Product Managers que cargan y a SAC (AlertasCorreoDestino, tipo LotesRiqas).
/// El correo trae un resumen y el detalle va siempre en un Excel adjunto, armado con lo que quedó registrado.
/// </summary>
public class LoteDesignadoJob
{
    private const string TipoRiqas = "RIQAS";
    private const string TipoDestinatario = "LotesRiqas";
    private const string TipoAlertaLog = "LOTES_RIQAS";

    private readonly AlertaLoteDesignadoService _alertaService;
    private readonly CorreoService _correoService;
    private readonly CorreoDestinoService _correoDestinoService;
    private readonly ExcelService _excelService;
    private readonly IAlertaEjecucionLogService _logService;

    public LoteDesignadoJob(
        AlertaLoteDesignadoService alertaService,
        CorreoService correoService,
        CorreoDestinoService correoDestinoService,
        ExcelService excelService,
        IAlertaEjecucionLogService logService)
    {
        _alertaService = alertaService;
        _correoService = correoService;
        _correoDestinoService = correoDestinoService;
        _excelService = excelService;
        _logService = logService;
    }

    // El bloqueo se comparte entre el disparo inmediato y el respaldo (mismo recurso), para
    // que no envíen dos veces la misma carga.
    [DisableConcurrentExecution("lotes-designados", 300)]
    [AutomaticRetry(Attempts = 0)]
    public Task Ejecutar() => Procesar(0);

    /// <summary>Respaldo programado: solo cargas que el disparo inmediato no alcanzó a avisar.</summary>
    [DisableConcurrentExecution("lotes-designados", 300)]
    [AutomaticRetry(Attempts = 0)]
    public Task EjecutarRespaldo() =>
        Procesar(ConfiguracionAlertas.MinutosAntiguedadRespaldoPackingList);

    private async Task Procesar(int minutosAntiguedad)
    {
        var lotes = (await _alertaService.ObtenerPendientes(minutosAntiguedad))
            .Where(x => x.Tipo == TipoRiqas)
            .ToList();
        if (lotes.Count == 0)
            return;

        var logId = await _logService.Iniciar(TipoAlertaLog);
        try
        {
            var destinatarios = (await _correoDestinoService.ObtenerCorreos(TipoDestinatario))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (destinatarios.Count == 0)
                throw new InvalidOperationException(
                    $"No hay destinatarios configurados para {TipoDestinatario}.");

            var enviadas = 0;
            var errores = new List<string>();
            foreach (var carga in lotes.GroupBy(x => x.CargaId))
            {
                try
                {
                    var detalle = carga.ToList();
                    await _correoService.EnviarCorreo(
                        destinatarios,
                        "WMS | Actualización de lotes RIQAS",
                        ArmarHtml(detalle),
                        _excelService.GenerarExcelLotesRiqas(detalle),
                        $"Lotes_RIQAS_{detalle[0].FechaCarga:yyyyMMdd_HHmm}.xlsx");
                }
                catch (Exception ex)
                {
                    errores.Add($"Carga {carga.Key}: {ex.Message}");
                    await _alertaService.Marcar(carga.Key, ex.Message);
                    continue;
                }

                await _alertaService.Marcar(carga.Key);
                enviadas++;
            }

            if (errores.Count > 0)
                throw new InvalidOperationException(
                    $"Se avisaron {enviadas} carga(s) y fallaron {errores.Count}:{Environment.NewLine}" +
                    string.Join(Environment.NewLine, errores));

            await _logService.FinalizarOk(logId, enviadas, string.Join(";", destinatarios));
        }
        catch (Exception ex)
        {
            await _logService.FinalizarError(logId, ex.ToString());
            throw;
        }
    }

    private static string ArmarHtml(List<LoteDesignadoCargado> lotes)
    {
        var carga = lotes[0];
        var html = new StringBuilder();
        html.AppendLine("<div style='font-family:Arial,Helvetica,sans-serif;color:#202124;max-width:1000px;margin:0 auto;line-height:1.45;'>");
        html.AppendLine("<h1 style='font-size:24px;font-weight:600;margin:0 0 12px 0;'>Lotes RIQAS actualizados</h1>");
        html.AppendLine("<p style='font-size:16px;margin:0 0 12px 0;'>Se han registrado los lotes RIQAS correspondientes a los clientes indicados en el archivo adjunto.</p>");
        html.AppendLine("<p style='font-size:16px;margin:0 0 14px 0;'>El WMS seleccionará automáticamente el lote correspondiente durante la asignación de productos en la nota de venta.</p>");
        // Quién cargó y cuándo van aparte del texto, para ubicarlos fácilmente
        html.AppendLine($"<p style='font-size:15px;margin:0 0 18px 0;line-height:1.6;'><strong>Registrado por:</strong> {Codificar(carga.CargadoPor)}<br/><strong>Fecha de carga:</strong> {carga.FechaCarga:dd-MM-yyyy HH:mm}</p>");
        html.AppendLine("<table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;margin:0 0 18px 0;'><tr>");
        foreach (var (cantidad, titulo) in new[]
                 {
                     (lotes.Select(x => x.Rut).Distinct().Count(), "Clientes"),
                     (lotes.Count, "Registros procesados")
                 })
            html.AppendLine($"<td width='50%' style='padding:8px 0;'><div style='font-size:26px;font-weight:600;'>{cantidad}</div><div style='font-size:14px;color:#5f6368;'>{titulo}</div></td>");
        html.AppendLine("</tr></table>");
        html.AppendLine("<p style='font-size:16px;margin:0;'>Se adjunta el detalle de los lotes registrados en esta carga.</p>");
        html.AppendLine("<p style='font-size:13px;color:#5f6368;margin:26px 0 0 0;padding-top:14px;border-top:1px solid #dadce0;'>Notificación automática · WMS Valtek</p>");
        html.AppendLine("</div>");
        return html.ToString();
    }

    private static string Codificar(string? valor) => WebUtility.HtmlEncode(valor ?? string.Empty);
}
