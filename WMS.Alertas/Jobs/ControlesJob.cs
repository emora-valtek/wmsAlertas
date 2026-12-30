using System.Net;
using System.Net.Mail;
using System.Text;
using Hangfire;
using WMS.Alertas.Global;
using WMS.Alertas.Interfaces;
using WMS.Alertas.Models;
using WMS.Alertas.Services;

namespace WMS.Alertas.Jobs;

/// <summary>
/// Correos de Lotes Controles. Los destinatarios se configuran en AlertasCorreoDestino:
/// - Solicitud nueva: a los Product Managers (ControlesSolicitud).
/// - Respuesta: a quien la pidió, siempre con copia a ControlesRespuesta.
/// - Saldo bajo (1 unidad o menos): a los Product Managers y a SAC (ControlesSaldoBajo), un correo por nota de venta.
/// </summary>
public class ControlesJob
{
    private const string DestinoSolicitud = "ControlesSolicitud";
    private const string CopiaRespuesta = "ControlesRespuesta";
    private const string DestinoSaldoBajo = "ControlesSaldoBajo";
    private const string TipoAlertaLog = "LOTES_CONTROLES";

    private readonly AlertaControlService _alertaService;
    private readonly CorreoService _correoService;
    private readonly CorreoDestinoService _correoDestinoService;
    private readonly IAlertaEjecucionLogService _logService;

    public ControlesJob(
        AlertaControlService alertaService,
        CorreoService correoService,
        CorreoDestinoService correoDestinoService,
        IAlertaEjecucionLogService logService)
    {
        _alertaService = alertaService;
        _correoService = correoService;
        _correoDestinoService = correoDestinoService;
        _logService = logService;
    }

    // El bloqueo se comparte entre el disparo inmediato y el respaldo (mismo recurso), para
    // que no envíen dos veces el mismo aviso.
    [DisableConcurrentExecution("lotes-controles", 300)]
    [AutomaticRetry(Attempts = 0)]
    public Task Ejecutar() => Procesar(0);

    /// <summary>Respaldo programado: solo avisos que el disparo inmediato no alcanzó a enviar.</summary>
    [DisableConcurrentExecution("lotes-controles", 300)]
    [AutomaticRetry(Attempts = 0)]
    public Task EjecutarRespaldo() =>
        Procesar(ConfiguracionAlertas.MinutosAntiguedadRespaldoPackingList);

    private async Task Procesar(int minutosAntiguedad)
    {
        var avisos = await _alertaService.ObtenerPendientes(minutosAntiguedad);
        if (avisos.Count == 0)
            return;

        var logId = await _logService.Iniciar(TipoAlertaLog);
        try
        {
            var enviados = 0;
            var destinatarios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var errores = new List<string>();

            // Las solicitudes y respuestas van de a una; los saldos bajos de una misma nota de venta, juntos
            var correos = avisos.GroupBy(x => x.Tipo == AvisoControl.SaldoBajo ? $"NV{x.DocumentoEgresoId}" : $"A{x.Id}");
            foreach (var correo in correos)
            {
                var detalle = correo.ToList();
                try
                {
                    destinatarios.UnionWith(await Enviar(detalle));
                }
                catch (Exception ex)
                {
                    errores.Add($"{detalle[0].Tipo} {detalle[0].SolicitudId ?? detalle[0].Id}: {ex.Message}");
                    foreach (var aviso in detalle)
                        await _alertaService.Marcar(aviso.Id, ex.Message);
                    continue;
                }

                foreach (var aviso in detalle)
                    await _alertaService.Marcar(aviso.Id);
                enviados++;
            }

            if (errores.Count > 0)
                throw new InvalidOperationException(
                    $"Se enviaron {enviados} correo(s) y fallaron {errores.Count}:{Environment.NewLine}" +
                    string.Join(Environment.NewLine, errores));

            await _logService.FinalizarOk(logId, enviados, string.Join(";", destinatarios));
        }
        catch (Exception ex)
        {
            await _logService.FinalizarError(logId, ex.ToString());
            throw;
        }
    }

    /// <summary>Envía el correo y devuelve a quiénes iba dirigido.</summary>
    private async Task<List<string>> Enviar(List<AvisoControl> avisos)
    {
        var aviso = avisos[0];
        switch (aviso.Tipo)
        {
            case AvisoControl.Solicitud:
            {
                var para = await ObtenerDestinatarios(DestinoSolicitud);
                await _correoService.EnviarCorreo(
                    para, $"WMS | Solicitud N.º {aviso.SolicitudId} de autorización de Controles", ArmarSolicitud(aviso));
                return para;
            }
            case AvisoControl.Respuesta:
            {
                // Si quien la pidió no tiene un correo válido, la respuesta llega igual a la copia
                var copia = await ObtenerDestinatarios(CopiaRespuesta);
                var para = MailAddress.TryCreate(aviso.UsuarioCorreo, out var correo)
                    ? new List<string> { correo.Address }
                    : copia;
                copia = copia.Except(para, StringComparer.OrdinalIgnoreCase).ToList();
                var resultado = Aprobada(aviso) ? "aprobada" : "rechazada";
                await _correoService.EnviarCorreo(
                    para, $"WMS | Solicitud N.º {aviso.SolicitudId} de Controles {resultado}", ArmarRespuesta(aviso), copia: copia);
                return para.Concat(copia).ToList();
            }
            case AvisoControl.SaldoBajo:
            {
                var para = await ObtenerDestinatarios(DestinoSaldoBajo);
                await _correoService.EnviarCorreo(para, "WMS | Saldo bajo de lotes Controles", ArmarSaldoBajo(avisos));
                return para;
            }
            default:
                throw new InvalidOperationException($"Tipo de aviso desconocido: {aviso.Tipo}.");
        }
    }

    private async Task<List<string>> ObtenerDestinatarios(string tipo)
    {
        var correos = (await _correoDestinoService.ObtenerCorreos(tipo))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return correos.Count > 0
            ? correos
            : throw new InvalidOperationException($"No hay destinatarios configurados para {tipo}.");
    }

    private static bool Aprobada(AvisoControl aviso) => aviso.Estado != "RECHAZADA";

    private static string ArmarSolicitud(AvisoControl a) => Plantilla(
        $"Solicitud de autorización N.º {a.SolicitudId}",
        "Se solicita autorización para asignar un producto Controles.",
        Datos(
            ("Cliente", $"{a.Cliente} ({a.Rut})"),
            ("Producto", $"{a.ProductoCodigo} - {a.ProductoNombre}"),
            ("Cantidad solicitada", a.Cantidad.ToString()),
            ("Saldo del cliente", a.Saldo.ToString()),
            ("Motivo", a.Motivo),
            ("Nota de venta", a.NotaVenta),
            ("Solicitado por", a.Usuario),
            ("Fecha", a.Fecha.ToString("dd-MM-yyyy HH:mm")),
            ("Comentario", a.Comentario)),
        "Para aprobarla o rechazarla, ingresa al WMS en Procesos &gt; Lotes Controles, pestaña Solicitudes.");

    private static string ArmarRespuesta(AvisoControl a) => Plantilla(
        Aprobada(a) ? $"Solicitud N.º {a.SolicitudId} aprobada" : $"Solicitud N.º {a.SolicitudId} rechazada",
        Aprobada(a)
            ? "El Product Manager aprobó tu solicitud de autorización."
            : "El Product Manager rechazó tu solicitud de autorización.",
        Datos(
            ("Motivo del rechazo", a.MotivoRechazo),
            ("Cliente", $"{a.Cliente} ({a.Rut})"),
            ("Producto", $"{a.ProductoCodigo} - {a.ProductoNombre}"),
            (Aprobada(a) ? "Cantidad autorizada" : "Cantidad solicitada", a.Cantidad.ToString()),
            ("Nota de venta", a.NotaVenta),
            ("Solicitado por", a.Usuario),
            ("Respondido por", a.RespondidoPor),
            ("Fecha de respuesta", a.Fecha.ToString("dd-MM-yyyy HH:mm"))),
        !Aprobada(a) ? null
            : a.PorVencer
                ? "Vuelve a ingresar la cantidad en Egreso Productos y realiza la asignación. La autorización se puede usar una sola vez."
                : "Las unidades autorizadas ya están sumadas al saldo del cliente. Vuelve a ingresar la cantidad en Egreso Productos y realiza la asignación.");

    private static string ArmarSaldoBajo(List<AvisoControl> avisos)
    {
        const string celda = "padding:7px 14px 7px 0;border-bottom:1px solid #dadce0;font-size:15px;text-align:left;";
        var a = avisos[0];
        var tabla = new StringBuilder("<table style='border-collapse:collapse;margin:0 0 18px 0;'>");
        tabla.Append($"<tr><th style='{celda}'>Código</th><th style='{celda}'>Producto</th><th style='{celda}'>Saldo</th></tr>");
        foreach (var x in avisos)
            tabla.Append($"<tr><td style='{celda}'>{Codificar(x.ProductoCodigo)}</td><td style='{celda}'>{Codificar(x.ProductoNombre)}</td><td style='{celda}'><strong>{x.Saldo}</strong></td></tr>");
        tabla.Append("</table>");

        return Plantilla(
            "Saldo bajo de lotes Controles",
            "Al cliente le queda 1 unidad o menos de los siguientes productos.",
            Datos(
                ("Cliente", $"{a.Cliente} ({a.Rut})"),
                ("Última asignación", $"Nota de venta {a.NotaVenta}, {a.Fecha:dd-MM-yyyy HH:mm}"),
                ("Asignado por", a.Usuario)) + tabla,
            "Si el cliente necesita más unidades, el Product Manager debe cargar una nueva cantidad en Lotes Controles.");
    }

    /// <summary>Los datos sin valor no se muestran.</summary>
    private static string Datos(params (string Nombre, string? Valor)[] datos) =>
        "<p style='font-size:15px;margin:0 0 18px 0;line-height:1.7;'>" +
        string.Join("<br/>", datos
            .Where(x => !string.IsNullOrWhiteSpace(x.Valor))
            .Select(x => $"<strong>{x.Nombre}:</strong> {Codificar(x.Valor)}")) +
        "</p>";

    private static string Plantilla(string titulo, string introduccion, string contenido, string? cierre)
    {
        var html = new StringBuilder();
        html.AppendLine("<div style='font-family:Arial,Helvetica,sans-serif;color:#202124;max-width:1000px;margin:0;line-height:1.45;'>");
        html.AppendLine($"<h1 style='font-size:24px;font-weight:600;margin:0 0 12px 0;'>{titulo}</h1>");
        html.AppendLine($"<p style='font-size:16px;margin:0 0 14px 0;'>{introduccion}</p>");
        html.AppendLine(contenido);
        if (cierre != null)
            html.AppendLine($"<p style='font-size:16px;margin:0;'>{cierre}</p>");
        html.AppendLine("<p style='font-size:13px;color:#5f6368;margin:26px 0 0 0;padding-top:14px;border-top:1px solid #dadce0;'>Notificación automática · WMS Valtek</p>");
        html.AppendLine("</div>");
        return html.ToString();
    }

    private static string Codificar(string? valor) => WebUtility.HtmlEncode(valor ?? string.Empty);
}
