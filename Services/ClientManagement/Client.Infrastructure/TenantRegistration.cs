using Zeka.WorkerCredentials;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Infrastructure.Authorization;
using Zeka.Extensions.MultiTenancy.Abstractions;

namespace ClientManagement.Infrastructure;

public static class TenantRegistration
{
    public static IServiceCollection AddTenantEnforcement(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IProtectedWorkerCredentialReader, LinuxProtectedWorkerCredentialReader>();
        services.TryAddSingleton<IWorkerCredentialProvider>(sp => new ProtectedWorkerCredentialProvider(
            sp.GetRequiredService<IProtectedWorkerCredentialReader>(),
            WorkerCredentialOptions.Read(configuration, WorkerCredentialEncoding.ClientProfile),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ProtectedWorkerCredentialProvider>>()));
        services.TryAddScoped<TenantContextScope>();
        services.TryAddScoped<ITenantContextAccessor>(sp => sp.GetRequiredService<TenantContextScope>());
        services.TryAddScoped<ITenantContextInitializer>(sp => sp.GetRequiredService<TenantContextScope>());
        services.AddHttpClient("TenantWorkerAccess").ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped<ICaseWorkerProjectionRead, CaseWorkerProjectionRead>();
        services.AddHttpClient<ICurrentTenantAccess, CurrentTenantAccessClient>(ConfigureAuthClient)
            .ConfigurePrimaryHttpMessageHandler(NewAuthHandler);
        services.AddHttpClient<IStaffMembershipLink, StaffMembershipClient>(ConfigureAuthClient)
            .ConfigurePrimaryHttpMessageHandler(NewAuthHandler);
        return services;

        void ConfigureAuthClient(HttpClient client)
        {
            var address = configuration["TenantAuthorization:AuthManagementUrl"];
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query))
                throw new InvalidOperationException("TenantAuthorization:AuthManagementUrl must be an HTTPS service URL.");
            client.BaseAddress = uri;
            client.Timeout = TimeSpan.FromSeconds(2);
        }

        static HttpClientHandler NewAuthHandler() => new()
        {
            AllowAutoRedirect = false, UseCookies = false
        };
    }
}
