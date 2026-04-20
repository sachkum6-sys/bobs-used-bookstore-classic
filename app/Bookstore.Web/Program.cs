using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bookstore.Domain;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using BobsBookstoreClassic.Data;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using LogLevel = NLog.LogLevel;

// ---------------------------------------------------------------------------
// 1. LOGGING SETUP (migrated from LoggingSetup.ConfigureLogging)
//    NLog is configured programmatically before the host is built so that
//    log messages emitted during startup are captured.
// ---------------------------------------------------------------------------
var nlogConfig = new LoggingConfiguration();

// The logging target (AWS CloudWatch vs local debugger) is determined by the
// same "Services/LoggingService" setting used in the original LoggingSetup.
// At this point the full IConfiguration is not yet available, so we read
// directly from the environment / appsettings key via a temporary config.
var earlyConfig = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
    .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

NLog.Targets.Target nlogTarget;
if (earlyConfig["Services/LoggingService"] == "aws")
{
    nlogTarget = new AWSTarget { LogGroup = "BobsBookstoreClassic" };
}
else
{
    nlogTarget = new DebuggerTarget();
}

nlogConfig.AddTarget("logging", nlogTarget);
nlogConfig.LoggingRules.Add(new LoggingRule("*", LogLevel.Info, nlogTarget));
LogManager.Configuration = nlogConfig;

// ---------------------------------------------------------------------------
// 2. CONFIGURATION SETUP (migrated from ConfigurationSetup.ConfigureConfiguration)
//    AWS SSM parameters are loaded into a temporary in-memory dictionary and
//    then added to the IConfiguration pipeline.  The same conditional logic
//    from the original ConfigurationSetup is preserved.
// ---------------------------------------------------------------------------
var ssmOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

try
{
    var rootPath = "/" + "BobsBookstoreClassic";

    if (earlyConfig["Services/Database"] == "aws")
    {
        using var ssmClient = new AmazonSimpleSystemsManagementClient();
        var req = new GetParameterRequest
        {
            Name = $"{rootPath}/Database/ConnectionStrings/BookstoreDatabaseConnection"
        };
        var resp = ssmClient.GetParameterAsync(req).GetAwaiter().GetResult();
        var normalised = resp.Parameter.Name.Replace($"{rootPath}/Database/", string.Empty);
        ssmOverrides[normalised] = resp.Parameter.Value;
    }

    if (earlyConfig["Services/Authentication"] == "aws")
    {
        using var ssmClient = new AmazonSimpleSystemsManagementClient();
        var req = new GetParametersByPathRequest { Path = $"{rootPath}/Authentication/", Recursive = true };
        var resp = ssmClient.GetParametersByPathAsync(req).GetAwaiter().GetResult();
        foreach (var p in resp.Parameters)
        {
            ssmOverrides[p.Name.Replace($"{rootPath}/", string.Empty)] = p.Value;
        }
    }

    if (earlyConfig["Services/FileService"] == "aws")
    {
        using var ssmClient = new AmazonSimpleSystemsManagementClient();
        var req = new GetParametersByPathRequest { Path = $"{rootPath}/Files/", Recursive = true };
        var resp = ssmClient.GetParametersByPathAsync(req).GetAwaiter().GetResult();
        foreach (var p in resp.Parameters)
        {
            ssmOverrides[p.Name.Replace($"{rootPath}/", string.Empty)] = p.Value;
        }
    }
}
catch (Exception ex)
{
    // Non-fatal: SSM parameters are optional in local / non-AWS environments.
    LogManager.GetCurrentClassLogger().Warn(ex, "SSM parameter loading skipped or partially failed.");
}

// ---------------------------------------------------------------------------
// 3. HOST BUILDER
//    Uses WebApplication.CreateBuilder() (minimal hosting model, .NET 8).
//    Autofac replaces the built-in DI container via UseServiceProviderFactory.
// ---------------------------------------------------------------------------
var builder = WebApplication.CreateBuilder(args);

// Merge SSM overrides into the configuration pipeline.
if (ssmOverrides.Count > 0)
{
    builder.Configuration.AddInMemoryCollection(ssmOverrides);
}

// ---------------------------------------------------------------------------
// 4. LOGGING (migrated from LoggingSetup.ConfigureLogging)
//    Wire the already-initialised NLog configuration into the ASP.NET Core
//    logging pipeline so that framework log messages also flow through NLog.
// ---------------------------------------------------------------------------
builder.Logging
    .ClearProviders()
    .AddNLog(nlogConfig);

// ---------------------------------------------------------------------------
// 5. AUTOFAC SERVICE PROVIDER FACTORY
//    Preserves Autofac as the DI container (do NOT replace with built-in DI).
//    ConfigureContainer<ContainerBuilder> is called after ConfigureServices.
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

// ---------------------------------------------------------------------------
// 6. MVC SERVICES + GLOBAL FILTERS
//    Migrated from:
//      - Global.asax.cs  → AreaRegistration.RegisterAllAreas()
//      - FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters)
// ---------------------------------------------------------------------------
builder.Services
    .AddControllersWithViews(options =>
    {
        // Migrated from FilterConfig.RegisterGlobalFilters:
        //   filters.Add(new HandleErrorAttribute())  → UseExceptionHandler below
        //   filters.Add(new AuthorizeAttribute())    → global Authorize policy
        options.Filters.Add(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute));
    })
    .AddRazorRuntimeCompilation();

// ---------------------------------------------------------------------------
// 7. AUTHENTICATION SERVICES
//    Migrated from AuthenticationConfig.ConfigureAuthentication (OWIN):
//      - OWIN CookieAuthentication  → AddCookie()
//      - OWIN OpenIdConnectAuthentication for Cognito → AddOpenIdConnect()
//      - Local dev middleware       → AddCookie() with a local scheme
// ---------------------------------------------------------------------------
var authenticationMode = builder.Configuration["Services/Authentication"];

if (authenticationMode == "aws")
{
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            options.ClientId         = builder.Configuration["Authentication/Cognito/LocalClientId"];
            options.MetadataAddress  = builder.Configuration["Authentication/Cognito/MetadataAddress"];
            options.ResponseType     = OpenIdConnectResponseType.Code;
            options.UsePkce          = true;          // replaces RedeemCode = true
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.SaveTokens       = true;
            options.UseTokenLifetime = false;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };

            // Migrated from Notifications.RedirectToIdentityProvider:
            // Preserve the return URL through the Cognito redirect round-trip.
            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = ctx =>
                {
                    if (ctx.HttpContext.Request.Headers.TryGetValue("X-Forwarded-Proto", out var proto))
                    {
                        var host        = ctx.HttpContext.Request.Host.Value;
                        var returnUrl   = $"{proto}://{host}{ctx.HttpContext.Request.Path}";
                        ctx.ProtocolMessage.RedirectUri = returnUrl;
                    }
                    return Task.CompletedTask;
                },

                // Migrated from Notifications.AuthorizationCodeReceived:
                OnAuthorizationCodeReceived = ctx =>
                {
                    if (ctx.HttpContext.Request.Headers.TryGetValue("X-Forwarded-Proto", out var proto))
                    {
                        var host      = ctx.HttpContext.Request.Host.Value;
                        var returnUrl = $"{proto}://{host}{ctx.HttpContext.Request.Path}";
                        ctx.TokenEndpointRequest!.RedirectUri = returnUrl;
                    }
                    return Task.CompletedTask;
                },

                // Migrated from Notifications.SecurityTokenValidated:
                // After the identity token is validated, upsert the customer record.
                OnTokenValidated = async ctx =>
                {
                    var customerService = ctx.HttpContext
                        .RequestServices
                        .GetRequiredService<ICustomerService>();

                    var identity = (ClaimsIdentity?)ctx.Principal?.Identity;
                    if (identity is null) return;

                    var sub       = identity.FindFirst("sub")?.Value ?? string.Empty;
                    var name      = identity.Name ?? string.Empty;
                    var givenName = identity.FindFirst(c => c.Type.Contains("givenname", StringComparison.OrdinalIgnoreCase))?.Value ?? string.Empty;
                    var surname   = identity.FindFirst(c => c.Type.Contains("surname",   StringComparison.OrdinalIgnoreCase))?.Value ?? string.Empty;

                    var dto = new CreateOrUpdateCustomerDto(sub, name, givenName, surname);
                    await customerService.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}
else
{
    // Local / development authentication — a lightweight cookie scheme that
    // the LocalAuthenticationMiddleware populates.  No real IdP is required.
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.LoginPath = "/Authentication/Login";
        });
}

// IHttpContextAccessor is required by LocalAuthenticationMiddleware and
// various helper classes that previously relied on HttpContext.Current.
builder.Services.AddHttpContextAccessor();

// ---------------------------------------------------------------------------
// 8. AUTOFAC CONTAINER REGISTRATIONS (ConfigureContainer)
//    Migrated from DependencyInjectionSetup.ConfigureDependencyInjection.
//    InstancePerRequest() becomes InstancePerLifetimeScope() in ASP.NET Core.
// ---------------------------------------------------------------------------
builder.Host.ConfigureContainer<ContainerBuilder>((context, containerBuilder) =>
{
    // Domain services
    containerBuilder.RegisterType<BookService>().As<IBookService>();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
    containerBuilder.RegisterType<OfferService>().As<IOfferService>();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

    // Data context — scoped per HTTP request (InstancePerLifetimeScope in Core)
    var connectionString = builder.Configuration.GetConnectionString("BookstoreDatabaseConnection")
                           ?? builder.Configuration["ConnectionStrings/BookstoreDatabaseConnection"]
                           ?? string.Empty;

    containerBuilder.RegisterType<ApplicationDbContext>()
        .WithParameter("connectionString", connectionString)
        .InstancePerLifetimeScope();

    // Repositories
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
    containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

    // Generic pagination helper
    containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
        .As(typeof(IPaginatedList<>))
        .InstancePerLifetimeScope();

    // AWS file service or local file service
    var fileServiceMode = builder.Configuration["Services/FileService"];
    if (fileServiceMode == "aws")
    {
        containerBuilder.RegisterType<AmazonS3Client>().As(typeof(IAmazonS3));
        containerBuilder.RegisterType<S3FileService>().As<IFileService>();
    }
    else
    {
        var webRootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "Content");
        containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
    }

    // AWS image-validation service or local stub
    var imageValidationMode = builder.Configuration["Services/ImageValidationService"];
    if (imageValidationMode == "aws")
    {
        containerBuilder.Register(c => new AmazonRekognitionClient()).As(typeof(IAmazonRekognition));
        containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
    }
    else
    {
        containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
    }

    // Local authentication middleware is only registered when not using Cognito
    if (builder.Configuration["Services/Authentication"] != "aws")
    {
        containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
    }
});

// ---------------------------------------------------------------------------
// 9. BUILD THE APPLICATION
// ---------------------------------------------------------------------------
var app = builder.Build();

// ---------------------------------------------------------------------------
// 10. MIDDLEWARE PIPELINE
//     Order follows ASP.NET Core conventions:
//       ExceptionHandler → HSTS → HTTPS redirect → Static files → Routing
//       → Authentication → Authorization → Endpoints
// ---------------------------------------------------------------------------
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    // Migrated from FilterConfig → HandleErrorAttribute
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// Migrated from BundleConfig (bundling is not needed; static files are served
// natively from wwwroot in ASP.NET Core).
app.UseStaticFiles();

app.UseRouting();

// ---------------------------------------------------------------------------
// 11. AUTHENTICATION / AUTHORIZATION MIDDLEWARE
//     Migrated from OWIN AuthenticationConfig:
//       - app.UseCookieAuthentication / app.UseOpenIdConnectAuthentication
//         → app.UseAuthentication() + app.UseAuthorization()
//       - Local dev path uses LocalAuthenticationMiddleware (ASP.NET Core port)
// ---------------------------------------------------------------------------
app.UseAuthentication();

if (authenticationMode != "aws")
{
    // The ASP.NET Core port of LocalAuthenticationMiddleware is wired in here.
    // It replicates the OWIN UseMiddlewareFromContainer<LocalAuthenticationMiddleware>()
    // call and is resolved from the Autofac container.
    app.UseMiddleware<LocalAuthenticationMiddleware>();
}

app.UseAuthorization();

// ---------------------------------------------------------------------------
// 12. ENDPOINT ROUTING
//     Migrated from:
//       - RouteConfig.RegisterRoutes  → default MVC route
//       - AdminAreaRegistration       → area route / MapAreaControllerRoute
//       - AreaRegistration.RegisterAllAreas() → AddControllersWithViews() +
//                                               MapControllerRoute with areas
// ---------------------------------------------------------------------------
app.MapControllerRoute(
    name: "Admin_default",
    pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}",
    defaults: new { area = "Admin" },
    constraints: null,
    dataTokens: new { area = "Admin" })
   .WithMetadata(new Microsoft.AspNetCore.Mvc.AreaAttribute("Admin"));

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// ---------------------------------------------------------------------------
// 13. RUN
// ---------------------------------------------------------------------------
try
{
    app.Run();
}
finally
{
    // Flush any buffered NLog messages before the process exits.
    LogManager.Shutdown();
}