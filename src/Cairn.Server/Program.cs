using System.Net;
using System.Threading.RateLimiting;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Extensions;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Vault;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Validation.AspNetCore;

var maintenanceCommand = ServerCommands.IsMaintenance(args);
var builder = WebApplication.CreateBuilder(maintenanceCommand ? [] : args);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("OpenIddict", LogLevel.Warning);
var config = builder.Configuration;
if (maintenanceCommand) return await ServerCommands.RunAsync(args, config);
var frontend = FrontendAssets.Discover(builder.Environment.ContentRootPath, config);
builder.Services.AddSingleton(frontend);
var auth = PersonalAuthOptions.Read(config);
_ = ExternalAuthOutboundOptions.Read(config);
var siteOrigin = CanonicalOriginResolver.ReadOrigin(config, "CAIRN_SITES_BASE_URL")
    ?? CanonicalOriginResolver.ReadOrigin(config, "Sites:BaseUrl");
config["Sites:BaseUrl"] = siteOrigin;
if (config["CAIRN_SITES_WILDCARD_ENABLED"] is { } wildcard) config["Sites:WildcardEnabled"] = wildcard;
new Cairn.Server.Sites.SiteHostPolicy(config).ValidateConfiguration();

var configuredStorage = ServerStorage.Open(config);
var dataDir = configuredStorage.DataPath;
using var dataLock = DataDirectory.Acquire(dataDir);
if (BackupStore.RestoreInterrupted(dataDir))
    throw new InvalidOperationException("An interrupted restore requires recovery before starting Cairn.");
var keys = configuredStorage.KeyPath;
DataDirectory.CreatePrivate(keys);
DataDirectory.CreatePrivate(configuredStorage.BlobPath);
config["DataProtection:KeyPath"] = keys;
config["Blob:RootPath"] = configuredStorage.BlobPath;
if (!string.IsNullOrWhiteSpace(config["DEEPSEEK_API_KEY"])) config["DeepSeek:ApiKey"] = config["DEEPSEEK_API_KEY"];

var instance = ServerInstanceSettings.Read(dataDir);
var port = config.GetValue("CAIRN_PORT", instance.Port);
var proxyPort = config.GetValue<int?>("CAIRN_PROXY_PORT");
var configuredBindHost = config["CAIRN_BIND_HOST"];
var hostManaged = !string.IsNullOrWhiteSpace(configuredBindHost)
    || !string.IsNullOrWhiteSpace(config["CAIRN_ALLOW_LAN_HTTP"]);
var usePersistedLan = !hostManaged && instance.LanEnabled == true;
var bindHost = !string.IsNullOrWhiteSpace(configuredBindHost)
    ? configuredBindHost
    : (usePersistedLan ? IPAddress.Any : IPAddress.Loopback).ToString();
if (usePersistedLan) config["CAIRN_ALLOW_LAN_HTTP"] = "true";
if (port is < 1 or > 65535 || !IPAddress.TryParse(bindHost, out var bindAddress))
    throw new InvalidOperationException("CAIRN_BIND_HOST must be an IP address and CAIRN_PORT must be between 1 and 65535.");
var pinned = config["CAIRN_PORT"] is not null;
if (proxyPort is < 1 or > 65535 || (pinned && proxyPort == port))
    throw new InvalidOperationException("CAIRN_PROXY_PORT must be a distinct port between 1 and 65535.");
using var proxyListener = proxyPort is { } dedicatedPort
    ? ListenerPort.Reserve(bindAddress, dedicatedPort, null, pinned: true)
    : null;
using var listener = ListenerPort.Reserve(bindAddress, port, proxyPort, pinned);
port = listener.Port;
using var startup = new ServerStopSignal(config.GetValue<bool>("CAIRN_STOP_ON_STDIN"));
await using var postgres = await EmbeddedPostgres.StartAsync(configuredStorage, config, startup.Token);
var storage = postgres?.Storage ?? configuredStorage;
await ExternalPostgres.ValidateAsync(storage, startup.Token);
// The explicit Cairn listeners also define the ports eligible for direct loopback bootstrap.
builder.WebHost.PreferHostingUrls(false);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(bindAddress, port);
    if (proxyPort is { } dedicated) options.Listen(bindAddress, dedicated);
});
builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportOptions>(options =>
{
    var bind = options.CreateBoundListenSocket;
    options.CreateBoundListenSocket = endpoint => listener.Take(endpoint)
        ?? proxyListener?.Take(endpoint) ?? bind(endpoint);
});
config["CAIRN_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
var proxies = (config["CAIRN_KNOWN_PROXIES"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
    .Select(value =>
    {
        if (value.Contains('/'))
        {
            var network = System.Net.IPNetwork.Parse(value);
            return network.BaseAddress.IsIPv4MappedToIPv6 && network.PrefixLength >= 96
                ? new System.Net.IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96)
                : network;
        }
        var address = RequestTransport.Normalize(IPAddress.Parse(value))!;
        return new System.Net.IPNetwork(address, address.GetAddressBytes().Length * 8);
    }).ToArray();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var proxy in proxies) options.KnownIPNetworks.Add(proxy);
});

var lanListening = !IPAddress.IsLoopback(RequestTransport.Normalize(bindAddress)!);
var lanHttpEnabled = config.GetValue<bool>("CAIRN_ALLOW_LAN_HTTP");
instance = instance with { Port = port, EffectiveLanEnabled = lanListening && lanHttpEnabled };
builder.Services.AddSingleton(instance);
builder.Services.AddSingleton(new LanAccessState(storage, instance, hostManaged,
    lanListening, lanHttpEnabled));
builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<BackupStore>();
builder.Services.AddSingleton<VaultPolicy>();
builder.Services.AddScoped<VaultMaintenance>();
builder.Services.AddSingleton<VaultKeys>();
builder.Services.AddScoped<VaultSetup>();
builder.Services.AddScoped<VaultApi>();
builder.Services.AddHostedService<VaultCleanup>();
var controlReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
builder.Services.AddSingleton(controlReady);
builder.Services.AddHostedService<ControlPlane>();
builder.Services.AddSingleton(_ => Npgsql.NpgsqlDataSource.Create(storage.Connection));
builder.Services.AddDbContext<CairnDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<Npgsql.NpgsqlDataSource>()).UseOpenIddict());
builder.Services.AddDataProtection().SetApplicationName("Cairn.Server").PersistKeysToFileSystem(new DirectoryInfo(keys));
builder.Services.AddSingleton(auth);
builder.Services.AddCairnIdentity(config);
builder.Services.AddCairnModules(config);
builder.Services.AddCairnMcp();
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder()
    .RequireAssertion(context => context.User.Identity?.IsAuthenticated == true
        || context.Resource is HttpContext http
            && http.GetEndpoint()?.Metadata.GetMetadata<PublicSurfaceAttribute>() is not null)
    .Build())
    .AddPolicy(McpAuthConstants.PolicyName, policy => policy
        .AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(context => McpAuthConstants.IsAuthorizedMcpPrincipal(context.User)));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    foreach (var (name, permits) in new[] { ("auth", 20), ("task-read", 300), ("task-write", 120), ("analytics", 60), ("admin-write", 60), ("compare", 120), ("discussion-read", 300), ("discussion-write", 120), ("vault-cli", 120) })
        options.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1) }));
});

await using var app = builder.Build();
using var appShutdown = startup.Token.Register(app.Lifetime.StopApplication);
app.Use((context, next) =>
{
    RequestTransport.Capture(context, proxies, proxyPort);
    if (context.Request.Path.StartsWithSegments("/v1/auth") || context.Request.Path.StartsWithSegments("/v1/vault"))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Task.CompletedTask;
        });
    }
    if (DiagnosticSanitizer.SuppressRequestDetails(context.Request))
    {
        if (context.Request.Path.StartsWithSegments("/v1/vault"))
            context.Features.Set(VaultQuery.From(context.Request.Query));
        else
        {
            OidcRequest.Capture(context);
            ExternalAuthDeleteOptions.Capture(context);
        }
        context.Request.QueryString = QueryString.Empty;
    }
    return next(context);
});
if (proxies.Length > 0) app.UseForwardedHeaders();
app.Use((context, next) =>
{
    if (context.Request.IsHttps)
        context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
    return next(context);
});
app.UseMiddleware<SurfaceIsolation>();
app.Use((context, next) =>
{
    if (OidcRequest.IsCallbackPath(context.Request.Path, out _))
        OidcAuthController.PrepareCallback(context);
    return next(context);
});
frontend.UseStaticFiles(app);
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (context.Features.Get<RequestTransport>() is { IsDirectLoopback: true }
        && (request.Path.StartsWithSegments("/v1") || request.Path.StartsWithSegments("/mcp")
            || request.Path.StartsWithSegments("/connect"))
        && context.RequestServices.GetRequiredService<CanonicalOriginResolver>().ForRequest(request) is null)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next(context);
});
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<WriteFreezeMiddleware>();
app.Use(async (context, next) =>
{
    var isToken = context.Request.Path.StartsWithSegments("/connect/token");
    var isDeviceStart = context.Request.Path.StartsWithSegments("/v1/auth/device-login/start");
    if (isToken || isDeviceStart)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var size = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false }) size.MaxRequestBodySize = isDeviceStart ? 4 * 1024 : 16 * 1024;
        if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.ContainsKey("Sec-Fetch-Site")
            || context.Request.Headers.ContainsKey("Cookie") || context.Request.Headers.ContainsKey("Authorization"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<OwnerRequestGuard>();
app.UseMiddleware<AuditMiddleware>();
app.MapControllers();
VaultApi.Map(app);
app.MapPost("/connect/token", () => Results.NotFound()).WithMetadata(new PublicSurfaceAttribute())
    .RequireRateLimiting("auth");
app.MapMcp("/mcp").RequireAuthorization(McpAuthConstants.PolicyName);
app.MapGet("/health/live", () => Results.Ok(new { status = "live" })).WithMetadata(new PublicSurfaceAttribute());
frontend.MapWorkbench(app, config.GetValue("CAIRN_DEMO_STUDIO_ENABLED", false));

await using (var scope = app.Services.CreateAsyncScope())
{
    await StartupInitialization.InitializeAsync(scope.ServiceProvider, app.Lifetime.ApplicationStopping);
    var db = scope.ServiceProvider.GetRequiredService<CairnDbContext>();
    await app.Services.GetRequiredService<VaultPolicy>().InitializeAsync(db, startup.Token);
    var vault = await db.Set<VaultState>().AsNoTracking().SingleOrDefaultAsync(startup.Token);
    if (vault?.SlotId != null)
    {
        try { app.Services.GetRequiredService<VaultKeys>().Reconcile(vault); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            app.Logger.LogWarning("Vault rotation requires host attention.");
        }
    }
}
await app.StartAsync(startup.Token);
try
{
    instance.Save(dataDir);
    controlReady.SetResult();
    var shutdown = app.WaitForShutdownAsync();
    if (postgres is not null)
    {
        var databaseExit = postgres.WaitForExitAsync(app.Lifetime.ApplicationStopping);
        if (await Task.WhenAny(shutdown, databaseExit) == databaseExit && !app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            app.Logger.LogCritical("Embedded PostgreSQL stopped unexpectedly.");
            app.Lifetime.StopApplication();
            await shutdown;
            return 1;
        }
    }
    await shutdown;
}
finally
{
    if (!app.Lifetime.ApplicationStopped.IsCancellationRequested) await app.StopAsync();
}
return 0;

public partial class Program;
