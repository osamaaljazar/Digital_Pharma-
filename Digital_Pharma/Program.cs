using DB.DBB;
using Azure.Identity;
using Digital_Pharma.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Diagnostics;
using System.Security.Claims;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();
const string defaultProtectionApplication = "DigitalPharma.FieldEncryption.v1";
var protectionApplication = builder.Configuration["DataProtection:ApplicationName"] ?? defaultProtectionApplication;
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName(protectionApplication);
var configuredKeyPath = builder.Configuration["DataProtection:KeyPath"];
var blobUri = builder.Configuration["DataProtection:BlobUri"];
var vaultKeyUri = builder.Configuration["DataProtection:VaultKeyUri"];
if (builder.Environment.IsProduction() &&
    !string.IsNullOrWhiteSpace(builder.Configuration["CONTAINER_APP_NAME"]) &&
    (string.IsNullOrWhiteSpace(blobUri) || string.IsNullOrWhiteSpace(vaultKeyUri)))
    throw new InvalidOperationException("Azure Container Apps production requires a persistent Blob Storage and Key Vault key ring.");

if (!string.IsNullOrWhiteSpace(blobUri) || !string.IsNullOrWhiteSpace(vaultKeyUri))
{
    if (!Uri.TryCreate(blobUri, UriKind.Absolute, out var blob) || blob.Scheme != Uri.UriSchemeHttps ||
        !Uri.TryCreate(vaultKeyUri, UriKind.Absolute, out var vaultKey) || vaultKey.Scheme != Uri.UriSchemeHttps ||
        vaultKey.Segments.Length != 3 || vaultKey.Segments[1] != "keys/" ||
        !string.IsNullOrEmpty(blob.Query) || !string.IsNullOrEmpty(vaultKey.Query))
        throw new InvalidOperationException("Configure an HTTPS key-ring blob URI and a versionless HTTPS Key Vault key URI.");

    var identityClientId = builder.Configuration["DataProtection:ManagedIdentityClientId"];
    var identity = string.IsNullOrWhiteSpace(identityClientId)
        ? ManagedIdentityId.SystemAssigned
        : ManagedIdentityId.FromUserAssignedClientId(identityClientId);
    var credential = new ManagedIdentityCredential(identity);
    dataProtection.PersistKeysToAzureBlobStorage(blob, credential)
        .ProtectKeysWithAzureKeyVault(vaultKey, credential);
}
else if (!string.IsNullOrWhiteSpace(configuredKeyPath))
{
    var keyDirectory = new DirectoryInfo(Path.GetFullPath(configuredKeyPath));
    keyDirectory.Create();
    dataProtection.PersistKeysToFileSystem(keyDirectory);
}
builder.Services.AddSingleton<FieldEncryptionService>();
builder.Services.AddScoped<SensitiveDataMigrator>();
builder.Services.AddScoped<AccountPasswordService>();
builder.Services.AddScoped<PasswordResetEmailService>();
builder.Services.AddScoped<HealthReviewEngine>();
builder.Services.AddScoped<HealthPageService>();
builder.Services.AddScoped<VisitReportPdf>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<PatientAlertService>();
builder.Services.AddHttpClient<IDrugLabelClient,DrugLabelClient>(client=> {client.Timeout=TimeSpan.FromSeconds(12);client.MaxResponseContentBufferSize=8*1024*1024;});
builder.Services.AddHttpClient<MedicationPackageImage>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
});
builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Home/Auth";
        options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        options.Cookie.Name = "DigitalPharma.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromMinutes(60);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = async context =>
        {
            var db = context.HttpContext.RequestServices.GetRequiredService<PharmaDbContext>();
            var id = int.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var parsed) ? parsed : 0;
            var account = await AccountRoles.AuthenticationFields(db.Users.AsNoTracking().Where(u => u.Id == id)).SingleOrDefaultAsync();
            var cookieVersion = int.TryParse(context.Principal?.FindFirstValue("session_version"), out var version) ? version : -1;
            if (account == null || !account.EmailConfirmed || account.LockoutEnd > DateTimeOffset.UtcNow || cookieVersion != account.SessionVersion)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync();
                return;
            }
            // Rebuild roles from trusted database state on every request, including existing cookies.
            context.ReplacePrincipal(await AccountRoles.PrincipalAsync(account, db));
        };
    });
builder.Services.AddAuthorization(options => options.FallbackPolicy =
    new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("medicationImages", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("accounts", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("passwordRecovery", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 6, Window = TimeSpan.FromMinutes(15), QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("emailCode", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 24, Window = TimeSpan.FromMinutes(5), QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("azureSpeech", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 8, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));
    options.AddPolicy("aiChat", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? context.Connection.RemoteIpAddress?.ToString()
            ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 15, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        await context.HttpContext.Response.WriteAsync("محاولات كثيرة. يرجى الانتظار دقيقة ثم المحاولة مجدداً.", cancellationToken);
    };
});

// DbContext
var connectionString = builder.Configuration.GetConnectionString("DigitalPharmaDB");
var databaseName = builder.Configuration["Database:NameOverride"];
if (!string.IsNullOrWhiteSpace(databaseName))
{
    var connection = new SqlConnectionStringBuilder(connectionString);
    if (string.IsNullOrWhiteSpace(connection.DataSource) ||
        string.Equals(connection.InitialCatalog, databaseName, StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(blobUri) || string.IsNullOrWhiteSpace(protectionApplication) ||
        protectionApplication == defaultProtectionApplication)
        throw new InvalidOperationException("A fresh database requires a different catalog and an isolated persistent Data Protection application.");
    connection.InitialCatalog = databaseName;
    connectionString = connection.ConnectionString;
}
builder.Services.AddDbContext<PharmaDbContext>(options =>
    options.UseSqlServer(
        connectionString,
        sql => sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)
    ));

// Services
builder.Services.AddScoped<OpenFdaService>();
builder.Services.AddHttpClient("AzureSpeech", client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddHttpClient<OpenFdaService>(client => client.Timeout = TimeSpan.FromSeconds(10));

builder.Services.AddHttpClient<GeminiAiService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(25);
    client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
});

var app = builder.Build();
if (!string.IsNullOrWhiteSpace(blobUri))
{
    var requiredKey = builder.Configuration["DataProtection:RequiredKeyId"];
    if (!string.IsNullOrWhiteSpace(requiredKey) &&
        (!Guid.TryParse(requiredKey, out var requiredKeyId) ||
         !app.Services.GetRequiredService<IKeyManager>().GetAllKeys().Any(key => key.KeyId == requiredKeyId && !key.IsRevoked)))
        throw new InvalidOperationException("The persistent key ring does not contain the required production key.");

    var protector = app.Services.GetRequiredService<IDataProtectionProvider>()
        .CreateProtector("DigitalPharma.KeyRingStartupCheck.v1");
    const string startupProbe = "key-ring-ready";
    if (protector.Unprotect(protector.Protect(startupProbe)) != startupProbe)
        throw new InvalidOperationException("The persistent Data Protection key ring is unavailable.");
}
if (builder.Configuration.GetValue<bool>("Database:ApplyMigrations"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<PharmaDbContext>();
    await database.Database.MigrateAsync();
}

if (args.Contains("--encrypt-sensitive-data"))
{
    if (!args.Contains("--confirm"))
    {
        Console.WriteLine("ENCRYPTION_NOT_STARTED: rerun with --encrypt-sensitive-data --confirm after taking a database and key-ring backup.");
        Environment.ExitCode = 2;
        return;
    }
    using var scope = app.Services.CreateScope();
    var migrator = scope.ServiceProvider.GetRequiredService<SensitiveDataMigrator>();
    var changed = await migrator.EncryptLegacyValuesAsync();
    Console.WriteLine($"SENSITIVE_DATA_ENCRYPTED: values={changed}");
    return;
}
if (args.Contains("--test-gemini"))
{
    using var scope = app.Services.CreateScope();
    var gemini = scope.ServiceProvider.GetRequiredService<GeminiAiService>();
    var result = await gemini.TestConnectionAsync();
    Console.WriteLine(result.Success
        ? $"GEMINI_CONNECTION_OK: model={result.Model}"
        : $"GEMINI_CONNECTION_FAILED: {result.Message}");
    Environment.ExitCode = result.Success ? 0 : 2;
    return;
}

if (args.Contains("--test-gemini-drug"))
{
    using var scope = app.Services.CreateScope();
    var gemini = scope.ServiceProvider.GetRequiredService<GeminiAiService>();
    var json = await gemini.GetDrugInfoAsync("Omeprazole", null, null);
    using var document = System.Text.Json.JsonDocument.Parse(json);
    var root = document.RootElement;
    var valid = !root.TryGetProperty("__error", out _)
        && root.TryGetProperty("purpose", out var purpose)
        && !string.IsNullOrWhiteSpace(purpose.GetString());
    Console.WriteLine(valid
        ? "GEMINI_DRUG_INFO_OK: Omeprazole"
        : "GEMINI_DRUG_INFO_FAILED: response did not contain the required fields.");
    Environment.ExitCode = valid ? 0 : 2;
    return;
}

if (args.Contains("--grant-admin"))
{
    var position = Array.IndexOf(args, "--grant-admin");
    if (position + 1 >= args.Length) throw new ArgumentException("Specify an existing account email.");
    using var scope=app.Services.CreateScope();
    var db=scope.ServiceProvider.GetRequiredService<PharmaDbContext>();
    var email=args[position+1].Trim().ToLowerInvariant();
    var matches=await db.Users.Where(u=>u.Email.ToLower()==email).ToListAsync();
    if(matches.Count!=1) { Console.WriteLine("ADMIN_NOT_ASSIGNED: create the intended account first, then rerun this local command."); Environment.ExitCode=2; return; }
    matches[0].IsAdmin=true;
    await db.SaveChangesAsync();
    Console.WriteLine("ADMIN_ASSIGNED: existing account updated.");
    return;
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(errorApp => errorApp.Run(context =>
    {
        var legacyDataUnavailable = context.Features.Get<IExceptionHandlerFeature>()?.Error
            is ProtectedDataUnavailableException;
        var status = legacyDataUnavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
        var title = legacyDataUnavailable ? "تعذّر تحميل بعض السجلات المحفوظة" : "تعذّر تحميل الصفحة";
        var reference = System.Net.WebUtility.HtmlEncode(context.TraceIdentifier);
        var wantsHtml = context.Request.GetTypedHeaders().Accept?.Any(type => type.MediaType == "text/html" && type.Quality != 0) == true;
        return (wantsHtml
            ? Results.Content($"""
                <!doctype html><html lang="ar" dir="rtl"><meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>{title} | دوائي</title>
                <body style="margin:0;padding:2rem;background:#141929;color:#f1f7ff;font:1rem system-ui,sans-serif">
                <main style="max-width:36rem;margin:10vh auto;padding:2rem;border:1px solid #354861;border-radius:1.25rem;background:#172438">
                <h1>{title}</h1><p>رقم الطلب <bdi>{reference}</bdi></p>
                <a style="color:#8fe2dd" href="/Home/Account">العودة إلى حسابي</a></main></body></html>
                """, "text/html; charset=utf-8", statusCode: status)
            : Results.Problem(title: title, statusCode: status,
                extensions: new Dictionary<string, object?> { ["requestId"] = context.TraceIdentifier }))
            .ExecuteAsync(context);
    }));
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.User.HasClaim("account_completion", "required"))
    {
        var controller = context.GetRouteValue("controller") as string;
        var action = context.GetRouteValue("action") as string;
        if (!string.Equals(controller, "Home", StringComparison.OrdinalIgnoreCase) ||
            !(string.Equals(action, "CompleteAccount", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(action, "Logout", StringComparison.OrdinalIgnoreCase)))
        {
            var links = context.RequestServices.GetRequiredService<LinkGenerator>();
            context.Response.Redirect(links.GetPathByAction(context, "CompleteAccount", "Home")!);
            return;
        }
    }
    await next(context);
});
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Auth}/{id?}");

// Anonymous endpoint used by the container platform to verify that the process is healthy.
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.Run();
