using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Infrastructure.Alerts;
using OrderTrackerBot.Infrastructure.Backup;
using OrderTrackerBot.Infrastructure.Catalog;
using OrderTrackerBot.Infrastructure.Instagram;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Infrastructure.WhatsApp;

namespace OrderTrackerBot.Infrastructure;

public static class DependencyInjection
{
    // Pooled sockets / TLS sessions to OpenAI and Meta live long enough that a message after a quiet spell does not pay a fresh handshake.
    private static HttpMessageHandler KeepAliveHandler() => new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(30),
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests
    };

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured.");

        var provider = configuration["Database:Provider"] ?? "SqlServer";
        services.AddDbContext<AppDbContext>(options =>
        {
            if (provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
                options.UseSqlite(connectionString);
            else
                options.UseSqlServer(connectionString);
        });
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());

        // Hourly caps on paid voice-note / screenshot calls (per seller, in memory). 0 = unlimited.
        services.AddSingleton(configuration.GetSection(MediaLimitOptions.SectionName).Get<MediaLimitOptions>() ?? new MediaLimitOptions());
        services.AddSingleton<MediaRateLimiter>();
        services.AddSingleton(configuration.GetSection(ImageQuotaOptions.SectionName).Get<ImageQuotaOptions>() ?? new ImageQuotaOptions());
        services.AddSingleton(configuration.GetSection(AiQuotaOptions.SectionName).Get<AiQuotaOptions>() ?? new AiQuotaOptions());

        // Backups: Sqlite only. To Google Drive with complete credentials, otherwise to a local folder (see README "Backups").
        services.Configure<BackupOptions>(configuration.GetSection(BackupOptions.SectionName));
        var backup = configuration.GetSection(BackupOptions.SectionName).Get<BackupOptions>() ?? new BackupOptions();
        if (backup.IsConfigured)
            services.AddHttpClient<GoogleDriveBackupStorage>(c => c.Timeout = TimeSpan.FromMinutes(5));
        if (backup.Enabled && provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            if (backup.IsConfigured) services.AddTransient<IBackupStorage>(sp => sp.GetRequiredService<GoogleDriveBackupStorage>());
            else services.AddSingleton<IBackupStorage>(new LocalFolderBackupStorage(
                LocalFolderBackupStorage.ResolveFolder(backup, SqliteBackupManager.ResolveDbPath(connectionString))));
            services.AddTransient<SqliteBackupManager>();
        }

        // Daily error log (CSV) -> Drive subfolder + emailed error digest. Needs Drive credentials / SMTP only for those two parts.
        services.Configure<ErrorLogOptions>(configuration.GetSection(ErrorLogOptions.SectionName));
        var errorLog = configuration.GetSection(ErrorLogOptions.SectionName).Get<ErrorLogOptions>() ?? new ErrorLogOptions();
        if (errorLog.EmailConfigured)
        {
            services.AddSingleton<IErrorMailer, SmtpErrorMailer>();
            services.AddSingleton<INewSellerNotifier, NewSellerEmailNotifier>(); // "new registration" email, same SMTP settings
        }
        if (errorLog.Enabled)
        {
            services.AddSingleton<ErrorLogBuffer>();
            services.AddSingleton<IErrorLogSink>(sp => sp.GetRequiredService<ErrorLogBuffer>());
            services.AddSingleton<ErrorLogWriter>();
            if (backup.IsConfigured) services.AddTransient<IDriveLogStore>(sp => sp.GetRequiredService<GoogleDriveBackupStorage>());
        }

        services.Configure<WhatsAppOptions>(configuration.GetSection(WhatsAppOptions.SectionName));
        services.Configure<WhatsAppTemplatesOptions>(configuration.GetSection(WhatsAppTemplatesOptions.SectionName));
        services.Configure<OpenAiOptions>(configuration.GetSection(OpenAiOptions.SectionName));
        services.Configure<FounderAlertOptions>(configuration.GetSection(FounderAlertOptions.SectionName));
        services.Configure<InstagramOptions>(configuration.GetSection(InstagramOptions.SectionName));


        services.AddHttpClient<IWhatsAppSender, WhatsAppSender>().ConfigurePrimaryHttpMessageHandler(KeepAliveHandler);
        // Every AI client is metered: each attempt's time, tokens and estimated cost go to the current message's trace.
        services.AddSingleton<AiSpendGuard>();
        services.AddTransient<AiUsageHandler>();
        services.AddSingleton(p => new OpenAiKeyCheck(p.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(OpenAiKeyCheck)),
            p.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenAiOptions>>(), TimeProvider.System));
        services.AddHttpClient<IAiOrderAssistant, OpenAiOrderAssistant>(c => c.Timeout = TimeSpan.FromSeconds(30)).ConfigurePrimaryHttpMessageHandler(KeepAliveHandler)
            .AddHttpMessageHandler<AiUsageHandler>();
        services.AddHttpClient<ITurnInterpreter, OpenAiTurnInterpreter>(c => c.Timeout = TimeSpan.FromSeconds(15)).ConfigurePrimaryHttpMessageHandler(KeepAliveHandler)
            .AddHttpMessageHandler<AiUsageHandler>();
        // Per attempt (the transcriber retries once on a 5xx / network error): a stalled call must not hold the seller for 100 s (the HttpClient default).
        services.AddHttpClient<IAudioTranscriber, OpenAiAudioTranscriber>(c => c.Timeout = TimeSpan.FromSeconds(15)).AddHttpMessageHandler<AiUsageHandler>();
        services.AddHttpClient<ISpeechSynthesizer, OpenAiSpeechSynthesizer>(c => c.Timeout = TimeSpan.FromSeconds(30)).ConfigurePrimaryHttpMessageHandler(KeepAliveHandler)
            .AddHttpMessageHandler<AiUsageHandler>();
        services.AddHttpClient<IFounderAlertNotifier, FounderAlertNotifier>();
        services.AddHttpClient<IIssueReporter, IssueReporter>(c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddHttpClient<IWhatsAppMediaClient, WhatsAppMediaClient>();
        services.AddSingleton<IImagePreprocessor, Media.SkiaImagePreprocessor>();
        services.AddHttpClient<ICatalogSheetImporter, CatalogSheetImporter>();
        services.AddHttpClient<InstagramClient>();
        services.AddScoped<IInstagramClient>(sp => sp.GetRequiredService<InstagramClient>());
        services.AddSingleton(configuration.GetSection(BillingOptions.SectionName).Get<BillingOptions>() ?? new BillingOptions());
        services.AddSingleton(configuration.GetSection(DashboardOptions.SectionName).Get<DashboardOptions>() ?? new DashboardOptions());
        services.AddSingleton(configuration.GetSection(SupportOptions.SectionName).Get<SupportOptions>() ?? new SupportOptions());
        services.AddSingleton(new BuildInfo { Version = configuration[$"{BuildInfo.SectionName}:Version"] ?? configuration["GIT_SHA"] });
        services.AddSingleton(configuration.GetSection(FeatureOptions.SectionName).Get<FeatureOptions>() ?? new FeatureOptions());

        services.AddSingleton<IReceiptPdfGenerator, Pdf.ReceiptPdfGenerator>();
        // Receipts by email: registered only when SMTP is set, so the engine answers "email not enabled" instead of failing (see README).
        services.Configure<Email.MerchantEmailOptions>(configuration.GetSection(Email.MerchantEmailOptions.SectionName));
        var merchantEmail = configuration.GetSection(Email.MerchantEmailOptions.SectionName).Get<Email.MerchantEmailOptions>() ?? new Email.MerchantEmailOptions();
        if (merchantEmail.IsConfigured) services.AddSingleton<IMerchantEmailSender, Email.MerchantEmailSender>();
        services.AddSingleton<WhatsApp.WebhookMessageGate>();
        services.AddSingleton<WhatsApp.WebhookWorkQueue>();
        services.AddMemoryCache();
        services.AddSingleton<WhatsApp.WebhookInbox>();        services.AddSingleton<IExportFileWriter, Export.ExportXlsxWriter>();
        services.AddSingleton<IImportFileReader, Export.ImportFileReader>();
        services.AddSingleton<OrderTrackerBot.Application.Abstractions.ISellerDataCache, OrderTrackerBot.Infrastructure.Caching.SellerDataCache>();
        services.AddScoped<ConversationEngine>();

        return services;
    }
}
