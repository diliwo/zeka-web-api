using AuthManager.Infrastructure.CustomTokenProviders;
using AuthManager.Application.Common.Interfaces;
using AuthManager.Infrastructure.Identity;
using AuthManager.Infrastructure.Identity.Models;
using AuthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AuthManager.Application.Common.Auditing;
using AuthManager.Application.Common.Idempotency;
using AuthManager.Application.Common.Outbox;
using AuthManager.Infrastructure.Outbox;
using AuthManager.Infrastructure.Persistence.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Zeka.PersistenceSecurity;
using AuthManager.Application.Lifecycle;
using AuthManager.Infrastructure.Lifecycle;
using AuthManager.Application.Provisioning;
using AuthManager.Infrastructure.Provisioning;

namespace AuthManager.Infrastructure;

public static class DependencyInjection
{
    public static void Infrastructure(this IServiceCollection services, IConfigurationManager configuration)
    {
        var runtimeConnection = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(runtimeConnection))
            throw new InvalidOperationException("ConnectionStrings:Default is required.");
        services.AddSingleton<IHostedService>(_ => new RuntimeDatabaseIdentityValidator(
            runtimeConnection, "zeka_auth_runtime"));
        services.AddDbContext<AuthDbContext>(options =>
            options.UseNpgsql(
                runtimeConnection,
                npgsqlOptionsAction: npgsqlOptions =>
                {
                    npgsqlOptions.EnableRetryOnFailure(
                        maxRetryCount: 5,
                        maxRetryDelay: TimeSpan.FromSeconds(40),
                        errorCodesToAdd: new List<string> { "0" });
                }));

        // to revert to the pre-6.0 behavior to avoid the timeZone mapping
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        services.AddOnboardingPersistenceFoundations(configuration);
        services.AddSingleton(BrowserSessionPolicy.Read(configuration));
        services.AddScoped<BrowserSessions>();
        services.AddScoped<AuthManager.Application.Authentication.IBrowserSessions>(provider => provider.GetRequiredService<BrowserSessions>());
        services.AddScoped<AuthManager.Application.Authorization.ICurrentTenantAccess, CurrentTenantAccessResolver>();
        services.AddScoped<AuthManager.Application.Authorization.IEligibleOrganisations, EligibleOrganisationsResolver>();
        services.AddScoped<AuthManager.Application.Authorization.IAssigneeEligibility, AssigneeEligibilityResolver>();
        services.AddScoped<AuthManager.Application.Authorization.IOrganisationTimeZone, OrganisationTimeZoneResolver>();
        services.AddScoped<AuthManager.Application.Lifecycle.LifecycleAdmission>();
        services.AddScoped<AuthManager.Application.Lifecycle.ILifecycleAdmissionStore, Persistence.Lifecycle.LifecycleAdmissionStore>();
        services.AddScoped<AuthManager.Application.Lifecycle.ILifecycleRegistryReader, Persistence.Lifecycle.LifecycleRegistryReader>();
        services.AddScoped<AuthManager.Application.Authorization.IActiveOrganisationMembership, ActiveOrganisationMembership>();
        services.AddScoped<AuthManager.Application.Authorization.ICaseWorkerMembershipDirectory, ActiveOrganisationMembership>();
        services.AddScoped<AuthManager.Application.Authorization.IMembershipPermissionGrantStore, MembershipPermissionGrantStore>();
        services.TryAddSingleton<IReviewedExportCategoryInventory, ReviewedExportCategoryInventoryV1>();
        services.TryAddSingleton<IExportPackageAssembler, DeterministicExportPackageAssembler>();
        services.TryAddSingleton<UnconfiguredExportStorage>();
        services.TryAddSingleton<IExportArtifactSource>(provider => provider.GetRequiredService<UnconfiguredExportStorage>());
        services.TryAddSingleton<IExportArtifactSink>(provider => provider.GetRequiredService<UnconfiguredExportStorage>());
        services.TryAddSingleton<IExportPackageSink>(provider => provider.GetRequiredService<UnconfiguredExportStorage>());
        services.AddScoped<ILifecycleExportStore, Persistence.Lifecycle.LifecycleExportStore>();
        services.AddScoped<AuthExportParticipant>();
        services.AddScoped<ILifecycleClosureStore, Persistence.Lifecycle.LifecycleClosureStore>();
        services.AddScoped<AuthClosureParticipant>();

        if (configuration.GetValue<bool>($"{OutboxDispatcherOptions.SectionName}:Enabled"))
            services.AddHostedService<OutboxBackgroundService>();
    }

    public static IServiceCollection AddVerificationRegistration(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        var options = Onboarding.RegistrationOptions.Read(configuration, environment);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Onboarding.RegistrationOptions>(_ => options);
        services.AddSingleton<Onboarding.VerificationTokenService>();
        services.AddScoped<AuthManager.Application.Onboarding.IRegistrationService, Onboarding.RegistrationService>();
        if (options.Enabled)
        {
            services.AddSingleton<Onboarding.RegistrationReadiness>();
            services.AddHostedService(provider => provider.GetRequiredService<Onboarding.RegistrationReadiness>());
            services.AddHealthChecks().AddCheck<RegistrationReadinessHealth>("onboarding-registration", tags: ["ready"]);
        }
        if (options.MailpitEnabled)
        {
            services.AddScoped<Onboarding.IVerificationMailDelivery, Onboarding.LocalStackMailpitDelivery>();
            services.AddScoped<Onboarding.VerificationMailDispatcher>();
            services.AddHostedService<Onboarding.VerificationMailWorker>();
        }
        return services;
    }

    public static IServiceCollection AddBrowserOrganisationCreation(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddSingleton(BrowserOrganisationCreationPolicy.Read(configuration, environment));
        services.AddScoped<IBrowserOrganisationCreation, BrowserOrganisationCreationService>();
        return services;
    }

    private sealed class RegistrationReadinessHealth(Onboarding.RegistrationReadiness readiness) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(readiness.IsReady ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("Onboarding registration unavailable."));
    }

    public static IServiceCollection AddOnboardingPersistenceFoundations(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IIdempotencyStore, IdempotencyStore>();
        services.AddScoped<IAuditWriter, AuditWriter>();
        services.AddScoped<IOutboxWriter, OutboxWriter>();
        services.TryAddScoped<IOutboxMessagePublisher, UnconfiguredOutboxMessagePublisher>();
        services.TryAddScoped<IOutboxPublicationActivityClassifier,
            LifecycleOutboxPublicationActivityClassifier>();
        services.AddScoped<IOutboxDispatcher, OutboxDispatcher>();
        services.Configure<OutboxDispatcherOptions>(
            configuration.GetSection(OutboxDispatcherOptions.SectionName));
        return services;
    }

    public static WebApplicationBuilder ConfigureMicrosoftIdentity(this WebApplicationBuilder builder)
    {
        builder.Services.TryAddScoped<Onboarding.RegistrationIdentityCancellation>();
        builder.Services.AddIdentity<User, IdentityRole<Guid>>(options =>
        {
            options.Password.RequiredLength = 8;
            options.Password.RequireDigit = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireNonAlphanumeric = true;
            options.User.RequireUniqueEmail = true;
            options.SignIn.RequireConfirmedEmail = true;
            options.Tokens.EmailConfirmationTokenProvider = "emailconfirmation";
            options.Lockout.MaxFailedAccessAttempts = 3;
        })
        .AddEntityFrameworkStores<AuthDbContext>()
        .AddUserManager<Onboarding.RegistrationUserManager>()
        .AddDefaultTokenProviders()
        .AddTokenProvider<EmailConfirmationTokenProvider<User>>("emailconfirmation");

        builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
            options.TokenLifespan = TimeSpan.FromHours(2));

        builder.Services.Configure<EmailConfirmationTokenProviderOptions>(options =>
            options.TokenLifespan = TimeSpan.FromDays(3));

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddScoped<IAuthenticationService, IdentityAuthenticationService>();

        return builder;
    }
}
