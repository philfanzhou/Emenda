using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Serilog;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Repositories;
using Emenda.Domain.Repositories;
using Emenda.Domain.Services;
using Emenda.Host.Services.Layout;
using Emenda.Host.Services.Images;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Health;
using Emenda.Host;
using Emenda.Host.Admin;
using Emenda.Host.Mcp;
using Emenda.Host.Authentication;
using Emenda.Host.Security;
using Emenda.Service;

// A malformed preflight command must never fall through to a schema upgrade or normal startup.
if (args.Any(arg => arg.StartsWith("--check-config", StringComparison.OrdinalIgnoreCase)) && args is not ["--check-config"])
    throw new ArgumentException("Usage: dotnet Emenda.Host.dll --check-config");

if (args.Any(arg => arg.StartsWith("--check-storage", StringComparison.OrdinalIgnoreCase)) && args is not ["--check-storage"])
    throw new ArgumentException("Usage: dotnet Emenda.Host.dll --check-storage");

var builder = WebApplication.CreateBuilder(args);

// Emenda is configured from standard appsettings/environment configuration, logs to the
// console, authenticates per-caller product credentials and owns its PostgreSQL database.
// Serilog owns logging, so the framework Logging:LogLevel section is never
// applied: the levels below are fixed and logging has no configuration keys.
// EF Core logs every executed command at Information, which with the background workers' polling is
// almost the whole log; a failed command is still logged at Error.
builder.Host.UseSerilog((_, _, logger) => logger
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console());

// Kestrel has one HTTP/1 listener; URLS and Endpoints:Http are not listener authorities.
const string httpPortKey = "Mistake:Http:Port";
var configuredHttpPort = builder.Configuration[httpPortKey];
var httpPort = configuredHttpPort is null ? 5007 :
    int.TryParse(configuredHttpPort, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedHttpPort) &&
    parsedHttpPort is >= 1 and <= 65535
        ? parsedHttpPort
        : throw new InvalidOperationException($"{httpPortKey} must be an integer from 1 to 65535.");

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(httpPort, listenOptions =>
    {
        listenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
    });
});

// Start only the HTTP listener. No migrations, background jobs or application routes.
if (builder.Configuration.GetValue<bool>("Oss:MaintenanceMode") && args is not (["--check-config"] or ["--check-storage"]))
{
    if (args.Contains("--upgrade-empty-db") || args.Contains("--upgrade-known-db")
        || args.FirstOrDefault() is "recover-worksheets" or "orient-extraction")
        throw new InvalidOperationException("Maintenance mode blocks database and image commands.");
    var paused = builder.Build();
    paused.Run(context =>
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return Task.CompletedTask;
    });
    paused.Run();
    return;
}

builder.Services.AddProductCallerAuthentication(builder.Configuration);
var gatewayOnly = builder.Configuration.GetValue<bool>("Emenda:Mcp:GatewayOnly");
if (!gatewayOnly) McpPairing.Register(builder.Services, builder.Configuration);
builder.Services.AddHttpContextAccessor();
var mcp = builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<MistakeTools>();
builder.Services.AddHostedService<ExamUploadCleanup>();
if (gatewayOnly)
{
    builder.Services.AddScoped<ExamDispatcher>();
    builder.Services.AddScoped<IExamHandler, ExamArchiveHandler>();
    builder.Services.AddScoped<IExamHandler, ExamRecordHandler>();
    builder.Services.AddScoped<IExamHandler, ExamCandidatesHandler>();
    builder.Services.AddScoped<IExamHandler, ExamReviewHandler>();
    builder.Services.AddScoped<IExamHandler, ExamReportHandler>();
    builder.Services.AddScoped<IExamHandler, ExamExportHandler>();
    builder.Services.AddSingleton(_ => TeachingBundle.LoadEmbedded());
    builder.Services.AddSingleton<ExamTeaching>();
    mcp.WithPrivateCatalog();
}
// Admin console (OpenID Connect + caller management). Registers
// the OIDC slice only when Emenda:Admin:Oidc is fully configured; a missing
// configuration leaves the public API running and the console answers 503.
builder.Services.AddEmendaAdminConsole(builder.Configuration);
AdminStudentDirectory.Register(builder.Services);

// Only the explicit product connection is used; the database must be a
// dedicated Emenda database.
var connectionString = builder.Configuration.GetConnectionString("Emenda");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:Emenda is required. Use a dedicated Emenda database.");
var connectionSource = Environment.GetEnvironmentVariable("ConnectionStrings__Emenda") is null ? "File" : "Environment";
Console.WriteLine($"Emenda configuration: DatabaseConnectionSource={connectionSource}.");
// Normal startup upgrades the database itself. The two commands are kept for existing scripts:
// both run the same upgrade and exit. --writes-stopped and --backup-verified are accepted but no
// longer required; an explicit --database must still match the connected database.
var emptyCommand = args.Length == 1 && args[0] == "--upgrade-empty-db";
var knownCommand = args.Contains("--upgrade-known-db", StringComparer.Ordinal);
if (emptyCommand || knownCommand)
{
    string? expectedDatabase = null;
    var databaseIndex = knownCommand ? Array.IndexOf(args, "--database") : -1;
    if (databaseIndex >= 0)
        expectedDatabase = databaseIndex + 1 < args.Length ? args[databaseIndex + 1] : "";
    var options = new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(connectionString).Options;
    await using var upgradeContext = new MistakeDbContext(options);
    var upgrade = await DatabaseInitializer.UpgradeToTargetAsync(upgradeContext, expectedDatabase);
    Console.WriteLine(upgrade.Upgraded
        ? $"Mistake database upgraded from version {upgrade.FromVersion} to target version {upgrade.ToVersion}; steps: {string.Join(", ", upgrade.Steps)}."
        : $"Mistake database already at target version {upgrade.ToVersion}; nothing written.");
    Console.WriteLine(emptyCommand ? "Mistake empty database upgrade verified." : "Mistake known database upgrade verified.");
    return;
}
var ossConfig = new OssOptions();
builder.Configuration.GetSection("Oss").Bind(ossConfig);
var storagePinned = StorageCutover.CheckDestination(ossConfig, builder.Configuration["Oss:ExpectedImageStore"]);

builder.Services.AddDbContext<MistakeDbContext>(options =>
{
    options.UseNpgsql(connectionString);
});

builder.Services.AddScoped<IMistakeItemRepository, MistakeItemRepository>();
builder.Services.AddScoped<IProcessLogRepository, ProcessLogRepository>();
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<IMistakeDomainService, MistakeDomainService>();

// Preserve logical image references while object families move to their business-owned locations.
builder.Services.AddSingleton<IImageObjectStore>(_ => new S3OssService(ossConfig, ["emenda/", "mistakes/"]));
builder.Services.AddSingleton<IOssService>(sp => new Emenda.Host.Services.Images.LayoutObjectStore(
    new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(connectionString).Options,
    sp.GetRequiredService<IImageObjectStore>()));
builder.Services.AddHostedService<Emenda.Host.Services.Images.ImageRelocationWorker>();
builder.Services.AddHostedService<Emenda.Host.Services.Images.ImageReconciliationWorker>();

// The two upstream services form one pipeline. Partial credentials are a deployment error.
var structaDocLayoutOptions = builder.Configuration.GetSection(StructaDocLayoutOptions.SectionName)
    .Get<StructaDocLayoutOptions>() ?? new();
var extraction = ExtractionOptions.Read(builder.Configuration, structaDocLayoutOptions);
builder.Services.AddHttpClient(StructaDocLayoutClient.HttpClientName, client =>
{
    if (extraction.IsConfigured) client.BaseAddress = new Uri(structaDocLayoutOptions.BaseUrl!);
    // The configurable per-image budget (default 180 s) governs each exchange. The
    // HttpClient timeout is infinite so the framework's 100-second default can never
    // cut a cloud exchange whose own deadline is 120 seconds after its execution slot.
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton(sp =>
{
    var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(StructaDocLayoutClient.HttpClientName);
    return new StructaDocLayoutClient(
        httpClient,
        structaDocLayoutOptions,
        sp.GetRequiredService<ILogger<StructaDocLayoutClient>>());
});
builder.Services.AddSingleton<ILayoutDetectionClient>(sp => sp.GetRequiredService<StructaDocLayoutClient>());
builder.Services.AddSingleton(structaDocLayoutOptions);

// Automatic extraction (StructaDoc layout + paired AI Tutor analysis).
builder.Services.AddExtraction(builder.Configuration, extraction);

// Display variants (thumbnails) for every stored mistake image, including the automatic backfill.
builder.Services.AddSingleton<Emenda.Host.Services.Images.ManagedLegacyImageStore>();
builder.Services.AddHostedService<Emenda.Host.Services.Images.ManagedLegacyImageWorker>();
builder.Services.AddScoped<Emenda.Host.Services.Images.ImageVariantBacklog>();
builder.Services.AddHostedService<Emenda.Host.Services.Images.ImageVariantWorker>();

builder.Services.AddSingleton(new MistakeReadinessSnapshot(
    extraction.IsConfigured, structaDocLayoutOptions.BaseUrl ?? string.Empty));
builder.Services.AddHttpClient(MistakeReadinessProbe.HttpClientName)
    .ConfigureHttpClient(client => client.Timeout = MistakeReadinessProbe.ProbeTimeout);
builder.Services.AddScoped<MistakeReadinessProbe>();


builder.Services.AddScoped<MaterialReview>();
var app = builder.Build();

app.Logger.LogInformation("Mistake Service starting");
app.Logger.LogInformation("Endpoint: HTTP={HttpPort}", httpPort);
{
    var csb = new DbConnectionStringBuilder { ConnectionString = connectionString };
    var pool = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    app.Logger.LogInformation("Database pool: {Pool}", StartupDiagnostics.SummarizePostgreSqlPool(
        pool.MaxPoolSize, pool.MinPoolSize, pool.ConnectionIdleLifetime, pool.ConnectionPruningInterval, pool.Timeout, pool.Pooling));
    app.Logger.LogInformation("Database: PostgreSQL {Host}:{Port}/{Database}", csb["Host"], csb.TryGetValue("Port", out var dbPort) ? dbPort : "5432", csb["Database"]);
}
app.Logger.LogInformation(
    "Layout detection: Enabled={Enabled}, BaseUrl={BaseUrl}, ApiKey={ApiKeyStatus}",
    extraction.IsConfigured,
    structaDocLayoutOptions.BaseUrl ?? "(not configured)",
    extraction.IsConfigured ? StartupDiagnostics.MaskApiKey(structaDocLayoutOptions.ApiKey) : "(capability disabled)");
if (extraction.IsConfigured)
{
    // Read back the actually registered client so the evidence is the wired timeout, not
    // the intended one. Creating a client sends no request.
    using var layoutHttpClient = app.Services.GetRequiredService<IHttpClientFactory>()
        .CreateClient(StructaDocLayoutClient.HttpClientName);
    app.Logger.LogInformation(
        "Layout HTTP budget: PerImageBudgetSeconds={Budget}, MaxConcurrentExchanges={Concurrency}, MaxResponseBytes={MaxResponseBytes}, HttpClientTimeout={Timeout}",
        structaDocLayoutOptions.PerImageBudgetSeconds,
        structaDocLayoutOptions.MaxConcurrentExchanges,
        StructaDocLayoutOptions.MaxResponseBytes,
        layoutHttpClient.Timeout == Timeout.InfiniteTimeSpan ? "Infinite" : layoutHttpClient.Timeout.ToString());
}

{
    var callerOptions = app.Services
        .GetRequiredService<IOptions<ProductCallerAuthenticationOptions>>().Value;
    app.Logger.LogInformation(
        "Product caller authentication: Callers={CallerCount}",
        callerOptions.ValidCallers.Count);
    var adminSettings = app.Services.GetRequiredService<AdminConsoleSettings>();
    app.Logger.LogInformation(
        "Admin console: Available={Available}, Authority={Authority}, MissingKeys={MissingKeys}",
        adminSettings.Available, adminSettings.Available ? adminSettings.Authority : "(not configured)",
        adminSettings.MissingKeys.Count == 0 ? "none" : string.Join(", ", adminSettings.MissingKeys));
}

app.Logger.LogInformation("OSS: Endpoint={Endpoint}, Bucket={Bucket}, Prefixes=emenda/,mistakes/",
    OssEndpoint.Parse(ossConfig.InternalEndpoint).Origin, ossConfig.BucketName);

// Container preflight also checks the registry read-only. Direct --check-config stays offline by default.
var callerStore = app.Services.GetService<DynamicCallerStore>();
var configuredNames = app.Services.GetRequiredService<IOptions<ProductCallerAuthenticationOptions>>()
    .Value.ValidCallers.Select(c => c.Name).ToArray();
if (args is ["--check-config"])
{
    PortalStudentAssertion.CheckConfiguration(app.Configuration);
    AdminStudentDirectory.CheckConfiguration(app.Configuration);
    app.Services.GetRequiredService<IImageObjectStore>();
    app.Services.GetRequiredService<Emenda.Host.Services.Images.ManagedLegacyImageStore>();
    if (app.Configuration.GetValue<bool>("Emenda:Security:DynamicCallers:CheckDatabase"))
        await DynamicCallerStore.InitializeAsync(callerStore, connectionString, configuredNames, checkOnly: true);
    else
        await app.Services.GetRequiredService<CallerRegistry>().ListAsync();
    Console.WriteLine("Emenda configuration valid.");
    return;
}

if (args is ["--check-storage"])
{
    using var check = app.Services.CreateScope();
    await StorageCutover.ValidateAsync(check.ServiceProvider, checkQueues: true);
    Console.WriteLine("Emenda storage references and image queues checked. Verify object contents separately.");
    return;
}

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
    if (dbContext.Database.IsRelational())
    {
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
        await DatabaseInitializer.InitializeAsync(dbContext, loggerFactory);
        if (storagePinned) await StorageCutover.ValidateAsync(scope.ServiceProvider, checkQueues: false);
        await DynamicCallerStore.InitializeAsync(callerStore, connectionString, configuredNames, checkOnly: false);
    }
    else
    {
        // Non-relational providers are only used by the WebApplicationFactory
        // test pipeline; the PostgreSQL upgrade and verification do not apply.
        await dbContext.Database.EnsureCreatedAsync();
    }
}

if (args.FirstOrDefault() == "recover-worksheets")
{
    if (args.Length != 2 || args[1] is not ("audit" or "apply"))
        throw new ArgumentException("Usage: recover-worksheets audit|apply");
    using var scope = app.Services.CreateScope();
    var service = scope.ServiceProvider.GetRequiredService<Emenda.Host.Services.Extraction.ExtractionService>();
    var result = await service.RecoverWorksheetsAsync(args[1] == "apply", CancellationToken.None);
    Console.WriteLine($"Verified {result.Checked}, imported {result.Imported}, skipped with errors {result.Failed}.");
    Environment.ExitCode = result.Failed == 0 ? 0 : 1;
    return;
}

if (args.FirstOrDefault() == "orient-extraction")
{
    if (args.Length != 3 || !Guid.TryParse(args[1], out var jobId) || !int.TryParse(args[2], out var version) || version < 0)
        throw new ArgumentException("Usage: orient-extraction <job-id> <expected-version>");
    using var scope = app.Services.CreateScope();
    var service = scope.ServiceProvider.GetRequiredService<Emenda.Host.Services.Extraction.ExtractionService>();
    var count = await service.CorrectStoredOrientationAsync(jobId, version, CancellationToken.None);
    Console.WriteLine($"Job {jobId:D}: {count} stored page(s) replaced and retired.");
    return;
}

// Product callers present a per-caller credential; health, contract and
// root endpoints stay anonymous.
app.UseMiddleware<ProductCallerAuthenticationMiddleware>();
app.UseMiddleware<McpAccessMiddleware>();
// Admin console session boundary (fixed 401/403 before the console API).
app.UseMiddleware<AdminConsoleSessionMiddleware>();
app.Use(async (http, next) =>
{
    if (http.Request.Path.StartsWithSegments("/api"))
        http.RequestServices.GetRequiredService<MistakeDbContext>().CallerScope =
            http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] as string ?? "";
    try { await next(http); }
    catch (DbUpdateException error) when (!http.Response.HasStarted && error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.CheckViolation, MessageText: "managed_legacy_image_unavailable" })
    {
        http.Response.StatusCode = StatusCodes.Status409Conflict;
        await http.Response.WriteAsJsonAsync(new { success = false, errorKind = "managed_legacy_image_unavailable" });
    }
    catch (DbUpdateException error) when (!http.Response.HasStarted && error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.CheckViolation, MessageText: "extraction_object_retired" })
    {
        http.Response.StatusCode = StatusCodes.Status409Conflict;
        await http.Response.WriteAsJsonAsync(new { success = false, errorCode = "extraction_object_retired",
            message = "题图已退役，请重新读取当前错题。" }, http.RequestAborted);
    }
});
if (gatewayOnly)
{
    app.MapMcp("/api/mcp").WithMetadata(new McpAccessRequired(true));
}
else
{
    app.MapGet("/setup", McpSetupPage.Get);
    app.Services.GetService<McpPairing>()?.Map(app);
    app.MapMcp("/mcp").WithMetadata(new McpAccessRequired(false));
}
app.MapMistakeHttpEndpoints();
// Admin console page, hosted-login protocol endpoints and the caller management API.
app.MapAdminConsole();
app.MapExtractionEndpoints();
app.MapMistakeImageEndpoints();
app.MapPost("/api/repractice/review/{operation}", MaterialReview.InvokeAsync)
    .WithMetadata(new ReviewAccess())
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32 * 1024 * 1024));
app.MapPost("/api/repractice/sources", RepracticeSources.ReadAsync).WithName("HomeworkRepracticeSourcesV1");
app.MapMistakeContractEndpoints();
// Health endpoints (IKJFIX): anonymous, outside the /api group.
app.MapMistakeHealthEndpoints();
app.MapGet("/", () => "Mistake WebAPI host is running.");


app.Run();

// Make Program class public for integration tests (WebApplicationFactory<Program>)
public partial class Program;
