using OneSMonitor.Core.Services;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Text.Json;
using OneSMonitor.Api.Hubs;
using OneSMonitor.Api.Workers;
using OneSMonitor.Api.Services;
using OneSMonitor.Core.Models;
using Microsoft.OpenApi.Models;
using System.Reflection;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile("zabbix_metrics.json", optional: true, reloadOnChange: true);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddOpenTelemetry(logging => 
{
    logging.IncludeFormattedMessage = true;
    logging.IncludeScopes = true;
});

// 1. Привязка конфигурации через IOptions (секция "Monitoring")
builder.Services.Configure<OneSMonitorConfig>(builder.Configuration.GetSection("Monitoring"));

// 2. Настройка аутентификации на основе Cookie (по аналогии с OneSSQLRestore)
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login.html";
        options.AccessDeniedPath = "/login.html";
        options.Cookie.Name = "OneSMonitorAuth";
        options.Cookie.HttpOnly = true;
        
        var timeoutHours = builder.Configuration.GetValue<int>("Monitoring:Security:SessionTimeoutHours", 12);
        options.ExpireTimeSpan = TimeSpan.FromHours(timeoutHours);
        
        options.SlidingExpiration = true;
        options.Cookie.IsEssential = true;

        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = context =>
            {
                // API-запросы должны получать 401, а не HTML-редирект на страницу логина
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.Response.StatusCode = 401;
                }
                else
                {
                    context.Response.Redirect(context.RedirectUri);
                }
                return Task.CompletedTask;
            }
        };
    });

// 3. Настройка авторизации (без FallbackPolicy — защита через атрибуты [Authorize])
builder.Services.AddAuthorization();

builder.Services.AddControllersWithViews()
    .AddJsonOptions(o => 
    {
        o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
    });

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 10 * 1024 * 1024; // Максимальный размер сообщения — 10 МБ
    options.MaximumParallelInvocationsPerClient = 1; // Предотвращение флуда от одного клиента
    options.EnableDetailedErrors = false; // Детальные ошибки отключены в production
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(120);
    options.KeepAliveInterval = TimeSpan.FromSeconds(30);
    options.HandshakeTimeout = TimeSpan.FromSeconds(30);
})
    .AddJsonProtocol(o => 
    {
        o.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
    });
builder.Services.AddMemoryCache();

// 3.1 Настройка OpenTelemetry (трассировка и метрики)
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("OneSMonitor.*")
        .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("OneSMonitor.Api"))
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddRuntimeInstrumentation()
        .AddAspNetCoreInstrumentation()
        .AddMeter("OneSMonitor.RacService") // Пользовательские метрики RAC
        .AddMeter("OneSMonitor.MonitoringWorker") // Метрики цикла мониторинга
        .AddOtlpExporter());

// 4. Регистрация сервисов в контейнере DI
builder.Services.AddSingleton<ILdapService, LdapService>();
builder.Services.AddSingleton<IZabbixSender>(sp => 
{
    var config = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<ZabbixSenderService>>();
    
    var zabbixSrv = config["Monitoring:Zabbix:Server"] ?? "127.0.0.1";
    var zabbixPort = config.GetValue<int>("Monitoring:Zabbix:Port", 10051);
    
    if (zabbixSrv == "127.0.0.1")
        logger.LogWarning("Zabbix Server не настроен или адрес отсутствует в конфигурации, используется заглушка 127.0.0.1:10051.");
    
    return new ZabbixSenderService(zabbixSrv, zabbixPort, logger);
});

builder.Services.AddSingleton<LogService>();
builder.Services.AddSingleton<ILogService>(sp => sp.GetRequiredService<LogService>());
builder.Services.AddSingleton<IAuditService, AuditService>();
builder.Services.AddSingleton<ServiceRestartHistoryService>();
builder.Services.AddSingleton<ISettingsService, SettingsService>();
builder.Services.AddSingleton<IInfobaseCacheManager, InfobaseCacheManager>();
builder.Services.AddSingleton<IStateService, StateService>();
builder.Services.AddSingleton<IResourceAlertService, ResourceAlertService>();
builder.Services.AddSingleton<IRacService, RacService>();

builder.Services.AddSingleton<IClusterDataProvider, ClusterDataProvider>();
builder.Services.AddSingleton<ISystemDataProvider, SystemDataProvider>();
builder.Services.AddSingleton<IZabbixReportService, ZabbixReportService>();
builder.Services.AddSingleton<IHealthTimelineService, HealthTimelineService>();
builder.Services.AddSingleton<ITerminalService, TerminalService>();
builder.Services.AddSingleton<IDbAccessibilityService, DbAccessibilityService>();
builder.Services.AddSingleton<ILocalizationService, LocalizationService>();
builder.Services.AddSingleton<IWorkResourcesService, WorkResourcesService>();

builder.Services.AddHostedService<MonitoringWorker>();
builder.Services.AddHostedService<DumpMonitorWorker>();
builder.Services.AddHostedService<WorkResourcesWorker>();

// Настройка логирования через LoggerFactory для LogService
builder.Services.AddSingleton<ILoggerProvider, LogService>(sp => sp.GetRequiredService<LogService>());

// 4.1 Настройка Swagger/OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "OneSMonitor API",
        Version = "v1",
        Description = "API для мониторинга кластеров 1С:Предприятие. " +
                      "Предоставляет данные о базах, сессиях, процессах, службах и метриках серверов.",
        Contact = new OpenApiContact
        {
            Name = "OneSMonitor Team"
        }
    });

    // Подключение XML-документации для Swagger
    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }

    // Настройка Cookie-аутентификации для Swagger UI
    options.AddSecurityDefinition("cookie", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey,
        Name = "OneSMonitorAuth",
        In = ParameterLocation.Cookie,
        Description = "Cookie-аутентификация. Сначала выполните login."
    });
});

var app = builder.Build();

// Глобальный обработчик необработанных исключений
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        // Запись в stderr как fallback (работает даже если LogService не инициализирован)
        await Console.Error.WriteLineAsync($"[FATAL] {DateTime.UtcNow:O} Unhandled exception: {ex}");
        try
        {
            var logger = context.RequestServices.GetService<ILogger<Program>>();
            logger?.LogCritical(ex, "Необработанное исключение при обработке {Method} {Path}",
                context.Request.Method, context.Request.Path);
        }
        catch { /* игнорируем ошибки логирования */ }

        context.Response.StatusCode = 500;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            """{"error":"Ошибка сервера. Попробуйте позже."}""");
    }
});

var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
loggerFactory.AddProvider(app.Services.GetRequiredService<LogService>());

// 4.2 Обработка graceful shutdown
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() =>
{
    var log = app.Services.GetRequiredService<ILogger<Program>>();
    log.LogInformation("OneSMonitor Api shutting down gracefully...");
});

// 5. Настройка конвейера middleware
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

// Swagger UI доступен только в development (можно включить через конфигурацию)
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "OneSMonitor API v1");
        options.RoutePrefix = "swagger";
    });
}

// Middleware для передачи CSRF-токена в куки (для чтения из JavaScript)
app.Use((context, next) =>
{
    var antiforgery = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
    var tokens = antiforgery.GetAndStoreTokens(context);
    context.Response.Cookies.Append("XSRF-TOKEN", tokens.RequestToken!, 
        new CookieOptions { HttpOnly = false, SameSite = SameSiteMode.Lax });
    return next(context);
});

// Перенаправление неавторизованных пользователей с index.html на login.html
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value?.ToLower() ?? "";
    if ((path == "/" || path == "/index.html") && !(context.User.Identity?.IsAuthenticated == true))
    {
        context.Response.Redirect("/login.html");
        return;
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // Отключаем кэширование HTML, чтобы браузер всегда загружал актуальные версии JS/CSS
        if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");
            ctx.Context.Response.Headers.Append("Pragma", "no-cache");
            ctx.Context.Response.Headers.Append("Expires", "0");
        }
    }
});

app.MapControllers();
app.MapHub<MonitoringHub>("/monitoringHub", options =>
{
    options.TransportMaxBufferSize = 10 * 1024 * 1024; // 10 МБ для тяжелых пакетов мониторинга
    options.ApplicationMaxBufferSize = 10 * 1024 * 1024; // 10 МБ
}).RequireAuthorization();
app.MapGet("/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow })).AllowAnonymous();

// REST: агрегированный статус для внешних систем (ITSM, Status Page)
app.MapGet("/api/status", (IStateService state, IHealthTimelineService timeline) =>
{
    var raw = state.GetLastStatus();
    if (raw is null) return Results.Ok(new { status = "initializing", healthScore = 0, timestamp = DateTime.UtcNow });
    return Results.Ok(new {
        status    = "ok",
        timestamp = DateTime.UtcNow,
        data      = raw,
        history   = timeline.GetHistory().Select(h => new {
            t     = h.Timestamp,
            score = h.Score,
            alerts= h.TotalAlerts
        })
    });
}).RequireAuthorization();

// REST: история health score (используется для графика на фронтенде)
app.MapGet("/api/health-history", (IHealthTimelineService timeline) =>
    Results.Ok(timeline.GetHistory().Select(h => new { t = h.Timestamp, score = h.Score, alerts = h.TotalAlerts }))
).RequireAuthorization();

// REST: перезапуск службы 1С с очисткой кэша и временных файлов
app.MapPost("/api/services/restart-clean", async (HttpContext ctx, ISystemDataProvider sysProvider, IAuditService audit) =>
{
    var body = await ctx.Request.ReadFromJsonAsync<RestartCleanRequest>();
    if (body is null || string.IsNullOrWhiteSpace(body.Host) || string.IsNullOrWhiteSpace(body.ServiceName))
        return Results.BadRequest(new { error = "host и serviceName обязательны" });

    // RBAC: проверка наличия действия canRestartClean и доступа к серверу
    if (!OneSMonitor.Api.Controllers.AuthController.HasAction(ctx.User, "canRestartClean"))
        return Results.Json(new { error = "Нет прав на перезапуск с очисткой (canRestartClean)" }, statusCode: 403);
    if (!OneSMonitor.Api.Controllers.AuthController.IsServerAllowed(ctx.User, body.Host))
        return Results.Json(new { error = $"Нет доступа к серверу {body.Host}" }, statusCode: 403);

    var user = ctx.User.Identity?.Name ?? "anonymous";
    audit.LogAction(user, "SERVICE_RESTART_CLEAN", $"{body.ServiceName}@{body.Host}");

    var result = await sysProvider.RestartWithCleanupAsync(body.Host, body.ServiceName, ctx.RequestAborted);
    return Results.Ok(result);
}).RequireAuthorization();

app.Run();

internal record RestartCleanRequest(string Host, string ServiceName);
