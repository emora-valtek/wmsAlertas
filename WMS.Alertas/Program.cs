using Hangfire;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using WMS.Alertas.Filters;
using WMS.Alertas.Global;
using WMS.Alertas.Health;
using WMS.Alertas.Interfaces;
using WMS.Alertas.Jobs;
using WMS.Alertas.Security;
using WMS.Alertas.Services;

var builder = WebApplication.CreateBuilder(args);

var esProduccion = builder.Environment.IsProduction();
var modoConfigurado = builder.Configuration["Alertas:Modo"];

if (!Enum.TryParse<ModoEjecucionAlertas>(
        modoConfigurado,
        ignoreCase: true,
        out var modoEjecucion))
{
    throw new InvalidOperationException(
        "Alertas__Modo debe ser Deshabilitado, Manual o Automatico.");
}

if (!esProduccion && modoEjecucion == ModoEjecucionAlertas.Automatico)
{
    throw new InvalidOperationException(
        "La programación automática de alertas solo puede habilitarse en producción.");
}

var correoPruebas =
    builder.Configuration["Alertas:CorreoPruebas"]?.Trim();
var usarCorreoPruebas =
    builder.Configuration.GetValue<bool>("Alertas:UsarCorreoPruebas");

if (modoEjecucion != ModoEjecucionAlertas.Deshabilitado &&
    !esProduccion &&
    usarCorreoPruebas &&
    string.IsNullOrWhiteSpace(correoPruebas))
{
    throw new InvalidOperationException(
        "Para habilitar alertas fuera de producción se debe configurar " +
        "Alertas__CorreoPruebas.");
}

if (modoEjecucion != ModoEjecucionAlertas.Deshabilitado &&
    !esProduccion &&
    usarCorreoPruebas)
{
    try
    {
        _ = new System.Net.Mail.MailAddress(correoPruebas!);
    }
    catch (FormatException ex)
    {
        throw new InvalidOperationException(
            "Alertas__CorreoPruebas no contiene una dirección válida.",
            ex);
    }
}

var configuracionEjecucion = new ConfiguracionEjecucionAlertas(
    modoEjecucion,
    esProduccion,
    builder.Environment.EnvironmentName,
    correoPruebas,
    usarCorreoPruebas);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSingleton(configuracionEjecucion);

builder.Services.AddScoped<NodoEmailService>();
builder.Services.AddScoped<ExcelService>();
builder.Services.AddScoped<AlertaPendienteIngreso_PpropiaService>();
builder.Services.AddScoped<AlertaPendienteIngreso_MercaderiaService>();
builder.Services.AddScoped<AlertaPendienteIngreso_TodosService>();
builder.Services.AddScoped<AlertaStockAsignadoSinPLService>();
builder.Services.AddScoped<AlertaPackingListService>();
builder.Services.AddScoped<AlertaLoteDesignadoService>();
builder.Services.AddScoped<AlertaControlService>();
builder.Services.AddScoped<AlertaLoteReservadoMinimoService>();
builder.Services.AddScoped<AlertaPackingListPendienteService>();
builder.Services.AddScoped<AlertaProductoPeligrosoPesoService>();
builder.Services.AddScoped<ControlVencimientosService>();
builder.Services.AddScoped<ActualizacionProductosManagerService>();
builder.Services.AddScoped<BloqueoInventarioService>();
builder.Services.AddScoped<CorreoService>();
builder.Services.AddScoped<PendientesIngreso_PpropiaJob>();
builder.Services.AddScoped<PendientesIngreso_MercaderiaJob>();
builder.Services.AddScoped<PendientesIngreso_TodosJob>();
builder.Services.AddScoped<StockAsignadoSinPLJob>();
builder.Services.AddScoped<PackingListModificadoJob>();
builder.Services.AddScoped<LoteDesignadoJob>();
builder.Services.AddScoped<ControlesJob>();
builder.Services.AddScoped<LoteReservadoMinimoJob>();
builder.Services.AddScoped<PackingListPendienteJob>();
builder.Services.AddScoped<ProductoPeligrosoPesoJob>();
builder.Services.AddScoped<ControlVencimientosJob>();
builder.Services.AddScoped<ActualizacionProductosManagerJob>();
builder.Services.AddScoped<CorreoDestinoService>();
builder.Services.AddScoped<IAlertaEjecucionLogService, LogService>();
builder.Services.AddScoped<NotificacionErrorService>();
builder.Services.AddSingleton<ApiKeyEndpointFilter>();
builder.Services.AddSingleton<JobFailureNotificationFilter>();
builder.Services.Configure<ApiSecurityOptions>(
    builder.Configuration.GetSection(ApiSecurityOptions.SectionName));
builder.Services.AddHealthChecks()
    .AddCheck<WmsAlertasHealthCheck>("wms_alertas");
builder.Services.AddHttpClient<ManagerProductosClient>();

builder.Services.AddHangfire(config =>
{
    config.UseSqlServerStorage(
        builder.Configuration.GetConnectionString("DefaultConnection"));
});

if (configuracionEjecucion.Habilitadas)
{
    if (configuracionEjecucion.EjecucionManual)
    {
        builder.Services.AddHangfireServer(options =>
        {
            options.Queues = new[] { ConfiguracionAlertas.ColaManualQa };
        });
    }
    else
    {
        builder.Services.AddHangfireServer();
    }
}


var app = builder.Build();

app.Logger.LogInformation(
    "WMS.Alertas inició en {Ambiente} con modo {Modo} y correo de pruebas {CorreoPruebas}.",
    configuracionEjecucion.Ambiente,
    configuracionEjecucion.Modo,
    configuracionEjecucion.UsarCorreoPruebas);

// Al reiniciar el servidor, IIS puede levantar esta aplicación antes de que SQL Server
// termine de arrancar. Hangfire se conecta a la base al iniciar (dashboard y registro de
// jobs) y, si falla, la aplicación queda caída (HTTP 500.30) hasta reciclar el grupo de
// aplicaciones. Por eso se espera a que la base responda antes de seguir.
// El tope (100 s) queda bajo el límite de arranque de IIS (startupTimeLimit, 120 s por
// defecto); si la espera lo superara, IIS daría la aplicación por caída igual.
await EsperarBaseDeDatos(
    builder.Configuration.GetConnectionString("DefaultConnection"),
    TimeSpan.FromSeconds(100),
    app.Logger);

GlobalJobFilters.Filters.Add(
    app.Services.GetRequiredService<JobFailureNotificationFilter>());

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

// Sin filtros personalizados, Hangfire permite el dashboard únicamente a
// solicitudes locales. Se conserva así para que solo el encargado pueda verlo
// desde el propio servidor.
app.UseHangfireDashboard("/hangfire");

var apiPackingList = app
    .MapGroup("/api/alertas/packing-list")
    .AddEndpointFilter<ApiKeyEndpointFilter>();

// Disparador productivo: no recibe el PL ni envía el correo durante la petición.
// Solo encola el job; este consulta y reserva todas las alertas PENDIENTE en BD.
apiPackingList.MapPost(
        "/procesar-pendientes",
        (IBackgroundJobClient backgroundJobs) =>
        {
            if (!configuracionEjecucion.ProgramacionAutomatica)
            {
                return Results.Accepted(
                    value: new
                    {
                        JobId = (string?)null,
                        Mensaje =
                            "Procesamiento automático deshabilitado en este ambiente. " +
                            "No se encoló ningún procesamiento."
                    });
            }

            var jobId = backgroundJobs.Enqueue<PackingListModificadoJob>(
                job => job.Ejecutar());

            return Results.Accepted(
                value: new
                {
                    JobId = jobId,
                    Mensaje = "Procesamiento de alertas de Packing List encolado."
                });
        })
    .WithName("ProcesarAlertasPackingListPendientes")
    .WithSummary("Encola el procesamiento de alertas pendientes de Packing List")
    .Produces(StatusCodes.Status202Accepted);

// EMORA 23-12-2026 Aviso de carga de lotes RIQAS: el WMS lo llama al cargar una planilla.
app.MapGroup("/api/alertas/lotes-designados")
    .AddEndpointFilter<ApiKeyEndpointFilter>()
    .MapPost(
        "/procesar-pendientes",
        (IBackgroundJobClient backgroundJobs) =>
        {
            if (!configuracionEjecucion.ProgramacionAutomatica)
            {
                return Results.Accepted(
                    value: new
                    {
                        JobId = (string?)null,
                        Mensaje =
                            "Procesamiento automático deshabilitado en este ambiente. " +
                            "No se encoló ningún procesamiento."
                    });
            }

            var jobId = backgroundJobs.Enqueue<LoteDesignadoJob>(
                job => job.Ejecutar());

            return Results.Accepted(
                value: new
                {
                    JobId = jobId,
                    Mensaje = "Aviso de lotes designados encolado."
                });
        })
    .WithName("ProcesarAlertasLotesDesignadosPendientes")
    .WithSummary("Encola el aviso de cargas de lotes designados")
    .Produces(StatusCodes.Status202Accepted);

// EMORA 29-12-2026 Correos de Lotes Controles: el WMS lo llama al pedir o responder una solicitud y al asignar.
app.MapGroup("/api/alertas/controles")
    .AddEndpointFilter<ApiKeyEndpointFilter>()
    .MapPost(
        "/procesar-pendientes",
        (IBackgroundJobClient backgroundJobs) =>
        {
            if (!configuracionEjecucion.Habilitadas)
            {
                return Results.Accepted(
                    value: new
                    {
                        JobId = (string?)null,
                        Mensaje =
                            "Las alertas están deshabilitadas en este ambiente. " +
                            "No se encoló ningún procesamiento."
                    });
            }

            // Sale al momento en todos los ambientes. En modo Manual solo se atiende la cola de pruebas
            // y el correo va al destinatario de pruebas.
            var jobId = backgroundJobs.Create<ControlesJob>(
                job => job.Ejecutar(),
                new Hangfire.States.EnqueuedState(
                    configuracionEjecucion.EjecucionManual
                        ? ConfiguracionAlertas.ColaManualQa
                        : Hangfire.States.EnqueuedState.DefaultQueue));

            return Results.Accepted(
                value: new
                {
                    JobId = jobId,
                    Mensaje = "Correos de lotes Controles encolados."
                });
        })
    .WithName("ProcesarAlertasControlesPendientes")
    .WithSummary("Encola los correos pendientes de lotes Controles")
    .Produces(StatusCodes.Status202Accepted);

// Endpoint seguro para validar conectividad desde QA. No consulta la cola,
// no encola jobs y no envía correos; únicamente deja evidencia en el log.
apiPackingList.MapPost(
        "/prueba-conexion",
        async (
            HttpContext context,
            IAlertaEjecucionLogService logService) =>
        {
            var logId = await logService.Iniciar(
                "PRUEBA_ENDPOINT_PACKING_LIST");
            var direccionOrigen =
                context.Connection.RemoteIpAddress?.ToString() ?? "desconocida";

            await logService.FinalizarOk(
                logId,
                0,
                $"Llamada de prueba recibida. Origen: {direccionOrigen}");

            return Results.Ok(new
            {
                LogId = logId,
                Mensaje = "Llamada de prueba registrada correctamente."
            });
        })
    .WithName("ProbarConexionAlertasPackingList")
    .WithSummary("Registra una llamada de prueba sin procesar alertas")
    .Produces(StatusCodes.Status200OK);

app.MapGet(
        "/health",
        async (
            HealthCheckService healthCheckService,
            CancellationToken cancellationToken) =>
        {
            var resultado = await healthCheckService.CheckHealthAsync(
                cancellationToken);

            return resultado.Status == HealthStatus.Healthy
                ? Results.Ok(new
                {
                    Estado = "OK",
                    Ambiente = configuracionEjecucion.Ambiente,
                    Modo = configuracionEjecucion.Modo.ToString().ToUpperInvariant(),
                    UsarCorreoPruebas =
                        !configuracionEjecucion.EsProduccion &&
                        configuracionEjecucion.UsarCorreoPruebas
                })
                : Results.Json(
                    new
                    {
                        Estado = "ERROR",
                        Ambiente = configuracionEjecucion.Ambiente,
                        Modo = configuracionEjecucion.Modo.ToString().ToUpperInvariant(),
                        UsarCorreoPruebas =
                            !configuracionEjecucion.EsProduccion &&
                            configuracionEjecucion.UsarCorreoPruebas
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        })
    .AddEndpointFilter<ApiKeyEndpointFilter>()
    .WithName("ComprobarSaludWmsAlertas")
    .WithSummary("Comprueba aplicación, base de datos, Hangfire y jobs diarios")
    .Produces(StatusCodes.Status200OK)
    .Produces(StatusCodes.Status503ServiceUnavailable);

if (configuracionEjecucion.Habilitadas)
{
    var cola = configuracionEjecucion.EjecucionManual
        ? ConfiguracionAlertas.ColaManualQa
        : "default";

    string Horario(string cronProduccion) =>
        configuracionEjecucion.ProgramacionAutomatica
            ? cronProduccion
            : Cron.Never();

    RecurringJobOptions Opciones() => new()
    {
        TimeZone = ConfiguracionAlertas.ZonaHorariaChile
    };

    // Producción propia: pendientes de ingreso, lunes a viernes a las 08:30.
    RecurringJob.AddOrUpdate<PendientesIngreso_PpropiaJob>(
        "Alerta_PendientesIngreso_ProduccionPropia",
        cola,
        x => x.Ejecutar(),
        Horario("30 8 * * 1-5"),
        Opciones());

    // Mercadería: pendientes de ingreso, lunes a viernes a las 08:35.
    RecurringJob.AddOrUpdate<PendientesIngreso_MercaderiaJob>(
        "Alerta_PendientesIngreso_Mercaderia",
        cola,
        x => x.Ejecutar(),
        Horario("35 8 * * 1-5"),
        Opciones());

    // Consolidado de pendientes de ingreso, lunes a viernes a las 08:40.
    RecurringJob.AddOrUpdate<PendientesIngreso_TodosJob>(
        "Alerta_PendientesIngreso_Todos",
        cola,
        x => x.Ejecutar(),
        Horario("40 8 * * 1-5"),
        Opciones());

    // Stock asignado sin Packing List, lunes a viernes a las 09:00.
    RecurringJob.AddOrUpdate<StockAsignadoSinPLJob>(
        "Alerta_SAC_AsignadoSinPL",
        cola,
        x => x.Ejecutar(),
        Horario("0 9 * * 1-5"),
        Opciones());

    // Informe consolidado de lotes reservados, lunes a viernes a las 09:05.
    RecurringJob.AddOrUpdate<LoteReservadoMinimoJob>(
        "Alerta_LoteReservados",
        cola,
        x => x.Ejecutar(),
        Horario("5 9 * * 1-5"),
        Opciones());

    // Packing List sin avance durante más de dos días, a las 08:00.
    RecurringJob.AddOrUpdate<PackingListPendienteJob>(
        "Alerta_PackingList_Pendientes",
        cola,
        x => x.Ejecutar(),
        Horario("0 8 * * 1-5"),
        Opciones());

    // Anomalías de peso de productos peligrosos, lunes a viernes a las 08:05.
    RecurringJob.RemoveIfExists("Alerta_ProductosPeligrosos_Peso");
    RecurringJob.AddOrUpdate<ProductoPeligrosoPesoJob>(
        "Alerta_Productos_Peligrosos",
        cola,
        x => x.Ejecutar(),
        Horario("5 8 * * 1-5"),
        Opciones());

    // Procesa existencias de madrugada, de lunes a viernes; el informe se envía por separado.
    RecurringJob.AddOrUpdate<ActualizacionProductosManagerJob>(
        "Actualizacion_Productos_Manager",
        cola,
        x => x.Ejecutar(),
        Horario("0 1 * * 1-5"),
        Opciones());

    // Procesa existencias de madrugada, de lunes a viernes; el informe se envía por separado.
    RecurringJob.AddOrUpdate<ControlVencimientosJob>(
        "ControlVencimientos_EnviarRevision",
        cola,
        x => x.EjecutarEnvioRevision(),
        Horario("0 2 * * 1-5"),
        Opciones());

    // Informe de las existencias procesadas durante la noche, de lunes a viernes a las 07:45.
    RecurringJob.AddOrUpdate<ControlVencimientosJob>(
        "ControlVencimientos_InformeRevision",
        cola,
        x => x.EnviarInformeRevision(),
        Horario("45 7 * * 1-5"),
        Opciones());

    // Respaldo del disparo inmediato efectuado por WMS. Solo toma alertas que
    // continúen pendientes después de 15 minutos.
    RecurringJob.AddOrUpdate<PackingListModificadoJob>(
        "Respaldo_PackingList_0915",
        cola,
        x => x.EjecutarRespaldo(),
        Horario("15 9 * * 1-5"),
        Opciones());

    RecurringJob.AddOrUpdate<PackingListModificadoJob>(
        "Respaldo_PackingList_1500",
        cola,
        x => x.EjecutarRespaldo(),
        Horario("0 15 * * 1-5"),
        Opciones());

    // Respaldo del aviso de lotes RIQAS, a las 09:15 y a las 15:00.
    RecurringJob.AddOrUpdate<LoteDesignadoJob>(
        "Respaldo_LotesDesignados_0915",
        cola,
        x => x.EjecutarRespaldo(),
        Horario("15 9 * * 1-5"),
        Opciones());

    RecurringJob.AddOrUpdate<LoteDesignadoJob>(
        "Respaldo_LotesDesignados_1500",
        cola,
        x => x.EjecutarRespaldo(),
        Horario("0 15 * * 1-5"),
        Opciones());

    // Respaldo de los correos de lotes Controles, a las 09:15 y a las 15:00.
    RecurringJob.AddOrUpdate<ControlesJob>(
        "Respaldo_Controles_0915",
        cola,
        x => x.EjecutarRespaldo(),
        Horario("15 9 * * 1-5"),
        Opciones());

    RecurringJob.AddOrUpdate<ControlesJob>(
        "Respaldo_Controles_1500",
        cola,
        x => x.EjecutarRespaldo(),
        Horario("0 15 * * 1-5"),
        Opciones());
}

app.Run();

// Intenta abrir una conexión cada 5 segundos hasta que la base responda o se cumpla el
// tope. Si se cumple el tope, deja que el arranque siga: Hangfire fallará con el error
// real de conexión, que queda en el registro de eventos.
static async Task EsperarBaseDeDatos(
    string? connectionString,
    TimeSpan tope,
    ILogger logger)
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        return;
    }

    // Tiempo de espera corto por intento, para reintentar seguido.
    var conexion = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString)
    {
        ConnectTimeout = 5
    }.ConnectionString;

    var inicio = DateTime.UtcNow;
    var intento = 0;

    while (true)
    {
        intento++;
        try
        {
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(conexion);
            await connection.OpenAsync();

            if (intento > 1)
            {
                logger.LogWarning(
                    "La base de datos respondió en el intento {Intento}, tras {Segundos:N0} s de espera.",
                    intento,
                    (DateTime.UtcNow - inicio).TotalSeconds);
            }

            return;
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (DateTime.UtcNow - inicio < tope)
        {
            logger.LogWarning(
                "La base de datos no responde (intento {Intento}): {Mensaje}. Se reintenta en 5 s.",
                intento,
                ex.Message);
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            logger.LogError(
                ex,
                "La base de datos no respondió en {Segundos:N0} s; el arranque continúa y puede fallar.",
                tope.TotalSeconds);
            return;
        }
    }
}
