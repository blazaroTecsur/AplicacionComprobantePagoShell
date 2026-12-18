using ComprobantePago.Application.Common;
using ComprobantePago.Application.Interfaces;
using ComprobantePago.Application.Interfaces.QueryServices;
using ComprobantePago.Application.Interfaces.Repositories;
using ComprobantePago.Application.Interfaces.Services;
using ComprobantePago.Application.Interfaces.Services.Maestros;
using ComprobantePago.Application.Mapping;
using ComprobantePago.Application.Settings;
using ComprobantePago.Application.Validations;
using ComprobantePago.Infrastructure.Persistence;
using ComprobantePago.Infrastructure.QueryServices;
using ComprobantePago.Infrastructure.Repositories;
using ComprobantePago.Infrastructure.Services;
using ComprobantePago.Infrastructure.Services.Maestros;
using FluentValidation;
using Infor.Infrastructure.DependencyInjection;
using Maestro.Infrastructure.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Seguridad.Infrastructure.DependencyInjection;
using Seguridad.Infrastructure.Services;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using System.Text.Json;

namespace ComprobantePago.Web.Middlewares
{
    public static class ServicesCollectionExtension
    {
        public static WebApplicationBuilder AddSettings(this WebApplicationBuilder builder)
        {
            builder.Configuration
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
                .AddEnvironmentVariables();
            return builder;
        }

        public static WebApplicationBuilder AddSeriLog(this WebApplicationBuilder builder)
        {
            var logPath  = builder.Configuration["Loggings:Path"] ?? "logs";
            Directory.CreateDirectory(logPath);

            var appName       = builder.Configuration["Observability:ApplicationName"] ?? "WebComprobante";
            var seqUrl        = builder.Configuration["Observability:SeqUrl"] ?? "http://seq";
            var retainedFiles = builder.Configuration.GetValue<int>("Observability:RetainedFile", 14);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithEnvironmentName()
                .Enrich.WithThreadId()
                .Enrich.WithProcessName()
                .Enrich.WithProperty("Application", appName)
                .WriteTo.Console(
                    outputTemplate:
                    "[{Timestamp:HH:mm:ss} {Level:u3}] [{CorrelationId}] {UserId} | {Message:lj}{NewLine}{Exception}")
                .WriteTo.File(
                    path: Path.Combine(logPath, "comprobante-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: retainedFiles,
                    outputTemplate:
                    "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{CorrelationId}] {UserId} | {Message:lj}{NewLine}{Exception}")
                .WriteTo.File(
                    formatter: new CompactJsonFormatter(),
                    path: Path.Combine(logPath, "comprobante-json-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: retainedFiles,
                    restrictedToMinimumLevel: LogEventLevel.Information)
                .WriteTo.Logger(lc => lc
                    .Filter.ByIncludingOnly(e =>
                        e.Properties.ContainsKey("AuditLog") &&
                        e.Properties["AuditLog"].ToString() == "True")
                    .WriteTo.File(
                        formatter: new CompactJsonFormatter(),
                        path: Path.Combine(logPath, "audit-.log"),
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 90))
                .WriteTo.Seq(seqUrl)
                .CreateLogger();

            builder.Host.UseSerilog();
            return builder;
        }

        public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration config)
        {
            services.AddDbContext<AppDbContext>(options =>
                options.UseMySql(
                    config.GetConnectionString("DefaultConnection"),
                    new MySqlServerVersion(new Version(8, 0, 0)),
                    mysqlOptions => mysqlOptions.EnableRetryOnFailure(
                        maxRetryCount: 3,
                        maxRetryDelay: TimeSpan.FromSeconds(5),
                        errorNumbersToAdd: null
                    )
                )
            );
            return services;
        }

        public static IServiceCollection AddServices(this IServiceCollection services, IConfiguration config)
        {
            // MVC JSON
            services.AddControllersWithViews()
                .AddJsonOptions(options =>
                {
                    options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                    options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                });

            // Swagger
            services.AddEndpointsApiExplorer();
            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new()
                {
                    Title       = "ComprobantePago API",
                    Version     = "v1",
                    Description = "API REST para la gestión de comprobantes de pago."
                });
            });

            // Settings
            services.Configure<SunatSettings>(config.GetSection("Sunat"));
            services.Configure<StorageSettings>(config.GetSection("Storages"));

            // HttpClient SUNAT
            services.AddHttpClient<ISunatService, SunatService>()
                .ConfigurePrimaryHttpMessageHandler(() =>
                {
                    var handler = new HttpClientHandler { UseProxy = false };
                    return handler;
                });

            // Mappings y validaciones
            MapsterConfig.Configure();
            services.AddValidatorsFromAssemblyContaining<RegistrarComprobanteValidator>();

            // Maestros: API o BD según configuración
            var usarApiMaestros = config.GetValue<bool>($"{ApiMaestrosSettings.Section}:UsarApi");
            if (usarApiMaestros)
            {
                services.AddScoped<IEmpleadoService, ApiEmpleadoService>();
                services.AddScoped<IProveedorService, ApiProveedorService>();
                services.AddScoped<ICatalogoUnidadService, ApiCatalogoUnidadService>();
                services.AddScoped<ICuentaContableService, ApiCuentaContableService>();
            }
            else
            {
                services.AddScoped<IEmpleadoService, DbEmpleadoService>();
                services.AddScoped<IProveedorService, DbProveedorService>();
                services.AddScoped<ICatalogoUnidadService, DbCatalogoUnidadService>();
                services.AddScoped<ICuentaContableService, DbCuentaContableService>();
            }

            // Almacenamiento de archivos
            services.AddScoped<IStorageService, StorageService>();

            // Servicios de dominio
            services.AddScoped<XmlComprobanteService>();
            services.AddScoped<PdfComprobanteService>();
            services.AddScoped<IUnitOfWork, UnitOfWork>();
            services.AddScoped<IComprobanteQueryService, ComprobanteQueryService>();
            services.AddScoped<ISytelineQueryService, SytelineQueryService>();
            services.AddScoped<IMaestrosQueryService, MaestrosQueryService>();
            services.AddScoped<IComprobanteRepository, ComprobanteRepository>();
            services.AddScoped<IExcelSytelineService, ExcelSytelineService>();
            services.AddScoped<ISytelineEnvioService, SytelineEnvioService>();

            // Seguridad
            services.AddMemoryCache();
            services.AddHttpContextAccessor();
            services.AddSeguridad(config);

            // Maestros API
            services.AddMaestros(config);

            // Infor / Syteline
            services.AddInfor(config);

            // Si no hay Redis configurado (entorno de desarrollo sin Redis),
            // reemplazar la cache distribuida con una en memoria para evitar
            // el ArgumentNullException al resolver el token de Infor.
            var redisConn = config.GetConnectionString("Redis");
            if (string.IsNullOrEmpty(redisConn))
            {
                services.Replace(ServiceDescriptor.Singleton<IDistributedCache>(sp =>
                    new MemoryDistributedCache(
                        Options.Create(new MemoryDistributedCacheOptions()))));
            }

            return services;
        }
    }
}
