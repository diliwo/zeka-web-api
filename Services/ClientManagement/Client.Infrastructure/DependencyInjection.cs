using ClientManagement.Application.Clients.Queries.MyClients;
using ClientManagement.Application.Common.Helpers;
using ClientManagement.Core.Entities;
using ClientManagement.Core.Interfaces;
using ClientManagement.Core.ValueObjects;
using ClientManagement.Infrastructure.Persistence;
using ClientManagement.Infrastructure.Persistence.Configurations;
using ClientManagement.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ClientManagement.Application.Common.Authorization;
using Microsoft.Extensions.Hosting;
using Zeka.PersistenceSecurity;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClientManagement.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(x => new FileRepositorySettings(configuration.GetValue<string>("FileServerPath")));

        services.AddTenantEnforcement(configuration);
        services.TryAddSingleton<ITenantAttemptOrderObserver, NullTenantAttemptOrderObserver>();
        var runtimeConnection = configuration.GetConnectionString("ClientApiConnection");
        if (string.IsNullOrWhiteSpace(runtimeConnection))
            throw new InvalidOperationException("ConnectionStrings:ClientApiConnection is required.");
        services.AddSingleton<IHostedService>(_ => new RuntimeDatabaseIdentityValidator(
            runtimeConnection, "zeka_client_runtime"));
        services.AddScoped<TenantTransactionAttemptState>();
        services.AddScoped<ClientManagement.Application.ActionWrites.ActionWriteAuthorityScope>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<Authorization.IActionAuthorityServiceCredential,
            Authorization.UnprovisionedActionAuthorityCredential>();
        services.AddHttpClient("ActionAuthority").ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped<ClientManagement.Application.ActionWrites.IActionAuthorityReads,
            Authorization.ActionAuthorityClient>();
        services.AddScoped<TenantCommandGuard>();
        services.AddScoped<TenantTransactionExecutor>();
        services.AddScoped<ITenantTransactionExecutor>(sp => sp.GetRequiredService<TenantTransactionExecutor>());
        services.AddScoped<IMyClientsReadSnapshot>(sp => sp.GetRequiredService<TenantTransactionExecutor>());
        services.AddSingleton(MyClientsSyntheticScope.Read(configuration));
        services.AddSingleton<BeneficiaryCreationSyntheticScope>();
        services.AddScoped<BeneficiaryCreationStore>();
        services.AddScoped<ClientManagement.Application.BeneficiaryCreation.IBeneficiaryCreationStore>(sp =>
            sp.GetRequiredService<BeneficiaryCreationStore>());
        services.AddScoped<IMyClientsAssignmentReads, MyClientsAssignmentReads>();
        services.TryAddScoped<PostCommitNotifications>();
        services.AddScoped<IClientParentLock, ClientParentLock>();
        services.AddScoped<ClientManagement.Application.ActionWrites.IActionWriteStore, Persistence.ActionWriteStore>();
        services.AddScoped<ClientManagement.Application.BeneficiaryB1.IBeneficiaryB1Store,
            Persistence.BeneficiaryB1Store>();
        services.AddScoped<ClientManagement.Application.BeneficiaryB1.BeneficiaryB1Service>();
        services.AddSingleton<ClientManagement.Application.ActionWrites.IActionWriteActivationGate,
            ClientManagement.Application.ActionWrites.ClosedActionWriteActivationGate>();
        services.AddDbContext<ApplicationDbContext>((provider, options) =>
            options.UseNpgsql(
                runtimeConnection,
                builder => builder.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName)
                    .EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(200), null))
                .AddInterceptors(provider.GetRequiredService<TenantCommandGuard>())
                .AddInterceptors(provider.GetServices<IInterceptor>()));

        services.AddTransient<IMonitoringActionRepository, MonitoringActionRepository>(); ;
        services.AddTransient<ILanguageRepository, LanguageRepository>();
        services.AddHttpContextAccessor();
        //services.AddTransient<IFileService, FileService>();
        services.AddTransient<IDateTime, DateTimeService>();
        services.AddScoped<ISortHelper<SchoolRegistration>, SortHelper<SchoolRegistration>>();
        services.AddScoped<IRepositoryManager, RepositoryManager>();
        services.Configure<GenericReadRepository<Reward>>(configuration.GetSection(ConfigurationKeys.Rewards));
        services.AddSingleton<IGenericReadRepository<Reward>, GenericReadRepository<Reward>>(sp =>
            sp.GetRequiredService<IOptions<GenericReadRepository<Reward>>>().Value); // TODO : move into RepositoryManager

        services.Configure<GenericReadRepository<ReasonOfClosure>>(configuration.GetSection(ConfigurationKeys.ReasonOfClosure));
        services.AddSingleton<IGenericReadRepository<ReasonOfClosure>, GenericReadRepository<ReasonOfClosure>>(sp =>
            sp.GetRequiredService<IOptions<GenericReadRepository<ReasonOfClosure>>>().Value); // TODO : move into RepositoryManager

        return services;
    }
}
