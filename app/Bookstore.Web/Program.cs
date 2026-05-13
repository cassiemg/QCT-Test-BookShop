using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
using BobsBookstoreClassic.Data;
using Bookstore.Common;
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
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;

using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;

namespace Bookstore.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // ----------------------------------------------------------------
            // CONFIGURATION
            // Wire builder.Configuration into BookstoreConfiguration so all
            // downstream helpers (GetSetting / GetConnectionString) work.
            // ----------------------------------------------------------------
            builder.Configuration
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
                .AddEnvironmentVariables();

            // Expose IConfiguration through the static ConfigurationManager shim
            // (retained from the previous Startup.cs so existing helpers compile).
            ConfigurationManager.Configuration = builder.Configuration;

            // Replaces ConfigurationSetup.ConfigureConfiguration():
            // Pull live values from AWS Systems Manager Parameter Store when
            // the relevant service flags are set to "aws".
            ConfigureAwsParameterStore(builder.Configuration);

            // ----------------------------------------------------------------
            // LOGGING  –  replaces LoggingSetup.ConfigureLogging()
            // ----------------------------------------------------------------
            builder.Logging.ClearProviders();

            var nlogConfig = new LoggingConfiguration();
            NLog.Targets.Target loggingTarget;

            if (BookstoreConfiguration.GetSetting("Services/LoggingService") == "aws")
            {
                loggingTarget = new NLog.Targets.DebuggerTarget();
            }
            else
            {
                loggingTarget = new DebuggerTarget();
            }

            nlogConfig.AddTarget("logging", loggingTarget);
            nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
            LogManager.Configuration = nlogConfig;

            builder.Logging.AddNLog(nlogConfig);

            // ----------------------------------------------------------------
            // DEPENDENCY INJECTION  –  Autofac with AutofacServiceProviderFactory
            // Replaces DependencyInjectionSetup.ConfigureDependencyInjection()
            // ----------------------------------------------------------------
            builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

            // MVC services (replaces FilterConfig: HandleErrorAttribute + AuthorizeAttribute)
            builder.Services.AddControllersWithViews(options =>
            {
                options.Filters.Add(new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter());
            });

            // Authentication services  –  replaces AuthenticationConfig.ConfigureAuthentication()
            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie()
                    .AddOpenIdConnect(options =>
                    {
                        options.ClientId = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
                        options.MetadataAddress = BookstoreConfiguration.GetSetting("Authentication/Cognito/MetadataAddress");
                        options.ResponseType = OpenIdConnectResponseType.Code;
                        options.UsePkce = true;
                        options.Scope.Clear();
                        options.Scope.Add("openid");
                        options.Scope.Add("profile");
                        options.SaveTokens = true;
                        options.UseTokenLifetime = false;
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            NameClaimType = "cognito:username",
                            RoleClaimType = "cognito:groups"
                        };
                        options.Events = new OpenIdConnectEvents
                        {
                            // Replaces SecurityTokenValidated notification:
                            // resolve ICustomerService and create/update the customer record.
                            OnTokenValidated = async context =>
                            {
                                var service = context.HttpContext.RequestServices
                                    .GetRequiredService<ICustomerService>();

                                var identity = (ClaimsIdentity?)context.Principal?.Identity;
                                if (identity == null) return;

                                var sub = identity.FindFirst("sub")?.Value
                                       ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
                                       ?? string.Empty;

                                var dto = new CreateOrUpdateCustomerDto(
                                    sub,
                                    identity.Name ?? string.Empty,
                                    identity.FindFirst(c => c.Type.Contains("givenname") || c.Type.Contains("given_name"))?.Value ?? string.Empty,
                                    identity.FindFirst(c => c.Type.Contains("surname") || c.Type.Contains("family_name"))?.Value ?? string.Empty);

                                await service.CreateOrUpdateCustomerAsync(dto);
                            }
                        };
                    });
            }

            // Autofac container registrations
            builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
            {
                // Services
                containerBuilder.RegisterType<BookService>().As<IBookService>();
                containerBuilder.RegisterType<OrderService>().As<IOrderService>();
                containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
                containerBuilder.RegisterType<OfferService>().As<IOfferService>();
                containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
                containerBuilder.RegisterType<AddressService>().As<IAddressService>();
                containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
                containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

                // DbContext  –  InstancePerRequest() becomes InstancePerLifetimeScope()
                var connectionString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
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

                // Generic paginated list
                containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
                    .As(typeof(IPaginatedList<>))
                    .InstancePerLifetimeScope();

                // File service  –  replace HttpRuntime.AppDomainAppPath with IWebHostEnvironment.WebRootPath
                if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
                    containerBuilder.RegisterType<S3FileService>().As<IFileService>();
                }
                else
                {
                    // Resolve WebRootPath from IWebHostEnvironment at container-build time.
                    containerBuilder.Register(ctx =>
                    {
                        var env = ctx.Resolve<IWebHostEnvironment>();
                        var webRootPath = !string.IsNullOrEmpty(env.WebRootPath)
                            ? env.WebRootPath
                            : AppContext.BaseDirectory;
                        return new LocalFileService(webRootPath);
                    }).As<IFileService>();
                }

                // Image validation service
                if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
                    containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
                }
                else
                {
                    containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
                }

                // LocalAuthenticationMiddleware  –  only needed when not using AWS Cognito
                if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
                {
                    containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
                }
            });

            // ----------------------------------------------------------------
            // BUILD
            // ----------------------------------------------------------------
            var app = builder.Build();

            // ----------------------------------------------------------------
            // MIDDLEWARE PIPELINE
            // Replaces Global.asax Application_Error + Startup.cs OWIN pipeline
            // ----------------------------------------------------------------

            // Exception handling
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler("/Home/Error");
                app.UseHsts();
            }

            app.UseHttpsRedirection();

            // Static files replaces BundleConfig bundle registration –
            // ASP.NET Core serves static assets directly; bundling/minification
            // is handled at build time (e.g. libman / npm / webpack) rather than
            // at runtime via System.Web.Optimization.
            app.UseStaticFiles();

            app.UseRouting();

            // Authentication / authorisation middleware
            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                app.UseAuthentication();
            }
            else
            {
                // Local development: use the OWIN-ported LocalAuthenticationMiddleware
                app.UseMiddleware<LocalAuthenticationMiddleware>();
            }

            app.UseAuthorization();

            // ----------------------------------------------------------------
            // ROUTING  –  replaces RouteConfig + AdminAreaRegistration
            // ----------------------------------------------------------------

            // Admin area route  (replaces AdminAreaRegistration.RegisterArea)
            app.MapAreaControllerRoute(
                name: "Admin_default",
                areaName: "Admin",
                pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}");

            // Default route  (replaces RouteConfig.RegisterRoutes)
            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }

        // --------------------------------------------------------------------
        // Replaces ConfigurationSetup.ConfigureConfiguration():
        // Fetch secrets from AWS Systems Manager Parameter Store and add them
        // into IConfiguration so BookstoreConfiguration.GetSetting() /
        // GetConnectionString() can resolve them transparently.
        // --------------------------------------------------------------------
        private static void ConfigureAwsParameterStore(IConfigurationBuilder configBuilder)
        {
            // Build a temporary config to read the feature-flag settings that
            // determine which SSM paths we need to query.
            var tempConfig = configBuilder.Build();
            var tempBc = new BookstoreConfigurationProxy(tempConfig);

            var rootPath = "/" + Constants.AppName;
            const string databasePath = "/Database";
            const string authenticationPath = "/Authentication";
            const string fileServicePath = "/Files";

            if (tempBc.GetSetting("Services/Database") == "aws")
            {
                using var client = new AmazonSimpleSystemsManagementClient();
                var request = new GetParameterRequest
                {
                    Name = $"{rootPath}{databasePath}/ConnectionStrings/BookstoreDatabaseConnection"
                };
                var response = client.GetParameterAsync(request).Result;
                var key = response.Parameter.Name.Replace($"{rootPath}{databasePath}/", string.Empty);
                configBuilder.AddInMemoryCollection(new[] { new KeyValuePair<string, string?>(key, response.Parameter.Value) });
            }

            if (tempBc.GetSetting("Services/Authentication") == "aws")
            {
                using var client = new AmazonSimpleSystemsManagementClient();
                var request = new GetParametersByPathRequest { Path = $"{rootPath}{authenticationPath}/", Recursive = true };
                var response = client.GetParametersByPathAsync(request).Result;
                var pairs = response.Parameters.Select(p =>
                    new KeyValuePair<string, string?>(
                        p.Name.Replace($"{rootPath}/", string.Empty),
                        p.Value));
                configBuilder.AddInMemoryCollection(pairs);
            }

            if (tempBc.GetSetting("Services/FileService") == "aws")
            {
using var client = new AmazonSimpleSystemsManagementClient();
                var request = new GetParametersByPathRequest { Path = $"{rootPath}{fileServicePath}/", Recursive = true };
                var response = client.GetParametersByPathAsync(request).Result;
                var pairs = response.Parameters.Select(p =>
                    new KeyValuePair<string, string?>(
                        p.Name.Replace($"{rootPath}/", string.Empty),
                        p.Value));
                configBuilder.AddInMemoryCollection(pairs);
            }
        }

        // Lightweight proxy used only during the parameter-store bootstrap phase
        // so we can call GetSetting() before BookstoreConfiguration is fully wired.
        private sealed class BookstoreConfigurationProxy
        {
            private readonly IConfiguration _config;
            public BookstoreConfigurationProxy(IConfiguration config) => _config = config;
            public string? GetSetting(string key) => _config[key];
        }
    }

    // -------------------------------------------------------------------------
    // Static ConfigurationManager shim – retained from the previous Startup.cs
    // so that BookstoreConfiguration and other helpers that reference it
    // continue to compile without modification.
    // -------------------------------------------------------------------------
    public class ConfigurationManager
    {
        public static IConfiguration? Configuration { get; set; }
    }
}
