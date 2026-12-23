using System.Net;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Files;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Infrastructure.Files;
using DiamondApiManager.Infrastructure.Http;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace DiamondApiManager.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Registers storage, security, HTTP, files and application workflows.</summary>
    public static IServiceCollection AddDiamondApiManager(this IServiceCollection services, IAppPaths paths, IDataProtector? protector = null)
    {
        paths.EnsureCreated();
        RestoreTransaction.RecoverInterrupted(paths.DataRoot); // before anything reads the data
        services.AddSingleton(paths);
        if (protector is not null) services.AddSingleton(protector);
        else if (OperatingSystem.IsWindows()) services.AddSingleton<IDataProtector, DpapiProtector>();
        else throw new PlatformNotSupportedException("Credential encryption (DPAPI) requires Windows.");

        services.AddSingleton<ICompanyRepository, JsonCompanyRepository>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<ISecretStore, DpapiSecretStore>();
        services.AddSingleton<SecretMasker>();
        services.AddSingleton<ISecretMasker>(sp => sp.GetRequiredService<SecretMasker>());
        services.AddSingleton<IApiHistoryStore, JsonlHistoryStore>();
        services.AddSingleton<IUploadLedger, JsonUploadLedger>();
        services.AddSingleton<IUploadSessionStore, JsonUploadSessionStore>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<ITableFileService, TableFileService>();

        services.AddHttpClient(ApiHttpClient.ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(20),
                AllowAutoRedirect = false // see SafeRedirectHandler
            })
            .AddHttpMessageHandler(() => new SafeRedirectHandler());

        services.AddSingleton<OAuth2ClientCredentialsProvider>();
        services.AddSingleton<IAuthProvider, NoAuthProvider>();
        services.AddSingleton<IAuthProvider, ApiKeyAuthProvider>();
        services.AddSingleton<IAuthProvider, BearerTokenAuthProvider>();
        services.AddSingleton<IAuthProvider, BasicAuthProvider>();
        services.AddSingleton<IAuthProvider>(sp => sp.GetRequiredService<OAuth2ClientCredentialsProvider>());
        services.AddSingleton<AuthProviderFactory>();
        services.AddSingleton<IApiClient, ApiHttpClient>();

        services.AddSingleton<IDiamondAdapter, MeasurementTextAdapter>();
        services.AddSingleton(sp => new MappingEngine(sp.GetServices<IDiamondAdapter>()));
        services.AddSingleton<DownloadService>();
        services.AddSingleton<UploadService>();
        services.AddSingleton<ConnectionTestService>();
        services.AddSingleton<DiamondFileService>();
        return services;
    }

    /// <summary>Rolling daily log files in Data\Logs (30 days). Only sanitized text is ever passed to the logger.</summary>
    public static IServiceCollection AddDiamondLogging(this IServiceCollection services, IAppPaths paths)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(Path.Combine(paths.LogsDir, "app-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
        services.AddLogging(b => b.ClearProviders().AddSerilog(Log.Logger, dispose: true));
        return services;
    }
}
