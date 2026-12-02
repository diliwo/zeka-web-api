using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using ClientManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class UtcAssignmentPilotPersistenceTests
{
    private static readonly DateTimeOffset Boundary = new(2026, 11, 1, 6, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Adjacent_finite_and_open_cases_change_workers_at_the_same_utc_microsecond()
    {
        var before = Boundary.AddTicks(-10);
        var history = UtcAssignmentPilotStore.ValidateHistory([
            Case(2, 102, Boundary, null),
            Case(1, 101, Boundary.AddHours(-1), Boundary)
        ]);

        Assert.Equal(101, Assert.Single(history.Where(row => row.Contains(before))).WorkerId);
        Assert.Equal(102, Assert.Single(history.Where(row => row.Contains(Boundary))).WorkerId);
    }

    [Fact]
    public void Repeated_wall_clock_time_at_dst_fall_back_preserves_distinct_verified_utc_instants()
    {
        var early = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-4));
        var late = new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-5));
        Assert.Equal(early.DateTime, late.DateTime);

        var history = UtcAssignmentPilotStore.ValidateHistory([
            Case(1, 101, early.ToUniversalTime(), late.ToUniversalTime()),
            Case(2, 102, late.ToUniversalTime(), null)
        ]);
        Assert.Equal(101, Assert.Single(history.Where(row => row.Contains(early))).WorkerId);
        Assert.Equal(102, Assert.Single(history.Where(row => row.Contains(late))).WorkerId);
    }
    [Fact]
    public void A_soft_deleted_interval_is_not_implicit_authority_to_overlap()
    {
        var predecessor = Case(1, 101, Boundary.AddHours(-1), Boundary.AddTicks(10)) with { SoftDeleted = true };
        AssertUnavailable([predecessor, Case(2, 101, Boundary, null)]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Missing_or_inconsistent_bound_provenance_fails_closed(int variant)
    {
        var valid = Case(1, 101, Boundary, null);
        var row = variant switch
        {
            0 => valid with { StartProvenance = null, SoftDeleted = true },
            1 => valid with { EndProvenance = null },
            2 => valid with { EndAtUtc = Boundary.AddHours(1) },
            3 => valid with { StartAtUtc = Boundary.AddTicks(1) },
            4 => valid with { StartAtUtc = Boundary.ToOffset(TimeSpan.FromHours(-5)) },
            5 => valid with { LegacyStart = Boundary.DateTime.AddHours(1) },
            6 => Case(1, 101, Boundary, Boundary),
            7 => valid with { StartAtUtc = DateTimeOffset.MinValue, LegacyStart = DateTime.MinValue },
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        AssertUnavailable([row]);
    }

    [Fact]
    public void The_unexpanded_runtime_model_uses_only_legacy_columns()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql().Options;
        using var database = new ApplicationDbContext(options);
        var mapped = Assert.IsAssignableFrom<Microsoft.EntityFrameworkCore.Metadata.IEntityType>(
            database.Model.FindEntityType(typeof(SocialCase)));

        Assert.Equal("timestamp without time zone", mapped.FindProperty(nameof(SocialCase.StartDate))?.GetColumnType());
        Assert.Null(mapped.FindProperty(UtcAssignmentPilotDbContext.Start));
        Assert.Null(mapped.FindProperty(UtcAssignmentPilotDbContext.End));
        Assert.Null(mapped.FindProperty(UtcAssignmentPilotDbContext.StartProof));
        Assert.Null(mapped.FindProperty(UtcAssignmentPilotDbContext.EndProof));
    }

    [Fact]
    public void The_test_host_scope_requires_the_exact_pilot_target_and_stays_fenced_after_indeterminate_commit()
    {
        var organisation = Guid.NewGuid();
        var scope = new UtcAssignmentPilotScope("127.0.0.1", 49152, "zeka_utc_pilot_example", 17010, organisation, 10);
        scope.DemandCohort(organisation, 10);

        Assert.Equal(AccessFailure.Denied,
            Assert.Throws<TenantAccessException>(() => scope.DemandCohort(Guid.NewGuid(), 10)).Failure);
        Assert.Equal(AccessFailure.Denied,
            Assert.Throws<TenantAccessException>(() => scope.DemandCohort(organisation, 11)).Failure);
        Assert.Throws<InvalidOperationException>(
            () => new UtcAssignmentPilotScope("127.0.0.1", 49152, "postgres", 17010, organisation, 10));
        Assert.Throws<InvalidOperationException>(
            () => new UtcAssignmentPilotScope("192.0.2.1", 49152, "zeka_utc_pilot_example", 17010, organisation, 10));

        scope.Fence();
        Assert.Equal(AccessFailure.Unavailable,
            Assert.Throws<TenantAccessException>(() => scope.DemandCohort(organisation, 10)).Failure);
    }

    private static UtcAssignmentPilotStore.PersistedCase Case(int id, int worker, DateTimeOffset start, DateTimeOffset? end) =>
        new(id, worker, false, start.DateTime, end?.DateTime, start, end, UtcAssignmentPilotStore.ExplicitInstant,
            end.HasValue ? UtcAssignmentPilotStore.ExplicitInstant : UtcAssignmentPilotStore.ExplicitOpen);

    private static void AssertUnavailable(UtcAssignmentPilotStore.PersistedCase[] rows) =>
        Assert.Equal(AccessFailure.Unavailable,
            Assert.Throws<TenantAccessException>(() => UtcAssignmentPilotStore.ValidateHistory(rows)).Failure);
}