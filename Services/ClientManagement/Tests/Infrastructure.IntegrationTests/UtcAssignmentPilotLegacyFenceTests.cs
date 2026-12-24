using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Lifecycle;
using ClientManagement.Infrastructure.Persistence;
using ClientManagement.Infrastructure.Persistence.Lifecycle;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Zeka.Lifecycle.Contracts;

namespace Infrastructure.IntegrationTests;

public sealed class UtcAssignmentPilotLegacyFenceTests
{
    [Fact]
    public async Task Legacy_export_cannot_reserve_stage_or_release_in_the_pilot_host()
    {
        var organisation = Guid.NewGuid();
        var effects = new ForbiddenExportEffects();
        using var database = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().Options);
        using var services = new ServiceCollection()
            .AddSingleton(database)
            .AddSingleton<ITenantTransactionExecutor>(effects)
            .AddSingleton<IClientExportArtifactStore>(effects)
            .AddSingleton<IClientExportFixtureScope>(new ClientExportFixtureScope(organisation))
            .AddSingleton(TimeProvider.System)
            .AddScoped<IClientOrganisationExportParticipant, ClientOrganisationExportParticipant>()
            .AddUtcAssignmentPilotReaders()
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var participant = scope.ServiceProvider.GetRequiredService<IClientOrganisationExportParticipant>();

        var header = new LifecycleMessageHeaderV1(Guid.NewGuid(), organisation, 1, ClientExportContract.ParticipantId,
            LifecycleContractV1.Version, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var instant = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        const string fixtureFence = "test-fence";
        var entered = new OrganisationExportFenceEnteredV1(header, fixtureFence, 1, instant);
        var evidence = new CompleteExportFenceEvidenceV1(Guid.NewGuid(), new string('a', 64),
            [new(ClientExportContract.ParticipantId, LifecycleContractV1.Version)], [new(entered)]);

        var attempts = new Func<Task>[]
        {
            () => participant.EnterFenceAsync(new(header)),
            () => participant.StageAsync(new(header, instant, evidence)),
            () => participant.ReleaseFenceAsync(new(header, fixtureFence))
        };
        foreach (var attempt in attempts)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(attempt);
            Assert.Equal("client_export_utc_pilot_fenced", error.Message);
        }
    }

    private sealed class ForbiddenExportEffects : ITenantTransactionExecutor, IClientExportArtifactStore
    {
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) => throw Unexpected();
        public Task ExecuteAsync(Func<CancellationToken, Task> work, CancellationToken token) => throw Unexpected();
        public Task<T> ExecuteOrdinaryAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) => throw Unexpected();
        public Task ExecuteOrdinaryAsync(Func<CancellationToken, Task> work, CancellationToken token) => throw Unexpected();
        public Task<T> ExecuteLifecycleAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) => throw Unexpected();
        public Task ExecuteLifecycleAsync(Func<CancellationToken, Task> work, CancellationToken token) => throw Unexpected();
        public Task<T> ExecuteOnceAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) => throw Unexpected();
        public Task<T> ExecuteOrdinaryOnceAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) => throw Unexpected();
        public Task<ClientExportArtifactReceipt> WriteVerifiedAsync(Guid organisation, Guid operation,
            ClientExportArtifactWrite artifact, CancellationToken token) => throw Unexpected();
        public Task VerifyExactAsync(Guid organisation, Guid operation, string set,
            IReadOnlyCollection<ClientExportArtifactReceipt> receipts, CancellationToken token) => throw Unexpected();

        private static InvalidOperationException Unexpected() =>
            new("Pilot export contacted transactions or the artifact store.");
    }
}
