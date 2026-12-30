namespace WMS.Alertas.Models;

/// <summary>Correo de Lotes Controles por enviar: solicitud nueva, respuesta de una solicitud o saldo bajo.</summary>
public class AvisoControl
{
    public const string Solicitud = "SOLICITUD";
    public const string Respuesta = "RESPUESTA";
    public const string SaldoBajo = "SALDO";

    public int Id { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public DateTime Fecha { get; set; }
    public int? SolicitudId { get; set; }
    public string? Estado { get; set; }
    public int? DocumentoEgresoId { get; set; }
    public string? NotaVenta { get; set; }
    public string? Rut { get; set; }
    public string? Cliente { get; set; }
    public string? ProductoCodigo { get; set; }
    public string? ProductoNombre { get; set; }
    public int Cantidad { get; set; }
    public int Saldo { get; set; }
    public bool SuperaSaldo { get; set; }
    public bool PorVencer { get; set; }
    public string? Comentario { get; set; }

    /// <summary>Quien pidió la autorización o, en saldo bajo, quien hizo la asignación.</summary>
    public string? Usuario { get; set; }
    public string? UsuarioCorreo { get; set; }
    public string? RespondidoPor { get; set; }
    public string? MotivoRechazo { get; set; }

    /// <summary>Solo si PorVencer: lote que vence en menos de 15 días (o varios, separados por coma) y el vencimiento más próximo.</summary>
    public string? LotePorVencer { get; set; }
    public DateTime? LoteVencimiento { get; set; }

    public string Motivo => SuperaSaldo && PorVencer
        ? "Supera el saldo y el lote vence en menos de 15 días"
        : PorVencer ? "El lote vence en menos de 15 días" : "Supera el saldo del cliente";
}
