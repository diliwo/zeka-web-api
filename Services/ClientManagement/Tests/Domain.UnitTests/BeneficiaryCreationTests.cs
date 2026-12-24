using ClientManagement.Core.Entities;
using Xunit;

namespace Domain.UnitTests;

public sealed class BeneficiaryCreationTests
{
    private static readonly DateTime Start = new DateTime(2026, 10, 25, 14, 30, 0, DateTimeKind.Utc)
        .AddTicks(1234560);

    [Theory]
    [InlineData(-10, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    public void Initial_case_is_current_from_exact_instant_independent_of_legacy_day(int ticks, bool current)
    {
        var client = Client.CreateSelfAssigned("Fictional", "Beneficiary", null, null, null, null,
            [], [], Guid.NewGuid(), Guid.NewGuid(), Start);
        var assignment = SocialCase.StartSelfAssignment(client, 9, Start);

        Assert.Equal(Start, assignment.StartedAtUtc);
        Assert.Equal(Start.Ticks, assignment.StartDate.Ticks);
        Assert.Equal(DateTimeKind.Unspecified, assignment.StartDate.Kind);
        Assert.Null(assignment.EndDate);
        Assert.Equal(9, assignment.SocialWorkerId);
        Assert.Equal(current, CurrentAssignment.ActiveAt(Start.AddTicks(ticks), Start.Date.AddDays(-1))
            .Compile()(assignment));
    }

    [Fact]
    public void Historical_case_keeps_its_original_half_open_calendar_boundary()
    {
        var legacy = new SocialCase
        {
            StartDate = new DateTime(2026, 10, 24),
            EndDate = new DateTime(2026, 10, 26)
        };
        Assert.Null(legacy.StartedAtUtc);
        Assert.True(CurrentAssignment.ActiveAt(Start, new DateTime(2026, 10, 24)).Compile()(legacy));
        Assert.False(CurrentAssignment.ActiveAt(Start, new DateTime(2026, 10, 26)).Compile()(legacy));
    }

    [Fact]
    public void New_beneficiary_uses_attribution_and_only_supplied_personal_fields()
    {
        var member = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var emails = new[] { "one@example.test", "two@example.test" };
        var client = Client.CreateSelfAssigned("Fictional", "Beneficiary", null, null, "they", "4B",
            emails, ["+32000000001", "+32000000002"], member, subject, Start);

        Assert.Equal(member, client.CreatorMembershipId);
        Assert.Equal(subject, client.CreatorSubjectId);
        Assert.Equal(Start, client.CreatedAtUtc);
        Assert.Null(client.Ssn);
        Assert.Null(client.ReferenceNumber);
        Assert.Null(client.BirthDate);
        Assert.Null(client.GenderIdentity);
        Assert.Equal("they", client.Pronouns);
        Assert.Equal("4B", client.AddressBox);
        Assert.Equal(emails, client.EmailAddresses);
        Assert.NotSame(emails, client.EmailAddresses);
        Assert.Equal(2, client.PhoneNumbers!.Length);
    }
}
