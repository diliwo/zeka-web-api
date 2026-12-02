using ClientManagement.Application.Common.Authorization;

namespace ClientManagement.Application.BeneficiaryCreation;

public sealed record CreateBeneficiaryV1(
    string FirstName,
    string LastName,
    DateOnly? DateOfBirth,
    string? Gender,
    string? Pronouns,
    string? Street,
    string? Number,
    string? Box,
    string? City,
    string? Zip,
    string? Country,
    IReadOnlyList<string> Emails,
    IReadOnlyList<string> PhoneNumbers);

public sealed record BeneficiaryCreationWorker(int Id, long Version, Guid ProjectionEventId, string DisplayName);

public sealed record BeneficiaryCreationEligibility(string Status, string? AssignedSocialWorker);

public sealed record BeneficiaryCreatedV1(int ClientId);

public sealed class BeneficiaryCreationConflictException : Exception
{
    public const string Code = "BENEFICIARY_CREATE_REQUEST_CONFLICT";
}

public sealed class BeneficiaryCreationReceiptCollisionException : Exception;

public sealed class BeneficiaryCreationWorkerUnavailableException : Exception
{
    public const string Code = "BENEFICIARY_CREATE_WORKER_UNAVAILABLE";
}

public sealed class BeneficiaryCreationOutcomeUnconfirmedException : Exception
{
    public const string Code = "BENEFICIARY_CREATE_OUTCOME_UNCONFIRMED";
}

public interface IBeneficiaryCreationStore
{
    Task VerifyProfileAsync(BeneficiaryCreationActor actor, CancellationToken cancellationToken);
    Task<BeneficiaryCreationWorker?> ResolveWorkerAsync(
        BeneficiaryCreationActor actor, CancellationToken cancellationToken);
    Task<int?> FindSavedAsync(BeneficiaryCreationActor actor, string idempotencyKey,
        CreateBeneficiaryV1? input, CancellationToken cancellationToken);
    Task<int> CreateAsync(BeneficiaryCreationActor actor, BeneficiaryCreationWorker worker,
        CreateBeneficiaryV1 input, string idempotencyKey, DateTimeOffset startsAtUtc,
        CancellationToken cancellationToken);
    Task<DateTimeOffset> ReadDatabaseUtcAsync(CancellationToken cancellationToken);
}
