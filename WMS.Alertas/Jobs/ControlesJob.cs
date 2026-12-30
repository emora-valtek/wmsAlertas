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
    private readonly string? _urlWms;

    public ControlesJob(
        AlertaControlService alertaService,
        CorreoService correoService,
        CorreoDestinoService correoDestinoService,
        IAlertaEjecucionLogService logService,
        IConfiguration configuracion)
    {
        _alertaService = alertaService;
        _correoService = correoService;
        _correoDestinoService = correoDestinoService;
        _logService = logService;
        _urlWms = configuracion["Alertas:UrlWms"]?.TrimEnd('/');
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

    private string ArmarSolicitud(AvisoControl a) => Plantilla(
        $"Solicitud de autorización N.º {a.SolicitudId}",
        ("Pendiente de autorización", "#fbe4d5", "#a33b0b"),
        a.PorVencer
            ? "Se requiere tu autorización para asignar un lote de controles que vence en menos de 15 días."
            : "Se requiere tu autorización para asignar una cantidad de controles superior al saldo disponible del cliente.",
        ClienteYProducto(a) +
        // Si supera el saldo, a.Cantidad es solo lo que falta: se muestra el total y, debajo, lo adicional
        Cifras(("Saldo disponible", a.Saldo), ("Cantidad solicitada", a.PorVencer ? a.Cantidad : a.Saldo + a.Cantidad)) +
        (a.PorVencer ? "" : Filas(("Cantidad adicional requerida", Unidades(a.Cantidad)))) +
        Filas(
            ("Nota de venta", a.NotaVenta),
            ("Solicitado por", a.Usuario),
            ("Fecha de solicitud", a.Fecha.ToString("dd-MM-yyyy HH:mm")),
            ("Comentario", a.Comentario)) +
        "<p style='font-size:15px;font-weight:bold;margin:20px 0 8px 0;'>¿Cómo gestionar esta solicitud?</p>" +
        "<p style='font-size:15px;margin:0 0 14px 0;'>Ingresa al WMS para revisar, aprobar o rechazar la solicitud.</p>" +
        Boton("Gestionar solicitud", $"/sac/controles?solicitud={a.SolicitudId}") +
        "<p style='font-size:13px;color:#5f6368;margin:12px 0 0 0;'>También la encuentras en Procesos &gt; Lotes Controles, pestaña Solicitudes.</p>");

    private static string ArmarRespuesta(AvisoControl a) => Plantilla(
        $"Solicitud de autorización N.º {a.SolicitudId}",
        Aprobada(a) ? ("Aprobada", "#dff3e4", "#1e6b34") : ("Rechazada", "#fbdcdc", "#a4262c"),
        Aprobada(a)
            ? "El Product Manager aprobó tu solicitud de autorización."
            : "El Product Manager rechazó tu solicitud de autorización.",
        ClienteYProducto(a) +
        Cifras(((Aprobada(a) ? "Cantidad autorizada" : a.PorVencer ? "Cantidad solicitada" : "Cantidad adicional solicitada"), a.Cantidad)) +
        Filas(
            ("Motivo del rechazo", a.MotivoRechazo),
            ("Nota de venta", a.NotaVenta),
            ("Solicitado por", a.Usuario),
            ("Respondido por", a.RespondidoPor),
            ("Fecha de respuesta", a.Fecha.ToString("dd-MM-yyyy HH:mm"))) +
        (!Aprobada(a) ? ""
            : "<p style='font-size:15px;margin:18px 0 0 0;'>" +
              (a.PorVencer
                ? "Vuelve a ingresar la cantidad en Egreso Productos y realiza la asignación. La autorización se puede usar una sola vez."
                : "Las unidades autorizadas ya están sumadas al saldo del cliente. Vuelve a ingresar la cantidad en Egreso Productos y realiza la asignación.") +
              "</p>"));

    private static string ArmarSaldoBajo(List<AvisoControl> avisos)
    {
        const string celda = "padding:8px 12px;border-bottom:1px solid #dadce0;font-size:15px;text-align:left;";
        var a = avisos[0];
        var tabla = new StringBuilder("<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;margin:0 0 14px 0;'>");
        tabla.Append($"<tr><th style='{celda}color:#5f6368;'>Código</th><th style='{celda}color:#5f6368;'>Producto</th><th style='{celda}color:#5f6368;'>Saldo</th></tr>");
        foreach (var x in avisos)
            tabla.Append($"<tr><td style='{celda}'>{Codificar(x.ProductoCodigo)}</td><td style='{celda}'>{Codificar(x.ProductoNombre)}</td><td style='{celda}'><strong>{x.Saldo}</strong></td></tr>");
        tabla.Append("</table>");

        return Plantilla(
            "Saldo bajo de lotes Controles",
            ("Saldo bajo", "#fff1d6", "#7a5200"),
            "Al cliente le queda 1 unidad o menos de los siguientes productos.",
            Dato("Cliente", a.Cliente, $"RUT: {a.Rut}") + tabla +
            Filas(
                ("Última asignación", $"Nota de venta {a.NotaVenta}, {a.Fecha:dd-MM-yyyy HH:mm}"),
                ("Asignado por", a.Usuario)) +
            "<p style='font-size:15px;margin:18px 0 0 0;'>Si el cliente necesita más unidades, el Product Manager debe cargar una nueva cantidad en Lotes Controles.</p>");
    }

    // Diseño de Elena (30-12-2026). Con tablas y estilos en línea: Outlook no admite otra cosa.

    private static string Unidades(int cantidad) => cantidad == 1 ? "1 unidad" : $"{cantidad} unidades";

    private static string ClienteYProducto(AvisoControl a) =>
        Dato("Cliente", a.Cliente, $"RUT: {a.Rut}") +
        Dato("Producto", $"{a.ProductoCodigo} - {a.ProductoNombre}", null);

    private static string Dato(string nombre, string? valor, string? detalle) =>
        "<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;'><tr>" +
        "<td style='padding:0 0 10px 0;border-bottom:1px solid #dadce0;'>" +
        $"<div style='font-size:13px;color:#5f6368;'>{nombre}</div>" +
        $"<div style='font-size:16px;font-weight:bold;'>{Codificar(valor)}</div>" +
        (detalle == null ? "" : $"<div style='font-size:13px;color:#5f6368;'>{Codificar(detalle)}</div>") +
        "</td></tr><tr><td height='10' style='height:10px;font-size:0;line-height:0;'>&nbsp;</td></tr></table>";

    /// <summary>Recuadros con la cantidad en grande. El último va destacado.</summary>
    private static string Cifras(params (string Nombre, int Cantidad)[] cifras)
    {
        var html = new StringBuilder("<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:separate;margin:4px 0 10px 0;'><tr>");
        for (var i = 0; i < cifras.Length; i++)
        {
            var destacada = i == cifras.Length - 1;
            if (i > 0)
                html.Append("<td width='4%' style='width:4%;font-size:0;line-height:0;'><div style='width:16px;'>&nbsp;</div></td>");   // sin el div, el correo la reduce a cero
            html.Append($"<td width='{(100 - 4 * (cifras.Length - 1)) / cifras.Length}%' bgcolor='{(destacada ? "#fff1d6" : "#ffffff")}' style='padding:10px 14px;border:1px solid {(destacada ? "#fff1d6" : "#dadce0")};border-radius:6px;color:{(destacada ? "#7a5200" : "#202124")};'>");
            html.Append($"<div style='font-size:13px;'>{cifras[i].Nombre}</div>");
            html.Append($"<div style='font-size:24px;font-weight:bold;line-height:1.3;'>{cifras[i].Cantidad}</div>");
            html.Append($"<div style='font-size:13px;'>{(cifras[i].Cantidad == 1 ? "unidad" : "unidades")}</div></td>");
        }
        return html.Append("</tr></table>").ToString();
    }

    /// <summary>Nombre a la izquierda y valor a la derecha. Los datos sin valor no se muestran.</summary>
    private static string Filas(params (string Nombre, string? Valor)[] filas) =>
        "<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:collapse;border-bottom:1px solid #dadce0;margin:0 0 8px 0;'>" +
        string.Concat(filas
            .Where(x => !string.IsNullOrWhiteSpace(x.Valor))
            .Select(x => $"<tr><td valign='top' style='padding:5px 12px 5px 0;font-size:15px;color:#5f6368;white-space:nowrap;'>{x.Nombre}</td>" +
                         $"<td align='right' valign='top' style='padding:5px 0;font-size:15px;font-weight:bold;'>{Codificar(x.Valor)}</td></tr>")) +
        "<tr><td colspan='2' height='4' style='height:4px;font-size:0;line-height:0;'>&nbsp;</td></tr></table>";

    /// <summary>Sin Alertas:UrlWms configurada el botón no se muestra; el correo indica igual dónde entrar.</summary>
    private string Boton(string texto, string ruta) => string.IsNullOrWhiteSpace(_urlWms) ? "" :
        "<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:separate;'><tr>" +
        "<td align='center' bgcolor='#2467ad' style='border-radius:6px;padding:13px 16px;'>" +
        $"<a href='{Codificar(_urlWms + ruta)}' target='_blank' style='display:block;color:#ffffff;font-size:15px;font-weight:bold;text-decoration:none;'>{texto}</a>" +
        "</td></tr></table>";

    private static string Plantilla(string titulo, (string Texto, string Fondo, string Color) estado, string introduccion, string contenido) =>
        "<table width='760' cellpadding='0' cellspacing='0' style='width:100%;max-width:760px;border-collapse:separate;border:1px solid #dadce0;border-radius:8px;font-family:\"Segoe UI\",Arial,Helvetica,sans-serif;color:#202124;line-height:1.45;'>" +
        "<tr><td style='padding:18px;'>" +
        "<table width='100%' cellpadding='0' cellspacing='0' style='border-collapse:separate;'><tr>" +
        "<td style='font-size:14px;font-weight:bold;color:#5f6368;'>WMS Valtek | Controles</td>" +
        $"<td align='right'><span style='display:inline-block;background-color:{estado.Fondo};color:{estado.Color};font-size:12px;font-weight:bold;padding:3px 9px;border-radius:10px;white-space:nowrap;'>{estado.Texto}</span></td>" +
        "</tr></table>" +
        $"<h1 style='font-size:20px;font-weight:bold;margin:14px 0 8px 0;'>{titulo}</h1>" +
        $"<p style='font-size:15px;margin:0 0 18px 0;'>{introduccion}</p>" +
        contenido +
        "<p style='font-size:12px;color:#5f6368;margin:22px 0 0 0;padding-top:12px;border-top:1px solid #dadce0;'>Notificación automática · WMS Valtek</p>" +
        "</td></tr></table>";

    private static string Codificar(string? valor) => WebUtility.HtmlEncode(valor ?? string.Empty);
}
