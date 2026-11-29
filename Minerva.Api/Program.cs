using MessagingApi;
using Minerva.Api.Services;
using Serilog;
using Serilog.Events;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Threading.RateLimiting;
using Pythia.Api.Services;
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.IO;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Corpus.Core;
using Fusi.Api.DataServices.Mvc;
using Corpus.Sql;
using Pythia.Core;
using Pythia.Sql.PgSql;
using Scalar.AspNetCore;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;

namespace Minerva.Api;

public static class Program
{
    // startup log file name, Serilog is configured later via appsettings.json
    private const string STARTUP_LOG_NAME = "startup.log";

    private static void DumpEnvironmentVars()
    {
        Log.Information("ENVIRONMENT VARIABLES:");
        IDictionary dct = Environment.GetEnvironmentVariables();
        List<string> keys = [];
        var enumerator = dct.GetEnumerator();
        while (enumerator.MoveNext())
        {
            keys.Add(((DictionaryEntry)enumerator.Current).Key.ToString()!);
        }

        foreach (string key in keys.Order())
        {
            Log.Information("{Key} = {Value}", key,
                IsSecretKey(key) ? "***" : dct[key]);
        }
    }

    /// <summary>
    /// True if the environment variable with the specified name might
    /// contain a secret (like the database password in the connection
    /// string), which must not be written to logs.
    /// </summary>
    private static bool IsSecretKey(string key)
    {
        string k = key.ToUpperInvariant();
        return k.Contains("CONNECTIONSTRING") || k.Contains("PASSWORD") ||
            k.Contains("SECRET") || k.Contains("SECUREKEY") ||
            k.Contains("TOKEN") || k.Contains("APIKEY");
    }

    #region Options
    private static void ConfigureOptionsServices(IServiceCollection services,
        IConfiguration config)
    {
        // configuration sections
        // https://andrewlock.net/adding-validation-to-strongly-typed-configuration-objects-in-asp-net-core/
        services.Configure<MessagingOptions>(config.GetSection("Messaging"));
        services.Configure<DotNetMailerOptions>(config.GetSection("Mailer"));
        services.Configure<ReaderOptions>(
            config.GetSection(ReaderOptions.SECTION_NAME));
        services.Configure<SearchExportOptions>(
            config.GetSection(SearchExportOptions.SECTION_NAME));

        // explicitly register the settings object by delegating to the IOptions object
        services.AddSingleton(resolver =>
            resolver.GetRequiredService<IOptions<MessagingOptions>>().Value);
        services.AddSingleton(resolver =>
            resolver.GetRequiredService<IOptions<DotNetMailerOptions>>().Value);
    }
    #endregion

    #region CORS
    private static void ConfigureCorsServices(IServiceCollection services,
        IConfiguration config)
    {
        string[] origins = ["http://localhost:4200"];

        IConfigurationSection section = config.GetSection("AllowedOrigins");
        if (section.Exists())
        {
            origins = section.AsEnumerable()
                .Where(p => !string.IsNullOrEmpty(p.Value))
                .Select(p => p.Value).ToArray()!;
        }

        services.AddCors(o => o.AddPolicy("CorsPolicy", builder =>
        {
            builder.AllowAnyMethod()
                .AllowAnyHeader()
                // https://github.com/aspnet/SignalR/issues/2110 for AllowCredentials
                .AllowCredentials()
                .WithOrigins(origins);
        }));
    }
    #endregion

    #region Rate limiter
    // the minimum interval between two rate limit exceeded notifications
    private static readonly TimeSpan _limitNotificationInterval =
        TimeSpan.FromMinutes(30);
    private static long _lastLimitNotificationTicks;

    /// <summary>
    /// Determines whether a rate limit exceeded notification should be
    /// sent, i.e. whether no other notification was sent in the last
    /// <see cref="_limitNotificationInterval"/>. This avoids sending a
    /// message for each rejected request.
    /// </summary>
    /// <returns>True to notify.</returns>
    private static bool ShouldNotifyLimitExceeded()
    {
        long now = DateTime.UtcNow.Ticks;
        long last = System.Threading.Interlocked.Read(
            ref _lastLimitNotificationTicks);
        if (now - last < _limitNotificationInterval.Ticks) return false;
        return System.Threading.Interlocked.CompareExchange(
            ref _lastLimitNotificationTicks, now, last) == last;
    }

    private static async Task NotifyLimitExceededToRecipients(IConfiguration config,
        IHostEnvironment hostEnvironment)
    {
        // mailer must be enabled
        if (!config.GetValue<bool>("Mailer:IsEnabled"))
        {
            Log.Information("Mailer not enabled");
            return;
        }

        // recipients must be set
        IConfigurationSection recSection = config.GetSection("Mailer:Recipients");
        if (!recSection.Exists()) return;
        string[] recipients = recSection.AsEnumerable()
            .Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => p.Value!).ToArray();
        if (recipients.Length == 0)
        {
            Log.Information("No recipients for limit notification");
            return;
        }

        // build message
        MessagingOptions msgOptions = new();
        config.GetSection("Messaging").Bind(msgOptions);
        FileMessageBuilderService messageBuilder = new(
            msgOptions,
            hostEnvironment);

        Message? message = messageBuilder.BuildMessage("rate-limit-exceeded",
            new Dictionary<string, string>()
            {
                ["EventTime"] = DateTime.UtcNow.ToString()
            });
        if (message == null)
        {
            Log.Warning("Unable to build limit notification message");
            return;
        }

        // send message to all the recipients
        DotNetMailerOptions mailerOptions = new();
        config.GetSection("Mailer").Bind(mailerOptions);
        DotNetMailerService mailer = new(mailerOptions);

        foreach (string recipient in recipients)
        {
            Log.Logger.Information("Sending rate email message");
            await mailer.SendEmailAsync(
                recipient,
                "Test Recipient",
                message);
            Log.Logger.Information("Email message sent");
        }
    }

    /// <summary>
    /// Gets the forwarded headers options for use with a reverse proxy.
    /// This lets the API (and its rate limiter) see the client's IP address
    /// rather than the proxy's one. Besides localhost, only the proxies
    /// listed in <c>ForwardedHeaders:KnownProxies</c> (IP addresses) or
    /// belonging to the networks listed in
    /// <c>ForwardedHeaders:KnownNetworks</c> (CIDR, e.g.
    /// <c>172.16.0.0/12</c>) are trusted.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <returns>Options.</returns>
    private static ForwardedHeadersOptions GetForwardedHeadersOptions(
        IConfiguration config)
    {
        ForwardedHeadersOptions options = new()
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor
                | ForwardedHeaders.XForwardedProto
        };
        foreach (string proxy in config.GetSection(
            "ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        {
            if (IPAddress.TryParse(proxy, out IPAddress? address))
                options.KnownProxies.Add(address);
            else
                Log.Warning("Invalid known proxy address: {Proxy}", proxy);
        }
        foreach (string network in config.GetSection(
            "ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
        {
            if (System.Net.IPNetwork.TryParse(network,
                out System.Net.IPNetwork net))
            {
                options.KnownIPNetworks.Add(net);
            }
            else
            {
                Log.Warning("Invalid known network: {Network}", network);
            }
        }
        return options;
    }

    private static void ConfigureRateLimiterService(IServiceCollection services,
        IConfiguration config, IHostEnvironment hostEnvironment)
    {
        // nope if Disabled
        IConfigurationSection limit = config.GetSection("RateLimit");
        if (limit.GetValue("IsDisabled", false))
        {
            Log.Information("Rate limiter is disabled");
            return;
        }

        // PermitLimit (10)
        int permit = limit.GetValue("PermitLimit", 10);
        if (permit < 1) permit = 10;

        // QueueLimit (0)
        int queue = limit.GetValue("QueueLimit", 0);

        // TimeWindow (00:01:00 = HH:MM:SS)
        string? windowText = limit.GetValue<string>("TimeWindow");
        TimeSpan window;
        if (!string.IsNullOrEmpty(windowText))
        {
            if (!TimeSpan.TryParse(windowText, CultureInfo.InvariantCulture, out window))
                window = TimeSpan.FromMinutes(1);
        }
        else
        {
            window = TimeSpan.FromMinutes(1);
        }

        Log.Information("Configuring rate limiter: " +
            "limit={PermitLimit}, queue={QueueLimit}, window={Window}",
            permit, queue, window);

        // https://blog.maartenballiauw.be/post/2022/09/26/aspnet-core-rate-limiting-middleware.html
        // default = 10 requests per minute, per authenticated username,
        // or hostname if not authenticated.
        services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter
                .Create<HttpContext, string>(httpContext =>
            {
                string key = httpContext.User.Identity?.Name
                    ?? httpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown";
                Log.Debug("Rate limit key: {Key}", key);

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: key,
                    factory: partition => new FixedWindowRateLimiterOptions
                    {
                        AutoReplenishment = true,
                        PermitLimit = permit,
                        QueueLimit = queue,
                        Window = window
                    });
            });

            options.OnRejected = async (context, token) =>
            {
                Log.Warning("Rate limit exceeded by {Key}: {Path}",
                    context.HttpContext.User.Identity?.Name
                    ?? context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                    context.HttpContext.Request.Path);

                // 429 too many requests
                context.HttpContext.Response.StatusCode = 429;
                context.HttpContext.Response.ContentType = "application/json";

                // send (throttled, as a burst of requests can be rejected)
                if (ShouldNotifyLimitExceeded())
                    await NotifyLimitExceededToRecipients(config, hostEnvironment);

                // ret JSON with error
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter,
                    out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds))
                        .ToString(CultureInfo.InvariantCulture);
                    await context.HttpContext.Response.WriteAsync("{\"error\": " +
                        "\"Too many requests. Please try again after " +
                        $"{retryAfter.TotalMinutes} minute(s).\"" +
                        "}", cancellationToken: token);
                }
                else
                {
                    await context.HttpContext.Response.WriteAsync(
                        "{\"error\": " +
                        "\"Too many requests. Please try again later.\"" +
                        "}", cancellationToken: token);
                }
            };
        });
    }
    #endregion

    #region Messaging
    private static void ConfigureMessagingServices(IServiceCollection services)
    {
        services.AddScoped<IMailerService, DotNetMailerService>();
        services.AddScoped<IMessageBuilderService,
            FileMessageBuilderService>();
    }
    #endregion

    #region App services
    private static void ConfigureAppServices(IServiceCollection services,
        IConfiguration config)
    {
        string cs = string.Format(
        config.GetConnectionString("Default")!,
        config.GetValue<string>("DatabaseName"));
        services.AddScoped<ICorpusRepository>(_ =>
        {
            PgSqlIndexRepository repository = new();
            repository.Configure(new SqlRepositoryOptions
            {
                ConnectionString = cs
            });
            return repository;
        });
        services.AddScoped<IIndexRepository>(_ =>
        {
            PgSqlIndexRepository repository = new();
            repository.Configure(new SqlRepositoryOptions
            {
                ConnectionString = cs
            });
            return repository;
        });

        services.AddSingleton<IQueryPythiaFactoryProvider>(_ =>
        {
            // the "query" profile is reserved for literal filters, if any
            PgSqlIndexRepository repository = new();
            repository.Configure(new SqlRepositoryOptions
            {
                ConnectionString = cs
            });
            string profile = repository.GetProfile("query")?.Content ?? "{}";
            return new StandardQueryPythiaFactoryProvider(profile, cs);
        });

        services.AddSingleton<IPythiaFactoryProvider>(
            _ => new StandardPythiaFactoryProvider(cs));

        // Pythia data service (see Fusi.Api.DataServices): in the background,
        // creates the database when missing, and imports into it the dumps
        // in Data:SourceDir, if any, without blocking the startup
        services.AddPythiaDataService(config);
    }
    #endregion

    private static void ConfigureServices(IServiceCollection services,
        IConfiguration config, IHostEnvironment hostEnvironment)
    {
        // API controllers: all of them require the Pythia data to be ready,
        // and return 503 until they are (the status and health endpoints are
        // not controllers, so they are always available)
        services.AddControllers(options => options.Filters.Add(
            new RequireDataReadyAttribute<PythiaStatus>()));
        // camel-case JSON in response
        services.AddMvc()
            // https://docs.microsoft.com/en-us/aspnet/core/migration/22-to-30?view=aspnetcore-2.2&tabs=visual-studio#jsonnet-support
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy =
                    JsonNamingPolicy.CamelCase;
            });

        // security
        ConfigureCorsServices(services, config);
        ConfigureRateLimiterService(services, config, hostEnvironment);

        // options
        ConfigureOptionsServices(services, config);

        // messaging
        ConfigureMessagingServices(services);

        // cache
        services.AddMemoryCache();

        // configuration
        services.AddSingleton(_ => config);

        // app services
        ConfigureAppServices(services, config);

        // Serilog
        services.AddSingleton(sp =>
        {
            var factory = sp.GetRequiredService<ILoggerFactory>();
            return factory.CreateLogger("Logger");
        });

        // Open API
        services.AddOpenApi();
    }

    private static void ConfigureLogger(WebApplicationBuilder builder)
    {
        // https://github.com/serilog/serilog-settings-configuration
        builder.Host.UseSerilog((hostingContext, services, loggerConfiguration)
            => loggerConfiguration.ReadFrom.Configuration(hostingContext.Configuration));
    }

    public static async Task<int> Main(string[] args)
    {
        // early startup logging to ensure we catch any exceptions
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Information)
            .Enrich.FromLogContext()
            .WriteTo.Console()
#if DEBUG
            .WriteTo.File(STARTUP_LOG_NAME, rollingInterval: RollingInterval.Day)
#endif
            .CreateLogger();

        try
        {
            Log.Information("Starting Minerva host");
            DumpEnvironmentVars();

            WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

            ConfigureLogger(builder);

            IConfiguration config = new ConfigurationService(builder.Environment)
                .Configuration;

            ConfigureServices(builder.Services, config, builder.Environment);

            WebApplication app = builder.Build();

            // forward headers for use with a reverse proxy: this lets the
            // rate limiter partition requests by the client's IP address,
            // rather than by the proxy's one
            app.UseForwardedHeaders(GetForwardedHeadersOptions(config));

            // CORS
            app.UseCors("CorsPolicy");

            // rate limiter
            if (!config.GetValue<bool>("RateLimit:IsDisabled"))
                app.UseRateLimiter();

            // HTTP request pipeline
            app.MapControllers();
            // health checks: all (/health), and data services only (/health/data)
            app.MapHealthChecks("/health");
            app.MapDataServicesHealthChecks();
            // status of the data services (api/data-services/status)
            app.MapDataServicesStatus();
            app.MapOpenApi();
            app.MapScalarApiReference(options =>
                options.WithTitle("Minerva API"));

            await app.RunAsync();

            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Minerva host terminated unexpectedly");
            Debug.WriteLine(ex.ToString());
            Console.WriteLine(ex.ToString());
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }
}
