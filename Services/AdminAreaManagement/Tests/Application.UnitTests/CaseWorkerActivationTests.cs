using AdminAreaManagement.Application.Common.Authorization;
using AdminAreaManagement.Application.Staffs;
using AdminAreaManagement.Application.Staffs.Commands;
using AdminAreaManagement.Core.Entities;
using AdminAreaManagement.Core.Interfaces;
using Moq;
using Xunit;
using Zeka.Extensions.MultiTenancy.Abstractions;

namespace Application.UnitTests;

public sealed class CaseWorkerActivationTests
{
    [Fact]
    public async Task Active_target_creates_and_stages_one_team_free_staff_profile_without_dispatching()
    {
        var fixture = new Fixture();
        fixture.AuthorizeTarget();
        fixture.Staff.Setup(staff => staff.FindByMembershipAsync(fixture.Organisation, fixture.Membership, default))
            .ReturnsAsync((StaffMember?)null);
        StaffMember? staged = null;
        fixture.Outbox.Setup(outbox => outbox.Stage(It.IsAny<StaffMember>(), null))
            .Callback<StaffMember, Team?>((staff, _) => staged = staff);

        Assert.Equal(1, await fixture.Handler.Handle(new(fixture.Membership), default));

        var active = Assert.IsType<StaffMember>(staged);
        Assert.Equal(fixture.Membership, active.OrganisationMembershipId);
        Assert.Equal("Synthetic", active.FirstName);
        Assert.False(active.Softdelete);
        Assert.Null(active.TeamId);
        Assert.Null(active.Team);
        fixture.Staff.Verify(staff => staff.Persist(active), Times.Once);
        fixture.Repository.Verify(repository => repository.SaveAsync(), Times.Once);
        fixture.Outbox.Verify(outbox => outbox.Stage(active, null), Times.Once);
        fixture.Outbox.Verify(outbox => outbox.DispatchAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Repeated_activation_returns_existing_revision_without_a_duplicate_write_or_projection()
    {
        var fixture = new Fixture();
        fixture.AuthorizeTarget();
        var existing = StaffMember.EnableCaseWorker(fixture.Membership, "Synthetic", "Member", "synthetic-member");
        existing.AdvanceProjectionVersion();
        fixture.Staff.Setup(staff => staff.FindByMembershipAsync(fixture.Organisation, fixture.Membership, default))
            .ReturnsAsync(existing);

        Assert.Equal(existing.ProjectionVersion, await fixture.Handler.Handle(new(fixture.Membership), default));
        fixture.Staff.Verify(staff => staff.Persist(It.IsAny<StaffMember>()), Times.Never);
        fixture.Repository.Verify(repository => repository.SaveAsync(), Times.Never);
        fixture.Outbox.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Unavailable_target_authority_stops_before_staff_or_outbox_access()
    {
        var fixture = new Fixture();
        fixture.Members.Setup(members => members.ReadActivationProfileAsync(fixture.Organisation, fixture.Membership, default))
            .ReturnsAsync((CaseWorkerProfile?)null);

        var denial = await Assert.ThrowsAsync<TenantAccessException>(() =>
            fixture.Handler.Handle(new(fixture.Membership), default));
        Assert.Equal(AccessFailure.Denied, denial.Failure);
        fixture.Staff.VerifyNoOtherCalls();
        fixture.Outbox.VerifyNoOtherCalls();
        fixture.Repository.Verify(repository => repository.SaveAsync(), Times.Never);
    }

    private sealed class Fixture
    {
        internal readonly Guid Organisation = Guid.NewGuid();
        internal readonly Guid Membership = Guid.NewGuid();
        internal Mock<IRepositoryManager> Repository { get; } = new();
        internal Mock<IStaffMemberRepository> Staff { get; } = new();
        internal Mock<IStaffMembershipLink> Members { get; } = new();
        internal Mock<IStaffProjectionOutbox> Outbox { get; } = new();
        internal ActivateCaseWorkerHandler Handler { get; }

        internal Fixture()
        {
            var scope = new TenantContextScope();
            scope.Establish(new TenantContext(new TenantId(Organisation), "synthetic-owner"));
            Repository.SetupGet(repository => repository.StaffMember).Returns(Staff.Object);
            Repository.Setup(repository => repository.SaveAsync()).Returns(Task.CompletedTask);
            Handler = new(Repository.Object, Members.Object, Outbox.Object, scope);
        }

        internal void AuthorizeTarget() => Members.Setup(members =>
            members.ReadActivationProfileAsync(Organisation, Membership, default))
            .ReturnsAsync(new CaseWorkerProfile(Membership, "Synthetic", "Member", "synthetic-member"));
    }
}
