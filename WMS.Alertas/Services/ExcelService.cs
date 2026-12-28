using ClosedXML.Excel;
using WMS.Alertas.Models;

namespace WMS.Alertas.Services;

public class ExcelService
{
    public byte[] GenerarExcelDetallePesoProductosPeligrosos(
        IEnumerable<ProductoPeligrosoPesoDetalle> registros)
    {
        using var workbook = new XLWorkbook();
        var hoja = workbook.Worksheets.Add("Peso acumulado");
        var encabezados = new[]
        {
            "Atributo", "Código", "Nombre", "Ubicación", "Estado",
            "Peso unitario (kg)", "Cantidad de existencias", "Peso total (kg)"
        };

        for (var columna = 0; columna < encabezados.Length; columna++)
            hoja.Cell(1, columna + 1).Value = encabezados[columna];

        var fila = 2;
        foreach (var registro in registros)
        {
            hoja.Cell(fila, 1).Value = registro.Atributo;
            hoja.Cell(fila, 2).Value = registro.Codigo;
            hoja.Cell(fila, 3).Value = registro.Nombre;
            hoja.Cell(fila, 4).Value = registro.Ubicacion;
            hoja.Cell(fila, 5).Value = registro.Estado;
            hoja.Cell(fila, 6).Value = registro.PesoUnitario;
            hoja.Cell(fila, 7).Value = registro.CantidadExistencias;
            hoja.Cell(fila, 8).Value = registro.PesoTotal;
            fila++;
        }

        hoja.Row(1).Style.Font.Bold = true;
        hoja.Column(6).Style.NumberFormat.Format = "#,##0.00";
        hoja.Column(8).Style.NumberFormat.Format = "#,##0.00";
        hoja.Columns().AdjustToContents();
        if (hoja.RangeUsed() != null) hoja.RangeUsed().SetAutoFilter();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public byte[] GenerarExcelExistenciasRevision(
        IEnumerable<ExistenciaVencidaDiagnostico> existencias)
    {
        using var workbook = new XLWorkbook();
        var hoja = workbook.Worksheets.Add("Existencias");
        var encabezados = new[]
        {
            "Estado anterior", "Código", "Producto", "Lote", "Ubicación anterior",
            "Cantidad", "Fecha de vencimiento", "Fecha de envío a revisión"
        };
        for (var columna = 0; columna < encabezados.Length; columna++)
            hoja.Cell(1, columna + 1).Value = encabezados[columna];

        var fila = 2;
        var grupos = existencias
            .GroupBy(x => new
            {
                x.Estado,
                x.ProductoCodigo,
                x.ProductoNombre,
                x.LoteCodigo,
                x.UbicacionAnterior,
                x.FechaVencimiento,
                x.FechaEnvioRevision
            })
            .OrderBy(x => x.Key.ProductoCodigo)
            .ThenBy(x => x.Key.LoteCodigo)
            .ThenBy(x => x.Key.UbicacionAnterior);

        foreach (var grupo in grupos)
        {
            hoja.Cell(fila, 1).Value = DescribirEstadoExistencia(grupo.Key.Estado);
            hoja.Cell(fila, 2).Value = grupo.Key.ProductoCodigo;
            hoja.Cell(fila, 3).Value = grupo.Key.ProductoNombre;
            hoja.Cell(fila, 4).Value = grupo.Key.LoteCodigo;
            hoja.Cell(fila, 5).Value = grupo.Key.UbicacionAnterior;
            hoja.Cell(fila, 6).Value = grupo.Count();
            hoja.Cell(fila, 7).Value = grupo.Key.FechaVencimiento;
            hoja.Cell(fila, 8).Value = grupo.Key.FechaEnvioRevision;
            fila++;
        }

        hoja.Row(1).Style.Font.Bold = true;
        hoja.Columns().AdjustToContents();
        if (hoja.RangeUsed() != null) hoja.RangeUsed().SetAutoFilter();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>Detalle de una carga de lotes RIQAS, con lo que quedó registrado en el WMS.</summary>
    public byte[] GenerarExcelLotesRiqas(IEnumerable<LoteDesignadoCargado> lotes)
    {
        using var workbook = new XLWorkbook();
        var hoja = workbook.Worksheets.Add("Lotes RIQAS");
        var encabezados = new[] { "RUT", "Cliente", "Código", "Producto", "Lote" };
        for (var columna = 0; columna < encabezados.Length; columna++)
            hoja.Cell(1, columna + 1).Value = encabezados[columna];

        var fila = 2;
        foreach (var lote in lotes
                     .OrderBy(x => x.Cliente)
                     .ThenBy(x => x.ProductoCodigo)
                     .ThenBy(x => x.Lote))
        {
            hoja.Cell(fila, 1).Value = lote.Rut;
            hoja.Cell(fila, 2).Value = lote.Cliente;
            hoja.Cell(fila, 3).Value = lote.ProductoCodigo;
            hoja.Cell(fila, 4).Value = lote.ProductoNombre;
            hoja.Cell(fila, 5).Value = lote.Lote;
            fila++;
        }

        hoja.Row(1).Style.Font.Bold = true;
        hoja.SheetView.FreezeRows(1);
        hoja.RangeUsed()?.SetAutoFilter();
        hoja.Columns().AdjustToContents();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static string DescribirEstadoExistencia(int estado) => estado switch
    {
        0 => "Recepcionado",
        1 => "Pendiente de Ingreso",
        2 => "Disponible",
        14 => "Consumiendo",
        20 => "Pre Inventario",
        22 => "Pre Inventario 2026",
        _ => "Desconocido"
    };

    public byte[] GenerarExcelPendienteIngreso(
        List<PendienteIngresoDto> resumen,
        List<PendienteIngresoDetalleDto> detalle,
        bool incluirDocumento = false)
    {
        using var workbook = new XLWorkbook();

        #region Hoja Resumen

        var wsResumen = workbook.Worksheets.Add("Resumen");

        var col = 1;

        wsResumen.Cell(1, col++).Value = "N° Ingreso";

        if (incluirDocumento)
            wsResumen.Cell(1, col++).Value = "Documento";

        wsResumen.Cell(1, col++).Value = "Código Producto";
        wsResumen.Cell(1, col++).Value = "Lote";
        wsResumen.Cell(1, col++).Value = "Fecha Creación";
        wsResumen.Cell(1, col++).Value = "Cantidad";
        wsResumen.Cell(1, col++).Value = "Estado";
        wsResumen.Cell(1, col++).Value = "Usuario Creación";
        wsResumen.Cell(1, col++).Value = "Días Sin Ingresar";

        var row = 2;

        foreach (var item in resumen)
        {
            col = 1;

            wsResumen.Cell(row, col++).Value = item.NumeroIngreso;

            if (incluirDocumento)
                wsResumen.Cell(row, col++).Value = item.Documento;

            wsResumen.Cell(row, col++).Value = item.CodigoProducto;
            wsResumen.Cell(row, col++).Value = item.Lote;
            wsResumen.Cell(row, col++).Value = item.FechaCreacion;
            wsResumen.Cell(row, col++).Value = item.CantidadExistencias;
            wsResumen.Cell(row, col++).Value = item.Estado;
            wsResumen.Cell(row, col++).Value = item.UsuarioCreacion;
            wsResumen.Cell(row, col++).Value = item.DiasSinIngresar;

            row++;
        }

        wsResumen.Row(1).Style.Font.Bold = true;
        wsResumen.Columns().AdjustToContents();

        if (wsResumen.RangeUsed() != null)
            wsResumen.RangeUsed().SetAutoFilter();

        #endregion

        #region Hoja Detalle

        var wsDetalle = workbook.Worksheets.Add("Detalle");

        col = 1;

        wsDetalle.Cell(1, col++).Value = "N° Ingreso";

        if (incluirDocumento)
            wsDetalle.Cell(1, col++).Value = "Documento";

        wsDetalle.Cell(1, col++).Value = "Código Producto";
        wsDetalle.Cell(1, col++).Value = "Lote";
        wsDetalle.Cell(1, col++).Value = "Secuencia";
        wsDetalle.Cell(1, col++).Value = "Fecha Creación";
        wsDetalle.Cell(1, col++).Value = "Estado";
        wsDetalle.Cell(1, col++).Value = "Usuario Creación";
        wsDetalle.Cell(1, col++).Value = "Días Sin Ingresar";

        row = 2;

        foreach (var item in detalle)
        {
            col = 1;

            wsDetalle.Cell(row, col++).Value = item.NumeroIngreso;

            if (incluirDocumento)
                wsDetalle.Cell(row, col++).Value = item.Documento;

            wsDetalle.Cell(row, col++).Value = item.CodigoProducto;
            wsDetalle.Cell(row, col++).Value = item.Lote;
            wsDetalle.Cell(row, col++).Value = item.Secuencia;
            wsDetalle.Cell(row, col++).Value = item.FechaCreacion;
            wsDetalle.Cell(row, col++).Value = item.Estado;
            wsDetalle.Cell(row, col++).Value = item.UsuarioCreacion;
            wsDetalle.Cell(row, col++).Value = item.DiasSinIngresar;

            row++;
        }

        wsDetalle.Row(1).Style.Font.Bold = true;
        wsDetalle.Columns().AdjustToContents();

        if (wsDetalle.RangeUsed() != null)
            wsDetalle.RangeUsed().SetAutoFilter();

        #endregion

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        return stream.ToArray();
    }
}
