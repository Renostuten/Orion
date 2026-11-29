using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Orion.Api;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure;
using Orion.Worker;

var toolMode = args.FirstOrDefault() == "github-tool";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = toolMode ? [] : args,
    ContentRootPath = AppContext.BaseDirectory
});
if (toolMode)
{
    var gh = args.ElementAtOrDefault(1) ?? throw new InvalidOperationException("GitHub CLI path is required.");
    await new GitHubTool(new GitHubTicket(builder.Configuration), gh).Serve();
    return;
}

var config = builder.Configuration;
var connection = config.GetConnectionString("Orion") ?? throw new InvalidOperationException("Set ConnectionStrings__Orion using the startup script.");
var dashboardKey = RequireSecret("Orion:DashboardKey");
var eventKey = RequireSecret("Orion:EventKey");
if (Matches(dashboardKey, eventKey))
    throw new InvalidOperationException("Dashboard and ingestion credentials must be distinct.");

builder.WebHost.UseUrls(config["Orion:Listen"] ?? "http://127.0.0.1:5180");
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 196_608);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(25));
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
builder.Services.AddDbContext<OrionDb>(options => options.UseNpgsql(connection));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WorkerState>();
builder.Services.AddSingleton<GitHubTicket>();
builder.Services.AddScoped<AutomationService>();
builder.Services.AddScoped<Queries>();
builder.Services.AddScoped<DeveloperQueries>();
builder.Services.AddScoped<DevelopmentService>();
builder.Services.AddSingleton<DevelopmentCatalog>();
builder.Services.AddSingleton<IDevelopmentSandbox, DockerDevelopmentSandbox>();
builder.Services.AddSingleton<IDevelopmentEnvironment>(services => services.GetRequiredService<IDevelopmentSandbox>());
builder.Services.AddSingleton<IDevelopmentInference, OllamaDevelopment>();
builder.Services.AddSingleton<ILocalModels>(services => services.GetRequiredService<IDevelopmentInference>());
builder.Services.AddSingleton<CodexCli>();
builder.Services.AddSingleton<ICodexDevelopmentConfiguration>(services => services.GetRequiredService<CodexCli>());
builder.Services.AddSingleton<ICodexProcessFactory>(services => services.GetRequiredService<CodexCli>());
builder.Services.AddSingleton<IExecutionProvider, HermesExecutionProvider>();
builder.Services.AddSingleton<IExecutionProvider, LocalDevelopmentProvider>();
builder.Services.AddScoped<SystemStatus>();
builder.Services.AddSingleton<IUpdates, LiveUpdates>();
builder.Services.AddHostedService<ExecutionWorker>();
builder.Services.AddHttpClient<IHermes, HermesClient>(client => HermesClient.Configure(client, config))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
ConfigureOllama("ollama", Timeout.InfiniteTimeSpan);
ConfigureOllama("ollama-developer", Timeout.InfiniteTimeSpan);
void ConfigureOllama(string name, TimeSpan timeout)
{
    builder.Services.AddHttpClient(name, client =>
    {
        var endpoint = new Uri(config["Ollama:BaseUrl"] ?? "http://127.0.0.1:11434/");
        if (!endpoint.IsLoopback || endpoint.Scheme is not ("http" or "https") || endpoint.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
            throw new InvalidOperationException("Ollama:BaseUrl must be a loopback HTTP(S) origin.");
        client.BaseAddress = endpoint;
        client.Timeout = timeout;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
}
builder.Services.AddSignalR();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "orion.session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(12);
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
if (config["Orion:DataProtection"] is { } keys)
{
    var protection = builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(Directory.CreateDirectory(keys)).SetApplicationName("Orion");
    if (OperatingSystem.IsWindows())
        protection.ProtectKeysWithDpapi();
}
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new() { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    options.AddFixedWindowLimiter("events", limit => { limit.PermitLimit = 120; limit.Window = TimeSpan.FromMinutes(1); });
});

var app = builder.Build();
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto });
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; object-src 'none'; base-uri 'self'";
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) &&
            ctx.Request.Path != "/api/events/ingest" && ctx.Request.Headers["X-Orion-Request"] != "1")
        {
            ctx.Response.StatusCode = 403;
            return;
        }
    }

    try { await next(ctx); }
    catch (ValidationFailure ex) when (!ctx.Response.HasStarted)
    {
        await Results.Problem(ex.Message, statusCode: 400).ExecuteAsync(ctx);
    }
    catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
    {
        await Results.Problem("Invalid request.", statusCode: ex.StatusCode).ExecuteAsync(ctx);
    }
    catch (Exception ex) when (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError("ORION request failed ({ExceptionType}).", ex.GetType().Name);
        await Results.Problem("The backend could not complete this request.", statusCode: 500).ExecuteAsync(ctx);
    }
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapPost("/api/session", async (Login login, HttpContext ctx) =>
{
    if (!Matches(login.Key, dashboardKey))
        return Results.Unauthorized();
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner")], CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(new ClaimsPrincipal(identity));
    return Results.NoContent();
}).RequireRateLimiting("login");
app.MapGet("/api/session", () => Results.NoContent()).RequireAuthorization();
app.MapPost("/api/session/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync();
    return Results.NoContent();
}).RequireAuthorization();

app.MapPost("/api/events/ingest", async (HttpContext ctx, AutomationService service, CancellationToken ct) =>
{
    var header = ctx.Request.Headers.Authorization.ToString();
    if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || !Matches(header[7..], eventKey))
        return Results.Unauthorized();
    if (!ctx.Request.HasJsonContentType())
        return Results.StatusCode(415);
    EventInput? input;
    try { input = await ctx.Request.ReadFromJsonAsync<EventInput>(ct); }
    catch (JsonException) { return Results.Problem("Invalid event JSON.", statusCode: 400); }
    if (input is null)
        return Results.Problem("An event object is required.", statusCode: 400);
    var receipt = await service.Ingest(input, ct);
    return Results.Json(receipt, statusCode: receipt.Duplicate ? 200 : 202);
}).RequireRateLimiting("events");

var api = app.MapGroup("/api").RequireAuthorization();
api.MapDeveloper();
api.MapGet("/overview", (Queries q, CancellationToken ct) => q.Overview(ct));
api.MapGet("/system", (SystemStatus system, CancellationToken ct) => system.Read(ct));
api.MapGet("/automations", (Queries q, CancellationToken ct) => q.Automations(ct));
api.MapPost("/automations", async (AutomationInput input, AutomationService service, CancellationToken ct) =>
{
    var automation = (await service.Save(null, input, ct))!;
    return Results.Created($"/api/automations/{automation.Id}", automation);
});
api.MapGet("/automations/{id:guid}", async (Guid id, OrionDb db, CancellationToken ct) =>
    await db.Automations.FindAsync([id], ct) is { } automation ? Results.Ok(automation) : Results.NotFound());
api.MapPut("/automations/{id:guid}", async (Guid id, AutomationInput input, AutomationService service, CancellationToken ct) =>
    await service.Save(id, input, ct) is { } saved ? Results.Ok(saved) : Results.NotFound());
api.MapPost("/automations/{id:guid}/run", async (Guid id, AutomationService service, CancellationToken ct) =>
{
    var run = await service.Manual(id, ct);
    return run is null ? Results.NotFound() : Results.Accepted($"/api/executions/{run.Id}", new { run.Id });
});
api.MapGet("/executions", (int? page, int? size, string? search, RunStatus? status, Trigger? trigger, Queries q,
    CancellationToken ct) => q.History(page ?? 1, size ?? 15, search, status, trigger, ct));
api.MapGet("/executions/{id:guid}", async (Guid id, Queries q, CancellationToken ct) =>
    await q.Detail(id, ct) is { } run ? Results.Ok(run) : Results.NotFound());
api.MapPost("/executions/{id:guid}/cancel", async (Guid id, AutomationService service, CancellationToken ct) =>
    await service.Cancel(id, ct) ? Results.Accepted() : Results.Conflict());
api.MapGet("/events", (int? page, Queries q, CancellationToken ct) => q.Events(page ?? 1, ct));
api.MapGet("/events/{id:guid}", async (Guid id, Queries q, CancellationToken ct) =>
    await q.EventDetail(id, ct) is { } incoming ? Results.Ok(incoming) : Results.NotFound());
api.MapPost("/events/test", async (AutomationService service, CancellationToken ct) =>
    Results.Json(await service.TestEvent(ct), statusCode: 202));
app.MapHub<OrionHub>("/live");

var frontend = config["Orion:Frontend"] ?? Path.GetFullPath("web/dist");
if (Directory.Exists(frontend))
{
    var files = new PhysicalFileProvider(frontend);
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
}
else
{
    app.MapGet("/", () => Results.Text("Build the dashboard with Start-Orion.ps1.", statusCode: 503));
}

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<OrionDb>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<AutomationService>().Seed(CancellationToken.None);
}
await app.RunAsync();

string RequireSecret(string name) => config[name] is { Length: >= 32 } value ? value :
    throw new InvalidOperationException($"Set {name.Replace(":", "__")} to a secret of at least 32 characters.");

static bool Matches(string? value, string expected) => value is not null && CryptographicOperations.FixedTimeEquals(
    SHA256.HashData(Encoding.UTF8.GetBytes(value)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

record Login(string? Key);
