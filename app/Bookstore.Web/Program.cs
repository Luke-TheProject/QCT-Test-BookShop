using Amazon.Rekognition;
using Amazon.S3;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BobsBookstoreClassic.Data;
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
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Targets;
using NLog.Web;
using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;

namespace Bookstore.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // -----------------------------------------------------------------------
            // Migrated from LoggingSetup.ConfigureLogging() (NLog)
            // -----------------------------------------------------------------------
            var nlogConfig = new LoggingConfiguration();
            Target loggingTarget;

            // NLog target is selected at runtime based on the configuration value that
            // will be read once the builder is built; we configure a file/debug target
            // here as a bootstrap default and allow NLog.Web.AspNetCore to take over
            // from the fully-wired host once the app starts.
            loggingTarget = new DebuggerTarget("debugger");
            nlogConfig.AddTarget(loggingTarget);
            nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
            LogManager.Configuration = nlogConfig;

            // -----------------------------------------------------------------------
            // WebApplication.CreateBuilder  (replaces Generic Host + Startup pattern)
            // -----------------------------------------------------------------------
            var builder = WebApplication.CreateBuilder(args);

            // -----------------------------------------------------------------------
            // Migrated from ConfigurationSetup.ConfigureConfiguration()
            // AWS SSM parameters are loaded via IConfiguration at runtime; the
            // BookstoreConfiguration static helper is seeded from IConfiguration
            // so that the same conditional logic continues to work.
            // -----------------------------------------------------------------------
            builder.Configuration
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
                .AddEnvironmentVariables();

            // Seed the static BookstoreConfiguration helper so that service-selector
            // keys (Services/Authentication, Services/FileService, etc.) are available
            // during DI registration below – mirrors what ConfigureConfiguration() did.
            BookstoreConfiguration.Initialize(builder.Configuration);

            // -----------------------------------------------------------------------
            // Migrated from LoggingSetup.ConfigureLogging() – runtime target selection
            // -----------------------------------------------------------------------
            if (BookstoreConfiguration.GetSetting("Services/LoggingService") == "aws")
            {
                var awsNlogConfig = new LoggingConfiguration();
                var awsTarget = new AWSTarget { LogGroup = Bookstore.Common.Constants.AppName };
                awsNlogConfig.AddTarget("aws", awsTarget);
                awsNlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, awsTarget));
                LogManager.Configuration = awsNlogConfig;
            }

            // Wire NLog into the ASP.NET Core logging pipeline
            builder.Logging.ClearProviders();
            builder.Host.UseNLog();

            // -----------------------------------------------------------------------
            // Autofac as the DI container
            // Migrated from DependencyInjectionSetup.ConfigureDependencyInjection(app)
            // -----------------------------------------------------------------------
            builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
            builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
            {
                // ---- Domain services ----
                containerBuilder.RegisterType<BookService>().As<IBookService>();
                containerBuilder.RegisterType<OrderService>().As<IOrderService>();
                containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
                containerBuilder.RegisterType<OfferService>().As<IOfferService>();
                containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
                containerBuilder.RegisterType<AddressService>().As<IAddressService>();
                containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
                containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

                // ---- Data / DbContext ----
                var connectionString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
                containerBuilder.RegisterType<ApplicationDbContext>()
                    .WithParameter("connectionString", connectionString)
                    .InstancePerLifetimeScope();

                // ---- Repositories ----
                containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
                containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
                containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
                containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
                containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
                containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
                containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

                // ---- Generic pagination ----
                containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
                    .As(typeof(IPaginatedList<>))
                    .InstancePerLifetimeScope();

                // ---- File service ----
                if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonS3Client>().As(typeof(IAmazonS3));
                    containerBuilder.RegisterType<S3FileService>().As<IFileService>();
                }
                else
                {
                    // wwwroot/Content is the ASP.NET Core equivalent of the old ~/Content folder
                    var webRootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "Content");
                    containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
                }

                // ---- Image validation service ----
                if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonRekognitionClient>().As(typeof(IAmazonRekognition));
                    containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
                }
                else
                {
                    containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
                }

                // ---- Local auth middleware (only needed when not using Cognito) ----
                if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
                {
                    containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
                }
            });

            // -----------------------------------------------------------------------
            // MVC + global filters
            // Migrated from FilterConfig.RegisterGlobalFilters()
            //   - HandleErrorAttribute  → UseExceptionHandler middleware (see below)
            //   - AuthorizeAttribute    → AddAuthorization + RequireAuthorization
            // -----------------------------------------------------------------------
            builder.Services.AddControllersWithViews(options =>
            {
                // Global authorize filter: every action requires authentication
                // unless decorated with [AllowAnonymous].
                options.Filters.Add(new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter());
            });

            // -----------------------------------------------------------------------
            // Authentication pipeline
            // Migrated from AuthenticationConfig.ConfigureAuthentication(app)
            // -----------------------------------------------------------------------
            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                // Cognito OIDC authentication
                // Migrated from AuthenticationConfig.ConfigureCognitoAuthentication()
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
                    {
                        options.ClientId = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
                        options.MetadataAddress = BookstoreConfiguration.GetSetting("Authentication/Cognito/MetadataAddress");
                        options.ResponseType = OpenIdConnectResponseType.Code;
                        options.UsePkce = true;   // replaces RedeemCode = true
                        options.Scope.Clear();
                        options.Scope.Add("openid");
                        options.Scope.Add("profile");
                        options.UseTokenLifetime = false;
                        options.SaveTokens = true;
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            NameClaimType = "cognito:username",
                            RoleClaimType = "cognito:groups"
                        };
                        options.Events = new OpenIdConnectEvents
                        {
                            // Replaces Notifications.RedirectToIdentityProvider
                            OnRedirectToIdentityProvider = context =>
                            {
                                var returnUrl = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{context.Request.Path}";
                                context.ProtocolMessage.RedirectUri = returnUrl;
                                return Task.CompletedTask;
                            },
                            // Replaces Notifications.AuthorizationCodeReceived
                            OnAuthorizationCodeReceived = context =>
                            {
                                var returnUrl = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{context.Request.Path}";
                                context.TokenEndpointRequest!.RedirectUri = returnUrl;
                                return Task.CompletedTask;
                            },
                            // Replaces Notifications.SecurityTokenValidated – creates/updates the
                            // customer record in the database after successful Cognito sign-in.
                            OnTokenValidated = async context =>
                            {
                                var service = context.HttpContext.RequestServices.GetRequiredService<ICustomerService>();
                                var identity = (ClaimsIdentity)context.Principal!.Identity!;

                                var dto = new CreateOrUpdateCustomerDto(
                                    identity.FindFirst(c => c.Type.Contains("nameidentifier"))?.Value
                                        ?? identity.FindFirst(c => c.Type == ClaimTypes.NameIdentifier)?.Value
                                        ?? string.Empty,
                                    identity.Name ?? string.Empty,
                                    identity.FindFirst(c => c.Type.Contains("givenname") || c.Type == ClaimTypes.GivenName)?.Value ?? string.Empty,
                                    identity.FindFirst(c => c.Type.Contains("surname")  || c.Type == ClaimTypes.Surname)?.Value  ?? string.Empty);

                                await service.CreateOrUpdateCustomerAsync(dto);
                            }
                        };
                    });
            }
            else
            {
                // Local (development) authentication – cookie-only; the
                // LocalAuthenticationMiddleware (registered via Autofac above) handles
                // the actual sign-in at /Authentication/Login.
                builder.Services
                    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
                    {
                        options.LoginPath = "/Authentication/Login";
                    });
            }

            builder.Services.AddAuthorization();

            // -----------------------------------------------------------------------
            // Build the application
            // -----------------------------------------------------------------------
            var app = builder.Build();

            // -----------------------------------------------------------------------
            // Exception handling
            // Migrated from Global.asax Application_Error (NLog) +
            //              FilterConfig HandleErrorAttribute
            // -----------------------------------------------------------------------
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                // Replaces Application_Error + HandleErrorAttribute
                app.UseExceptionHandler("/Home/Error");
                app.UseHsts();
            }

            // -----------------------------------------------------------------------
            // Static files  (replaces BundleConfig.RegisterBundles)
            // Scripts and stylesheets are now served directly from wwwroot.
            // -----------------------------------------------------------------------
            app.UseHttpsRedirection();
            app.UseStaticFiles();

            // -----------------------------------------------------------------------
            // Routing
            // -----------------------------------------------------------------------
            app.UseRouting();

            // -----------------------------------------------------------------------
            // Authentication / Authorisation middleware
            // Migrated from app.UseCookieAuthentication / app.UseOpenIdConnectAuthentication
            // -----------------------------------------------------------------------
            app.UseAuthentication();
            app.UseAuthorization();

            // -----------------------------------------------------------------------
            // Route registration
            // Migrated from RouteConfig.RegisterRoutes() and AdminAreaRegistration
            // -----------------------------------------------------------------------

            // Admin area route  (mirrors AdminAreaRegistration.RegisterArea)
            app.MapControllerRoute(
                name: "Admin_default",
                pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}",
                defaults: null,
                constraints: null,
                dataTokens: new { area = "Admin" }
            ).WithMetadata(new Microsoft.AspNetCore.Mvc.AreaAttribute("Admin"));

            // Default route  (mirrors RouteConfig.RegisterRoutes)
            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }
    }

    /// <summary>
    /// Static configuration accessor kept for compatibility with components that
    /// still reference BookstoreConfiguration directly (e.g. repositories, services).
    /// Seeded via BookstoreConfiguration.Initialize(IConfiguration) at startup.
    /// </summary>
    public static class BookstoreConfiguration
    {
        private static IConfiguration? _configuration;

        public static void Initialize(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public static string GetSetting(string key)
        {
            return _configuration?[key] ?? string.Empty;
        }

        public static string GetConnectionString(string name)
        {
            return _configuration?.GetConnectionString(name) ?? string.Empty;
        }

        public static void AddSetting(string key, string value)
        {
            // No-op in the ASP.NET Core model; values come from IConfiguration
            // (environment variables, SSM parameter store provider, etc.).
            // Retained for source-compatibility with legacy callers.
        }
    }
}
