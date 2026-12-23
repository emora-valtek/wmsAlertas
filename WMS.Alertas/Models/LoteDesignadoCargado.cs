namespace WMS.Alertas.Models;

/// <summary>Lote incluido en una carga de lotes designados que aún no se avisa por correo.</summary>
public class LoteDesignadoCargado
{
    public int CargaId { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public DateTime FechaCarga { get; set; }
    public string CargadoPor { get; set; } = string.Empty;
    public string Rut { get; set; } = string.Empty;
    public string Cliente { get; set; } = string.Empty;
    public string ProductoCodigo { get; set; } = string.Empty;
    public string ProductoNombre { get; set; } = string.Empty;
    public string Lote { get; set; } = string.Empty;
}
