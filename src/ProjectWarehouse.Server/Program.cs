using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using DotNetEnv;
using Npgsql;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Neisvestney.Marketplaces.Ozon;
using Neisvestney.Marketplaces.Wildberries;
using Neisvestney.Marketplaces.YandexMarket;
using PdfSharp.Fonts;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;
using ProjectWarehouse.Server.Infrastructure.ChangeLog;
using ProjectWarehouse.Server.Infrastructure.Files;
using ProjectWarehouse.Server.Infrastructure.Labels;
using ProjectWarehouse.Server.Infrastructure.Marketplaces;
using ProjectWarehouse.Server.Infrastructure.Realtime;
using ProjectWarehouse.Server.Integrations.Abstractions;
using ProjectWarehouse.Server.Integrations.Ozon;
using ProjectWarehouse.Server.Integrations.Wildberries;
using ProjectWarehouse.Server.Integrations.YandexMarket;
using ProjectWarehouse.Server.Integrations.Sync;
using ProjectWarehouse.Server.Models;
using ProjectWarehouse.Server.Models.Analytics;
using ProjectWarehouse.Server.Models.Auth;
using ProjectWarehouse.Server.Models.Catalog;
using ProjectWarehouse.Server.Models.Integrations;
using ProjectWarehouse.Server.Models.Orders;
using ProjectWarehouse.Server.Models.Organizations;
using ProjectWarehouse.Server.Models.Roles;
using ProjectWarehouse.Server.Models.Statistics;
using ProjectWarehouse.Server.Models.Users;
using ProjectWarehouse.Server.Models.Receipts;
using ProjectWarehouse.Server.Models.Warehouses;
using ProjectWarehouse.Server.Models.Stocktakes;
using ProjectWarehouse.Server.Models.Tags;
using ProjectWarehouse.Server.Models.Writeoffs;
using ProjectWarehouse.Server.Services;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using ProjectWarehouse.Server.Infrastructure.Observability;
using Quartz;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Sinks.OpenTelemetry;

// Without it the Windows console best-fits non-ASCII in logged SQL to control bytes such as BEL.
try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch (IOException)
{
    // No console attached (e.g. running as a Windows service).
}

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

Log.Information("Starting web host");

try
{
    Env.NoClobber().TraversePath().Load();
    Log.Debug("Loaded environment variables from .env file");
}
catch (FileNotFoundException)
{
    Log.Debug(".env file not found — relying on environment variables");
}
catch (Exception ex)
{
    Log.Warning(ex, "Failed to parse .env file — relying on environment variables");
}

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Services.Configure<ObservabilityOptions>(
        builder.Configuration.GetSection(ObservabilityOptions.SectionName));
    var observability = builder.Configuration.GetSection(ObservabilityOptions.SectionName)
        .Get<ObservabilityOptions>() ?? new ObservabilityOptions();
    // An empty endpoint switches the export off entirely: dotnet run without the telemetry compose
    // profile would otherwise hit an exporter timeout on every batch. "none" means the same thing and
    // is the form that survives the environment — Windows drops a variable set to an empty string.
    var otlpEnabled = !string.IsNullOrWhiteSpace(observability.OtlpEndpoint)
                      && !observability.OtlpEndpoint.Equals("none", StringComparison.OrdinalIgnoreCase);
    // Separate switch and separate port: the proxy endpoint speaks OTLP/HTTP+JSON, which the gRPC
    // receiver behind OtlpEndpoint does not accept.
    var otlpHttpEnabled = !string.IsNullOrWhiteSpace(observability.OtlpHttpEndpoint)
                          && !observability.OtlpHttpEndpoint.Equals("none", StringComparison.OrdinalIgnoreCase);
    var otlpHttpUri = otlpHttpEnabled
        ? new Uri(observability.OtlpHttpEndpoint.TrimEnd('/') + "/")
        : null;

    // Informational version, not AssemblyVersion: the latter is padded to four parts and would
    // report 0.1.8.0 for the image tagged 0.1.8. The +sourceRevision suffix is trimmed off.
    var serviceVersion = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0]
        ?? typeof(Program).Assembly.GetName().Version?.ToString();
    // Aspire keys a resource by name plus instance id, so logs and traces have to carry the same
    // pair or the app appears twice and the two views cannot be filtered to each other.
    var serviceInstanceId = Guid.NewGuid().ToString();
    var otlpResource = new Dictionary<string, object>
    {
        ["service.name"] = observability.ServiceName,
        ["service.instance.id"] = serviceInstanceId,
    };
    if (serviceVersion is not null)
        otlpResource["service.version"] = serviceVersion;

    builder.Host.UseSerilog((context, services, config) =>
    {
        config
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            // read by eye during dotnet run, unlike the OTLP sink
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");

        if (otlpEnabled)
            config.WriteTo.OpenTelemetry(o =>
            {
                o.Endpoint = observability.OtlpEndpoint;
                o.Protocol = OtlpProtocol.Grpc;
                o.ResourceAttributes = otlpResource;
            });
    });

    if (otlpEnabled)
    {
        var otlpUri = new Uri(observability.OtlpEndpoint);
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(
                serviceName: observability.ServiceName,
                serviceVersion: serviceVersion,
                serviceInstanceId: serviceInstanceId))
            .WithTracing(tracing => tracing
                .SetSampler(new ParentBasedSampler(
                    new TraceIdRatioBasedSampler(observability.TraceSampleRatio)))
                .AddAspNetCoreInstrumentation(o =>
                {
                    // not cosmetic: a span for /api/telemetry ships in the next batch, which spans again
                    o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/api/telemetry")
                                      && ctx.Request.Path != "/health";
                })
                .AddHttpClientInstrumentation(o =>
                {
                    // the Serilog OTLP sink exports over a plain HttpClient and, unlike the trace
                    // exporter, does not suppress its own egress — every log batch would span itself
                    // TelemetryController forwards to the OTLP/HTTP port over the same factory and
                    // needs the same exemption: its client span would survive the ASP.NET Core filter
                    // above and never match filter/noise, which keys on url.path.
                    o.FilterHttpRequestMessage = req => req.RequestUri is null
                        || !((req.RequestUri.Host == otlpUri.Host && req.RequestUri.Port == otlpUri.Port)
                             || (otlpHttpUri is not null
                                 && req.RequestUri.Host == otlpHttpUri.Host
                                 && req.RequestUri.Port == otlpHttpUri.Port));
                })
                .AddNpgsql()
                .AddQuartzInstrumentation()
                .AddSource(AppTelemetry.ActivitySourceName)
                .AddOtlpExporter(o => o.Endpoint = otlpUri))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                // connection pool saturation is what a race for the same node hits first
                .AddNpgsqlInstrumentation()
                .AddMeter(AppTelemetry.MeterName)
                // the retry budget is 3, so the default boundaries put every write in the first bucket
                .AddView(InventoryMetrics.AttemptsName, new ExplicitBucketHistogramConfiguration
                {
                    Boundaries = InventoryMetrics.AttemptBoundaries,
                })
                .AddOtlpExporter((exporter, reader) =>
                {
                    exporter.Endpoint = otlpUri;
                    reader.TemporalityPreference = observability.DeltaMetrics
                        ? MetricReaderTemporalityPreference.Delta
                        : MetricReaderTemporalityPreference.Cumulative;
                }));
    }

    // Deliberately without AddStandardResilienceHandler: retrying telemetry is pointless, a batch is
    // cheaper to drop than to hold in memory.
    builder.Services.AddHttpClient(ObservabilityOptions.HttpClientName, c =>
    {
        c.BaseAddress = otlpHttpUri;
        c.Timeout = TimeSpan.FromSeconds(observability.CollectorTimeoutSeconds);
    });

    builder.Services.AddControllers()
        .AddJsonOptions(options =>
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    });

    builder.Services.AddOpenApi(options =>
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            var securitySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                ["Bearer"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    In = ParameterLocation.Header,
                    BearerFormat = "Json Web Token"
                }
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = securitySchemes;

            return Task.CompletedTask;
        });

        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Kind != JsonTypeInfoKind.Object)
                return Task.CompletedTask;

            var nullabilityCtx = new NullabilityInfoContext();

            foreach (var prop in context.JsonTypeInfo.Properties)
            {
                if (prop.AttributeProvider is not PropertyInfo pi) continue;

                var info = nullabilityCtx.Create(pi);
                if (info.ReadState == NullabilityState.NotNull)
                {
                    schema.Required ??= new HashSet<string>();
                    schema.Required.Add(prop.Name);
                }
            }

            return Task.CompletedTask;
        });

        options.AddSchemaTransformer((schema, context, _) =>
        {
            // Nullable<TEnum> is not IsEnum — without unwrapping, nullable enum properties stay integer
            var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
            if (!type.IsEnum) return Task.CompletedTask;

            schema.Enum = Enum.GetNames(type)
                .Select(n => (JsonNode)JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(n)))
                .ToList();
            schema.Type = JsonSchemaType.String;
            schema.Format = null;

            return Task.CompletedTask;
        });

        options.AddDocumentTransformer((document, _, _) =>
        {
            var permissionValues = Permissions.All
                .Select(p => (JsonNode)JsonValue.Create(p));

            document.Components ??= new OpenApiComponents();
            document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
            var schemas = document.Components.Schemas!;
            schemas["PermissionName"] = new OpenApiSchema
                { Type = JsonSchemaType.String, Enum = permissionValues.ToList() };

            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor is ControllerActionDescriptor descriptor)
                operation.OperationId = descriptor.ControllerName + descriptor.ActionName;
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor is not ControllerActionDescriptor descriptor)
                return Task.CompletedTask;
            var zone = descriptor.MethodInfo.GetCustomAttribute<TimeZoneAwareAttribute>()
                       ?? descriptor.ControllerTypeInfo.GetCustomAttribute<TimeZoneAwareAttribute>();
            if (zone is null)
                return Task.CompletedTask;

            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = RequestTimeZoneAccessor.HeaderName,
                In = ParameterLocation.Header,
                Required = false,
                Description = zone.UseCallerZoneOnly
                    ? "IANA time zone of the caller (Europe/Moscow), even with a warehouse filter. Defaults to the server zone."
                    : "IANA time zone of the caller (Europe/Moscow). Used when the request is not "
                              + "narrowed to a warehouse that has its own zone; an unreadable value is ignored.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                Example = JsonValue.Create("Europe/Moscow"),
            });

            return Task.CompletedTask;
        });
    });

    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")!;
    {
        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        var pgPassword = builder.Configuration["POSTGRES_PASSWORD"];
        if (!string.IsNullOrEmpty(pgPassword) && string.IsNullOrEmpty(csb.Password))
            csb.Password = pgPassword;
        // marketplace sync holds an advisory lock on an idle connection for minutes
        if (csb.KeepAlive == 0)
            csb.KeepAlive = 30;
        connectionString = csb.ConnectionString;
    }

    var dataSource = new NpgsqlDataSourceBuilder(connectionString)
        .EnableDynamicJson()
        .Build();

    builder.Services.AddSingleton(dataSource);
    builder.Services.AddDbContext<ApplicationDbContext>(options =>
        options.UseNpgsql(dataSource).UseProjectables());

    builder.Services.Configure<MarketplacesOptions>(
        builder.Configuration.GetSection(MarketplacesOptions.SectionName));
    var marketplacesOptions = builder.Configuration.GetSection(MarketplacesOptions.SectionName)
        .Get<MarketplacesOptions>() ?? new MarketplacesOptions();

    // GlobalFontSettings is a static global and must be set before the first XFont is constructed.
    // Windows fonts are switched off so a dev box behaves like the fontless Linux container.
    GlobalFontSettings.UseWindowsFontsUnderWindows = false;
    GlobalFontSettings.FontResolver ??= new EmbeddedLabelFontResolver(
        marketplacesOptions.Labels.FontResourceName,
        LoggerFactory.Create(b => b.AddSerilog()).CreateLogger<EmbeddedLabelFontResolver>());
    builder.Services.AddSingleton<LabelPdfComposer>();

    Directory.CreateDirectory(marketplacesOptions.KeyRingPath);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(marketplacesOptions.KeyRingPath))
        .SetApplicationName("ProjectWarehouse");

    builder.Services.Configure<DataFilesOptions>(
        builder.Configuration.GetSection(DataFilesOptions.SectionName));
    // Configuration binding APPENDS to an array that already has defaults instead of replacing it,
    // so a section repeating the defaults silently doubles every entry.
    builder.Services.PostConfigure<DataFilesOptions>(o =>
    {
        o.ThumbnailWidths = o.ThumbnailWidths.Distinct().OrderBy(w => w).ToArray();
        o.AllowedContentTypes = o.AllowedContentTypes.Distinct().ToArray();
    });

    var dataFilesOptions = builder.Configuration.GetSection(DataFilesOptions.SectionName)
        .Get<DataFilesOptions>() ?? new DataFilesOptions();

    // Thumbnails are rendered once and cached on disk; libvips' operation cache would only hold memory
    NetVips.Cache.Max = 0;

    builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));

    // Read here as well as injected: the signing key and the GC cron are both needed while the container is
    // still being built. Failing on a missing key at startup beats issuing tokens signed with an empty one.
    var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName)
        .Get<JwtOptions>() ?? new JwtOptions();
    if (string.IsNullOrWhiteSpace(jwtOptions.SecretKey))
        throw new InvalidOperationException("Jwt:SecretKey is not configured.");

    // the mounted volume is root-owned until the app touches it; both subtrees must exist before the first upload
    Directory.CreateDirectory(Path.Combine(dataFilesOptions.StorageRoot, "files"));
    Directory.CreateDirectory(Path.Combine(dataFilesOptions.StorageRoot, "thumbs"));

    builder.Services.AddScoped<IEntityLockService, EntityLockService>();
    builder.Services.AddScoped<IFileStorage, LocalFileStorage>();
    builder.Services.AddScoped<IDataFileBindingService, DataFileBindingService>();
    builder.Services.AddScoped<IDataFileFactory, DataFileFactory>();
    builder.Services.AddScoped<IDataFileContentService, DataFileContentService>();
    builder.Services.AddScoped<IStorageStatsService, StorageStatsService>();
    builder.Services.AddScoped<IDatabaseStatsService, DatabaseStatsService>();
    builder.Services.AddMemoryCache();

    builder.Services.AddScoped<IMarketplaceCredentialProtector, MarketplaceCredentialProtector>();

    // singleton: the state is ambient (AsyncLocal), and the auth handler lives in IHttpClientFactory's own scope
    builder.Services.AddSingleton<MarketplaceRequestContext>();
    builder.Services.AddSingleton<IOzonCredentialsProvider, OzonRequestCredentials>();
    builder.Services.AddTransient<OzonAuthHandler>();
    builder.Services.AddScoped<IOzonClient, OzonClient>();
    builder.Services.AddScoped<IMarketplaceProvider, OzonMarketplaceProvider>();
    builder.Services.AddSingleton<IWildberriesCredentialsProvider, WildberriesRequestCredentials>();
    builder.Services.AddTransient<WildberriesAuthHandler>();
    builder.Services.AddTransient<WildberriesRequestLineHandler>();
    builder.Services.AddScoped<IWildberriesClient, WildberriesClient>();
    builder.Services.AddScoped<IMarketplaceProvider, WildberriesMarketplaceProvider>();
    builder.Services.AddSingleton<IYandexMarketCredentialsProvider, YandexMarketRequestCredentials>();
    builder.Services.AddTransient<YandexMarketAuthHandler>();
    builder.Services.AddSingleton<YandexMarketReportQuota>();
    builder.Services.AddScoped<IYandexMarketClient, YandexMarketClient>();
    builder.Services.AddScoped<IYandexMarketConnectionService, YandexMarketConnectionService>();
    builder.Services.AddScoped<IMarketplaceProvider, YandexMarketMarketplaceProvider>();
    builder.Services.AddOptions<MarketplacesOptions>().Validate(o => o.YandexMarket.TimeoutSeconds > 0
        && o.YandexMarket.ReportTimeoutSeconds > 0 && o.YandexMarket.ReportPollDelayMs > 0
        && o.YandexMarket.ReportRequestDelayMs >= 120000 && o.YandexMarket.ImportWindowPastDays > 0
        && o.YandexMarket.ImportOverlapHours >= 24 && o.YandexMarket.EarliestPostingProbeWindows > 0
        && o.YandexMarket.LabelBatchSize > 0 && o.YandexMarket.MaxDownloadBytes > 0,
        "Invalid Yandex Market options.").ValidateOnStart();
    builder.Services.AddHttpClient<IYandexMarketApiClient, YandexMarketApiClient>(c =>
        {
            c.BaseAddress = new Uri("https://api.partner.market.yandex.ru");
            c.Timeout = TimeSpan.FromSeconds(marketplacesOptions.YandexMarket.TimeoutSeconds);
        })
        .AddHttpMessageHandler<YandexMarketAuthHandler>()
        .RedactLoggedHeaders(["Api-Key"]);
    builder.Services.AddHttpClient("yandex-market-labels", c =>
            c.Timeout = TimeSpan.FromSeconds(marketplacesOptions.YandexMarket.TimeoutSeconds))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
        .RedactLoggedHeaders(["Api-Key"]);
    builder.Services.AddHttpClient("yandex-market-reports", c =>
        c.Timeout = TimeSpan.FromSeconds(marketplacesOptions.YandexMarket.ReportTimeoutSeconds));
    builder.Services.AddScoped<IMarketplaceProviderRegistry, MarketplaceProviderRegistry>();

    // in-memory job store, consistent with the project's existing single-node assumption
    builder.Services.AddQuartz(q =>
    {
        var jobKey = new JobKey(MarketplaceSyncScanJob.Key);
        q.AddJob<MarketplaceSyncScanJob>(jobKey);
        q.AddTrigger(t => t
            .ForJob(jobKey)
            .WithIdentity(MarketplaceSyncScanJob.Key + "-trigger")
            .WithCronSchedule(marketplacesOptions.SyncScanCron));

        // runs before the file GC so released labels are reclaimed the same night
        var labelsGcKey = new JobKey(MarketplaceLabelsGcJob.Key);
        q.AddJob<MarketplaceLabelsGcJob>(labelsGcKey);
        q.AddTrigger(t => t
            .ForJob(labelsGcKey)
            .WithIdentity(MarketplaceLabelsGcJob.Key + "-trigger")
            .WithCronSchedule(marketplacesOptions.Labels.GcCron));

        var gcKey = new JobKey(DataFilesGcJob.Key);
        q.AddJob<DataFilesGcJob>(gcKey);
        q.AddTrigger(t => t
            .ForJob(gcKey)
            .WithIdentity(DataFilesGcJob.Key + "-trigger")
            .WithCronSchedule(dataFilesOptions.GcCron));

        var tokenGcKey = new JobKey(RefreshTokensGcJob.Key);
        q.AddJob<RefreshTokensGcJob>(tokenGcKey);
        q.AddTrigger(t => t
            .ForJob(tokenGcKey)
            .WithIdentity(RefreshTokensGcJob.Key + "-trigger")
            .WithCronSchedule(jwtOptions.RefreshTokenGcCron));
    });
    builder.Services.AddQuartzHostedService(o => o.WaitForJobsToComplete = true);

    builder.Services.AddSingleton<IMarketplaceSyncQueue, MarketplaceSyncQueue>();
    builder.Services.AddHostedService<MarketplaceSyncWorker>();
    builder.Services.AddScoped<IMarketplaceSyncService, MarketplaceSyncService>();
    builder.Services.AddScoped<IMarketplaceOrderSyncService, MarketplaceOrderSyncService>();
    builder.Services.AddScoped<IOrderRebindService, OrderRebindService>();
    builder.Services.AddScoped<IExternalOrderWarehouseService, ExternalOrderWarehouseService>();
    builder.Services.AddScoped<IMarketplaceReturnSyncService, MarketplaceReturnSyncService>();
    builder.Services.AddScoped<IMarketplaceAccrualSyncService, MarketplaceAccrualSyncService>();
    builder.Services.AddScoped<IMarketplaceSupplySyncService, MarketplaceSupplySyncService>();
    builder.Services.AddScoped<IMarketplaceLabelService, MarketplaceLabelService>();

    var ozonTimeout = TimeSpan.FromSeconds(marketplacesOptions.Ozon.TimeoutSeconds);
    builder.Services.AddHttpClient<IOzonApiClient, OzonApiClient>(c =>
        {
            c.BaseAddress = new Uri(marketplacesOptions.Ozon.BaseUrl);
            // HttpClient.Timeout wraps the whole pipeline, retries included: the handler owns all timeouts
            c.Timeout = Timeout.InfiniteTimeSpan;
        })
        .AddHttpMessageHandler<OzonAuthHandler>()
        .AddStandardResilienceHandler(r =>
        {
            // the handler's defaults (10s per attempt) cut off Ozon's slower endpoints,
            // and SamplingDuration must be >= 2x AttemptTimeout
            r.AttemptTimeout.Timeout = ozonTimeout;
            r.TotalRequestTimeout.Timeout = ozonTimeout * 3;
            r.CircuitBreaker.SamplingDuration = ozonTimeout * 6;

            // a 429 is throttling, not an outage: back off progressively instead of tripping the breaker
            var rateLimitDelay = TimeSpan.FromMilliseconds(marketplacesOptions.Ozon.RateLimitRetryDelayMs);
            var rateLimitAttempts = marketplacesOptions.Ozon.RateLimitRetryAttempts;
            var defaultAttempts = r.Retry.MaxRetryAttempts;
            r.Retry.MaxRetryAttempts = Math.Max(defaultAttempts, rateLimitAttempts);
            var isTransient = r.Retry.ShouldHandle;
            r.Retry.ShouldHandle = async args => IsRateLimited(args.Outcome)
                ? args.AttemptNumber < rateLimitAttempts && !IsQuotaMethod(args.Outcome)
                : args.AttemptNumber < defaultAttempts && await isTransient(args);
            var retryAfter = r.Retry.DelayGenerator;
            r.Retry.DelayGenerator = async args =>
            {
                var headerDelay = retryAfter is null ? null : await retryAfter(args);
                if (!IsRateLimited(args.Outcome))
                    return headerDelay;
                var backoff = rateLimitDelay * Math.Pow(2, args.AttemptNumber);
                return headerDelay > backoff ? headerDelay : backoff;
            };
            var isFailure = r.CircuitBreaker.ShouldHandle;
            r.CircuitBreaker.ShouldHandle = async args => !IsRateLimited(args.Outcome) && await isFailure(args);
            r.TotalRequestTimeout.Timeout += rateLimitDelay * (Math.Pow(2, rateLimitAttempts) - 1);
        });

    var wildberries = marketplacesOptions.Wildberries;
    AddWildberriesClient<IWildberriesCommonClient, WildberriesCommonClient>(WildberriesHosts.Common);
    AddWildberriesClient<IWildberriesContentClient, WildberriesContentClient>(WildberriesHosts.Content);
    AddWildberriesClient<IWildberriesMarketplaceClient, WildberriesMarketplaceClient>(WildberriesHosts.Marketplace);
    AddWildberriesClient<IWildberriesSellerAnalyticsClient, WildberriesSellerAnalyticsClient>(WildberriesHosts.SellerAnalytics);
    AddWildberriesClient<IWildberriesFinanceClient, WildberriesFinanceClient>(WildberriesHosts.Finance);
    AddWildberriesClient<IWildberriesStatisticsClient, WildberriesStatisticsClient>(WildberriesHosts.Statistics);

    void AddWildberriesClient<TClient, TImplementation>(Uri baseAddress)
        where TClient : class where TImplementation : class, TClient
    {
        // the report allows one call a minute, so any retry here would only spend the quota: the client
        // retries its pages itself, after the report pause
        var isReport = typeof(TClient) == typeof(IWildberriesFinanceClient);
        // statistics pages run to tens of megabytes; its 429 is still retried, the burst refills a call a minute
        var isStatistics = typeof(TClient) == typeof(IWildberriesStatisticsClient);
        var isLong = isReport || isStatistics;
        var timeout = TimeSpan.FromSeconds(isLong ? wildberries.ReportTimeoutSeconds : wildberries.TimeoutSeconds);
        builder.Services.AddHttpClient<TClient, TImplementation>(c =>
            {
                c.BaseAddress = baseAddress;
                c.Timeout = Timeout.InfiniteTimeSpan;
            })
            // report pages run to megabytes of JSON
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            })
            .AddHttpMessageHandler<WildberriesRequestLineHandler>()
            .AddHttpMessageHandler<WildberriesAuthHandler>()
            .AddStandardResilienceHandler(r =>
            {
                r.AttemptTimeout.Timeout = timeout;
                r.TotalRequestTimeout.Timeout = timeout * 3;
                r.CircuitBreaker.SamplingDuration = timeout * 6;
                if (isReport)
                {
                    r.Retry.ShouldHandle = _ => ValueTask.FromResult(false);
                    return;
                }

                if (isStatistics)
                {
                    WildberriesStatisticsRetry.Configure(r, wildberries.RateLimitRetryAttempts);
                    return;
                }

                // same 429 policy as Ozon
                var rateLimitDelay = TimeSpan.FromMilliseconds(wildberries.RateLimitRetryDelayMs);
                var rateLimitAttempts = wildberries.RateLimitRetryAttempts;
                var defaultAttempts = r.Retry.MaxRetryAttempts;
                r.Retry.MaxRetryAttempts = Math.Max(defaultAttempts, rateLimitAttempts);
                var isTransient = r.Retry.ShouldHandle;
                r.Retry.ShouldHandle = async args => IsRateLimited(args.Outcome)
                    ? args.AttemptNumber < rateLimitAttempts
                    :args.AttemptNumber < defaultAttempts && await isTransient(args);
                var retryAfter = r.Retry.DelayGenerator;
                r.Retry.DelayGenerator = async args =>
                {
                    var headerDelay = retryAfter is null ? null : await retryAfter(args);
                    if (!IsRateLimited(args.Outcome))
                        return headerDelay;
                    var backoff = rateLimitDelay * Math.Pow(2, args.AttemptNumber);
                    return headerDelay > backoff ? headerDelay : backoff;
                };
                var isFailure = r.CircuitBreaker.ShouldHandle;
                r.CircuitBreaker.ShouldHandle = async args => !IsRateLimited(args.Outcome) && await isFailure(args);
                r.TotalRequestTimeout.Timeout += rateLimitDelay * (Math.Pow(2, rateLimitAttempts) - 1);
            });
    }

    static bool IsRateLimited(Polly.Outcome<HttpResponseMessage> outcome) =>
        outcome.Result?.StatusCode == System.Net.HttpStatusCode.TooManyRequests;

    // its 429 lasts far longer than any backoff, and every retry seems to spend the quota further
    static bool IsQuotaMethod(Polly.Outcome<HttpResponseMessage> outcome) =>
        outcome.Result?.RequestMessage?.RequestUri?.AbsolutePath.EndsWith(OzonClient.BuyoutReportPath,
            StringComparison.Ordinal) == true;

    // the label file sits on a temporary CDN path, so a hiccup here loses a task that already completed
    builder.Services.AddHttpClient(OzonClient.LabelDownloadClientName, c => c.Timeout = ozonTimeout)
        .AddStandardResilienceHandler(r =>
        {
            r.AttemptTimeout.Timeout = ozonTimeout;
            r.TotalRequestTimeout.Timeout = ozonTimeout * 3;
            r.CircuitBreaker.SamplingDuration = ozonTimeout * 6;
        });

    builder.Services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
        {
            options.Password.RequiredLength = 8;
            options.Password.RequireNonAlphanumeric = false;
            options.User.RequireUniqueEmail = false;
        })
        .AddEntityFrameworkStores<ApplicationDbContext>()
        .AddDefaultTokenProviders();
    builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
        options.TokenLifespan = TimeSpan.FromHours(24));

    var devApiToken = builder.Environment.IsDevelopment() ? builder.Configuration["Dev:ApiToken"] : null;
    var defaultAuthScheme = string.IsNullOrEmpty(devApiToken)
        ? JwtBearerDefaults.AuthenticationScheme
        : DevApiTokenOptions.SelectorSchemeName;

    var authBuilder = builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = defaultAuthScheme;
            options.DefaultChallengeScheme = defaultAuthScheme;
        })
        .AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwtOptions.Issuer,
                ValidateAudience = true,
                ValidAudience = jwtOptions.Audience,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(jwtOptions.SecretKey)),
                ClockSkew = TimeSpan.Zero,
                NameClaimType = "name",
            };

            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    var subClaim = ctx.Principal!.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;

                    if (!Guid.TryParse(subClaim, out var userId))
                    {
                        ctx.Fail("Invalid sub claim.");
                        return;
                    }

                    if (!int.TryParse(ctx.Principal.FindFirst("security_version")?.Value, out var claimedVersion))
                    {
                        ctx.Fail("Missing security_version claim.");
                        return;
                    }

                    var store = ctx.HttpContext.RequestServices.GetRequiredService<SecurityVersionStore>();
                    var currentVersion = await store.GetVersionAsync(userId);

                    if (claimedVersion != currentVersion)
                        ctx.Fail("TOKEN_OUTDATED");
                }
            };
        });

    if (!string.IsNullOrEmpty(devApiToken))
    {
        authBuilder
            .AddScheme<DevApiTokenOptions, DevApiTokenAuthenticationHandler>(DevApiTokenOptions.SchemeName, o =>
            {
                o.Token = devApiToken;
                o.Username = builder.Configuration["Seed:AdminUsername"] ?? "admin";
            })
            .AddPolicyScheme(DevApiTokenOptions.SelectorSchemeName, null, o =>
                o.ForwardDefaultSelector = ctx => DevApiTokenOptions.Matches(ctx.Request, devApiToken)
                    ? DevApiTokenOptions.SchemeName
                    : JwtBearerDefaults.AuthenticationScheme);
    }

    builder.Services.AddAuthorization(options =>
    {
        foreach (var permission in Permissions.All)
            options.AddPolicy(permission,
                p => p.Requirements.Add(new PermissionRequirement(permission)));

    });

    builder.Services.AddRateLimiter(options =>
    {
        // Partitioned by client address, so one warehouse behind NAT shares a bucket — the window is sized
        // for a floor of people mistyping a password, not for a single browser.
        options.AddPolicy(RateLimitPolicies.Login, ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

        options.OnRejected = async (ctx, ct) =>
        {
            var problem = AppProblems.Root(StatusCodes.Status429TooManyRequests, ErrorCode.TooManyRequests,
                "Too many requests. Try again later.");
            ctx.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;

            if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                ctx.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString();

            // The content type has to ride along: the options overload of WriteAsJsonAsync overwrites
            // whatever was set on the response with application/json.
            await ctx.HttpContext.Response.WriteAsJsonAsync(problem, ctx.HttpContext.RequestServices
                    .GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions,
                "application/problem+json", ct);
        };
    });

    builder.Services.Configure<ApiBehaviorOptions>(options =>
    {
        options.InvalidModelStateResponseFactory = ctx =>
        {
            var errors = ctx.ModelState
                .Where(e => e.Value?.Errors.Count > 0)
                .SelectMany(kvp => kvp.Value!.Errors.Select(err =>
                {
                    var (code, args) = ModelStateErrorMapper.Resolve(err);
                    return (
                        Field: ModelStateErrorMapper.NormalizeField(kvp.Key),
                        Code: code,
                        Message: string.IsNullOrEmpty(err.ErrorMessage)
                            ? err.Exception?.Message ?? "Validation error."
                            : err.ErrorMessage,
                        Args: args
                    );
                }));

            var details = AppProblems.UnprocessableEntities(errors);
            return new ObjectResult(details) { StatusCode = details.Status };
        };
    });

    builder.Services.AddCors(options =>
    {
        options.AddPolicy("CapacitorPolicy", policy =>
        {
            policy.WithOrigins(
                    "capacitor://localhost",  // Capacitor Android
                    "https://localhost",       // Capacitor iOS / dev
                    "http://localhost"
                )
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        });
    });

    builder.Services.AddHttpContextAccessor();

    builder.Services.AddScoped<IListUpdater, ListUpdater>();
    
    builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
    builder.Services.AddScoped<ITokenService, TokenService>();
    builder.Services.AddScoped<IUserInvitationService, UserInvitationService>();
    builder.Services.AddScoped<IUserPasswordResetService, UserPasswordResetService>();
    builder.Services.AddScoped<IPermissionService, PermissionService>();
    builder.Services.AddSingleton<SecurityVersionStore>();
    builder.Services.AddSingleton<RealtimeConnectionManager>();
    builder.Services.AddSingleton<EntityWatchRegistry>();
    builder.Services.AddSingleton<EntityPresenceService>();
    builder.Services.AddSingleton<IRealtimeNotifier, RealtimeNotifier>();
    builder.Services.AddSingleton<EditLockStore>();
    builder.Services.AddHostedService<RealtimeConnectionReaper>();
    builder.Services.AddAutoMapper(typeof(Program).Assembly);

    builder.Services.AddScoped<IChangeLogService, AppChangeLogService>();
    builder.Services.AddScoped<IChangeLogService<UserDetailDto>, UserDetailDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<CatalogItemDto>, CatalogItemDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<WarehouseDto>, WarehouseDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<StoragePlaceNodeDetailsDto>, StoragePlaceNodeDetailsDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<RolesListDto>, RolesListDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<ReceiptDto>, ReceiptDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<WriteoffDto>, WriteoffDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<StocktakeDto>, StocktakeDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<OrganizationDto>, OrganizationDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<MarketplaceAccountDto>, MarketplaceAccountDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<MarketplaceCardDto>, MarketplaceCardDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<MarketplaceAutoMapRuleDto>, MarketplaceAutoMapRuleDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<OrderDetailsDto>, OrderDetailsDtoChangelogService>();
    builder.Services.AddScoped<IDocumentStageActorService, DocumentStageActorService>();
    builder.Services.AddScoped<IChangeLogService<StockMovementReportPresetDto>,
        StockMovementReportPresetDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<TagDto>, TagDtoChangelogService>();
    builder.Services.AddScoped<IChangeLogService<AnalyticsSettingsDto>, AnalyticsSettingsDtoChangelogService>();
    builder.Services.AddScoped<IInventoryService, InventoryService>();
    builder.Services.AddScoped<ICatalogService, CatalogService>();
    builder.Services.AddScoped<ITagsService, TagsService>();
    builder.Services.AddScoped<IOrganizationService, OrganizationService>();
    builder.Services.AddScoped<AccessScope>();
    builder.Services.AddScoped<EntityAccessRegistry>();
    builder.Services.AddScoped<IEntityAccessService, EntityAccessService>();
    builder.Services.AddScoped<IUserQueryFilterService, UserQueryFilterService>();
    builder.Services.AddScoped<IGlobalSearchService, GlobalSearchService>();
    builder.Services.AddScoped<IOrderService, OrderService>();
    builder.Services.AddScoped<IOrderFinanceService, OrderFinanceService>();
    builder.Services.AddScoped<IAssemblyCheckService, AssemblyCheckService>();
    builder.Services.AddScoped<IAssemblyPickHintService, AssemblyPickHintService>();
    builder.Services.AddScoped<IReceiptService, ReceiptService>();
    builder.Services.AddScoped<IWriteoffService, WriteoffService>();
    builder.Services.AddScoped<IStocktakeService, StocktakeService>();
    builder.Services.AddScoped<IDocumentBatchService, DocumentBatchService>();
    builder.Services.AddScoped<IAssemblyChangeNotifier, AssemblyChangeNotifier>();
    builder.Services.AddScoped<IRequestTimeZoneAccessor, RequestTimeZoneAccessor>();
    builder.Services.AddScoped<IWarehouseTimeZoneResolver, WarehouseTimeZoneResolver>();
    builder.Services.AddScoped<IWarehouseWorkScheduleService, WarehouseWorkScheduleService>();
    builder.Services.AddScoped<IStockStatisticsService, StockStatisticsService>();
    builder.Services.AddScoped<IStockMovementPresetService, StockMovementPresetService>();
    builder.Services.AddScoped<IStockForecastService, StockForecastService>();
    builder.Services.AddScoped<AnalyticsQueries>();
    builder.Services.AddScoped<AnalyticsSubjects>();
    builder.Services.AddScoped<IAnalyticsSettingsService, AnalyticsSettingsService>();
    builder.Services.AddScoped<IAnalyticsChannelsService, AnalyticsChannelsService>();
    builder.Services.AddScoped<IAnalyticsAbcService, AnalyticsAbcService>();
    builder.Services.AddScoped<IAnalyticsPayoutsService, AnalyticsPayoutsService>();
    builder.Services.AddScoped<IStocktakeDiffCalculator, StocktakeDiffCalculator>();
    builder.Services.AddPrintPlanning(builder.Configuration);
    builder.Services.AddSingleton(provider => new AuthFeatures(
        provider.GetRequiredService<IOptions<PrintPlanningOptions>>().Value.Enabled,
        builder.Configuration.GetValue<bool>("Features:Analytics:Enabled")));
    var app = builder.Build();

    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();
    }

    await DbSeeder.SeedAsync(app.Services);

    app.UseMiddleware<ExceptionTelemetryMiddleware>();

    // nginx proxies plain HTTP to this app; without this, UseHttpsRedirection below sees
    // Request.Scheme as http and redirects, producing a loop behind the reverse proxy.
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    });

    app.UseDefaultFiles();
    app.UseStaticFiles();

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
        app.MapScalarApiReference(options =>
        {
            options
                .AddPreferredSecuritySchemes(JwtBearerDefaults.AuthenticationScheme)
                .EnablePersistentAuthentication();
            if (!string.IsNullOrEmpty(devApiToken))
                options.AddHttpAuthentication(JwtBearerDefaults.AuthenticationScheme, auth => auth.Token = devApiToken);
        });
    }

    app.UseHttpsRedirection();
    app.UseCors("CapacitorPolicy");
    var features = app.Services.GetRequiredService<AuthFeatures>();
    if (!features.PrintPlanning)
        app.Map(PrintPlanningExtensions.ApiPrefix, branch => branch.Run(ApiNotFound));
    if (!features.Analytics)
    {
        app.Map("/api/analytics", branch => branch.Run(ApiNotFound));
        app.Map("/api/orders/batch-set-analytics-exclusion", branch => branch.Run(ApiNotFound));
    }
    app.UseWebSockets(new WebSocketOptions
    {
        KeepAliveInterval = TimeSpan.FromSeconds(20),
        KeepAliveTimeout = TimeSpan.FromSeconds(10),
    });
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseMiddleware<TelemetryEnrichmentMiddleware>();
    app.UseAuthorization();
    app.MapControllers();
    app.MapGet("/health", () => Results.Ok(new { status = "ok" })).DisableHttpMetrics();
    app.Map("/api/{**path}", ApiNotFound);
    static async Task ApiNotFound(HttpContext ctx)
    {
        var problem = AppProblems.NotFound(ErrorCode.RouteNotFound, "The requested API endpoint does not exist.");
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsJsonAsync(problem, ctx.RequestServices
            .GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions,
            "application/problem+json", ctx.RequestAborted);
    }
    app.MapFallbackToFile("/index.html");

    app.Run();
}
catch (HostAbortedException)
{
    Log.Information("Host stopped with HostAbortedException");
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
