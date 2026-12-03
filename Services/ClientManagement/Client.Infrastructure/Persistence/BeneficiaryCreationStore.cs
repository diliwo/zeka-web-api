using System.Security.Cryptography;
using ClientManagement.Application.BeneficiaryCreation;
using ClientManagement.Application.Common.Authorization;
using ClientManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace ClientManagement.Infrastructure.Persistence;

internal sealed class BeneficiaryCreationStore(ApplicationDbContext database, TenantOperation operation,
    TenantTransactionAttemptState attempt, BeneficiaryCreationSyntheticScope scope, MyClientsSyntheticScope oldScope)
    : IBeneficiaryCreationStore
{
    internal const string Operation = "CreateBeneficiary.v1";
    private const int MaxBeneficiaries = 250;
    private const string ReceiptKeyIndex = "IX_IdempotencyReceipts_OrganisationId_ActorMembershipId_Operat~";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(1);

    public Task VerifyProfileAsync(BeneficiaryCreationActor actor, CancellationToken cancellationToken)
    {
        DemandActor(actor);
        return VerifyCohortAsync(actor.OrganisationId, cancellationToken);
    }

    internal async Task VerifyCohortAsync(Guid organisation, CancellationToken cancellationToken)
    {
        await scope.DemandAsync(database, attempt, oldScope, organisation, cancellationToken);

        // Count all RLS-visible rows before reading through the normal EF filters. A hidden or
        // unverified row must invalidate the cohort without turning off those filters.
        var counts = await ReadCohortCountsAsync(organisation, cancellationToken);
        if (counts.Clients > MaxBeneficiaries || counts.Clients != counts.Cases || counts.Clients != counts.Receipts)
            throw BeneficiaryCreationSyntheticScope.Unavailable();

        var clients = await database.Clients.AsNoTracking()
            .Where(c => c.OrganisationId == organisation).Take(MaxBeneficiaries + 1)
            .Select(c => new
            {
                c.Id, c.CreatorMembershipId, c.CreatorSubjectId, c.CreatedAtUtc, c.Softdelete,
                c.FirstName, c.LastName, c.BirthDate, c.GenderIdentity, c.Pronouns, c.AddressBox,
                Street = EF.Property<string?>(c, "AddressStreet"),
                Number = EF.Property<string?>(c, "AddressNumber"),
                City = EF.Property<string?>(c, "AddressCity"),
                Zip = EF.Property<string?>(c, "AddressPostalCode"),
                Country = EF.Property<string?>(c, "AddressCountry"),
                c.EmailAddresses, c.PhoneNumbers, c.Ssn, c.ReferenceNumber
            }).ToArrayAsync(cancellationToken);
        var assignments = await database.SocialCases.AsNoTracking()
            .Where(s => s.OrganisationId == organisation).Take(MaxBeneficiaries + 1)
            .Select(s => new
            {
                s.ClientId, s.SocialWorkerId, WorkerMembershipId = (Guid?)s.SocialWorker.OrganisationMembershipId,
                s.StartDate, s.StartedAtUtc, s.EndDate, s.Softdelete
            }).ToArrayAsync(cancellationToken);
        var receipts = await database.IdempotencyReceipts.AsNoTracking()
            .Where(r => r.OrganisationId == organisation && r.Operation == Operation)
            .Take(MaxBeneficiaries + 1).ToArrayAsync(cancellationToken);
        if (clients.Length != counts.Clients || assignments.Length != counts.Cases || receipts.Length != counts.Receipts)
            throw BeneficiaryCreationSyntheticScope.Unavailable();

        var assignmentsByClient = assignments.ToLookup(s => s.ClientId);
        var receiptsByClient = receipts.ToLookup(r => r.ClientId);
        foreach (var client in clients)
        {
            var cases = assignmentsByClient[client.Id].ToArray();
            var saved = receiptsByClient[client.Id].ToArray();
            if (cases.Length != 1 || saved.Length != 1
                || client.CreatorMembershipId is not { } member || member == Guid.Empty
                || client.CreatorSubjectId is not { } subject || subject == Guid.Empty
                || client.CreatedAtUtc is not { } instant || instant.Kind != DateTimeKind.Utc
                || client.Softdelete || client.Ssn is not null || client.ReferenceNumber is not null
                || client.EmailAddresses is null || client.PhoneNumbers is null
                || cases[0].StartedAtUtc != instant || cases[0].EndDate.HasValue || cases[0].Softdelete
                || cases[0].StartDate != DateTime.SpecifyKind(instant, DateTimeKind.Unspecified)
                || cases[0].WorkerMembershipId != member
                || saved[0].ActorMembershipId != member || saved[0].Softdelete || saved[0].ResultVersion != 1
                || saved[0].RetainUntilUtc - instant != Retention || saved[0].InteractionId.HasValue
                || saved[0].FollowUpActionId.HasValue || saved[0].ActionChangeId.HasValue)
                throw BeneficiaryCreationSyntheticScope.Unavailable();

            var input = new CreateBeneficiaryV1(client.FirstName, client.LastName,
                client.BirthDate is { } dob ? DateOnly.FromDateTime(dob) : null,
                client.GenderIdentity, client.Pronouns, client.Street, client.Number, client.AddressBox,
                client.City, client.Zip, client.Country, client.EmailAddresses, client.PhoneNumbers);
            var expected = Metadata(ReadMetadataVersion(saved[0].CanonicalMetadata), organisation,
                member, subject, saved[0].ClientKey, input, cases[0].SocialWorkerId, instant);
            if (!EqualDigest(expected, saved[0].CanonicalMetadata))
                throw BeneficiaryCreationSyntheticScope.Unavailable();
        }
    }

    private async Task<(int Clients, int Cases, int Receipts)> ReadCohortCountsAsync(
        Guid organisation, CancellationToken cancellationToken)
    {
        await using var command = database.Database.GetDbConnection().CreateCommand();
        command.Transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            SELECT
                (SELECT count(*)::integer FROM (
                    SELECT 1 FROM public."Clients" WHERE "OrganisationId" = @organisation LIMIT @limit) AS clients),
                (SELECT count(*)::integer FROM (
                    SELECT 1 FROM public."SocialCases" WHERE "OrganisationId" = @organisation LIMIT @limit) AS cases),
                (SELECT count(*)::integer FROM (
                    SELECT 1 FROM public."IdempotencyReceipts" WHERE "OrganisationId" = @organisation
                       AND "Operation" = @operation LIMIT @limit) AS receipts)
            """;
        AddParameter("organisation", organisation);
        AddParameter("operation", Operation);
        AddParameter("limit", MaxBeneficiaries + 1);
        if (!attempt.Allows(command)) throw BeneficiaryCreationSyntheticScope.Unavailable();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw BeneficiaryCreationSyntheticScope.Unavailable();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));

        void AddParameter(string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    public async Task<BeneficiaryCreationWorker?> ResolveWorkerAsync(
        BeneficiaryCreationActor actor, CancellationToken cancellationToken)
    {
        DemandActor(actor);
        return await WorkerAsync(actor.OrganisationId, actor.MembershipId, cancellationToken);
    }

    internal async Task<BeneficiaryCreationWorker?> WorkerAsync(Guid organisation, Guid membership,
        CancellationToken cancellationToken)
    {
        var workers = await database.SocialWorkers.AsNoTracking()
            .Where(w => w.OrganisationId == organisation && w.OrganisationMembershipId == membership)
            .Select(w => new
            {
                w.Id, w.Softdelete, w.ProjectionVersion, w.LastProjectionEventId, w.FirstName, w.LastName
            }).Take(2).ToArrayAsync(cancellationToken);
        if (workers.Length != 1 || workers[0] is not { Id: > 0, Softdelete: false, ProjectionVersion: > 0 } worker
            || worker.LastProjectionEventId == Guid.Empty)
            return null;
        return new(worker.Id, worker.ProjectionVersion, worker.LastProjectionEventId,
            worker.FirstName + " " + worker.LastName);
    }

    public async Task<int?> FindSavedAsync(BeneficiaryCreationActor actor, string idempotencyKey,
        CreateBeneficiaryV1? input, CancellationToken cancellationToken)
    {
        DemandActor(actor);
        var receipt = await database.IdempotencyReceipts.AsNoTracking().SingleOrDefaultAsync(r =>
            r.OrganisationId == actor.OrganisationId && r.ActorMembershipId == actor.MembershipId
            && r.Operation == Operation && r.ClientKey == idempotencyKey, cancellationToken);
        if (receipt is null) return null;
        var now = (await ReadDatabaseUtcAsync(cancellationToken)).UtcDateTime;
        if (receipt.RetainUntilUtc <= now)
        {
            if (input is not null) throw new BeneficiaryCreationConflictException();
            return null;
        }
        var visible = actor.CanViewAll ? database.Clients : database.AssignedClients(actor.MembershipId);
        var original = await visible.AsNoTracking()
            .Where(c => c.Id == receipt.ClientId && c.OrganisationId == actor.OrganisationId
                && c.CreatorSubjectId == actor.SubjectId && c.CreatorMembershipId == actor.MembershipId)
            .Select(c => new { c.CreatedAtUtc, WorkerId = c.SocialCases.Select(s => s.SocialWorkerId).SingleOrDefault() })
            .SingleOrDefaultAsync(cancellationToken);
        if (original?.CreatedAtUtc is not { } started || original.WorkerId <= 0)
            throw new TenantAccessException(AccessFailure.Denied);
        if (input is not null && !EqualDigest(Metadata(ReadMetadataVersion(receipt.CanonicalMetadata),
            actor.OrganisationId, actor.MembershipId, actor.SubjectId, idempotencyKey, input, original.WorkerId,
            started), receipt.CanonicalMetadata))
            throw new BeneficiaryCreationConflictException();
        return receipt.ClientId;
    }

    public async Task<int> CreateAsync(BeneficiaryCreationActor actor, BeneficiaryCreationWorker worker,
        CreateBeneficiaryV1 input, string idempotencyKey, DateTimeOffset startsAtUtc, CancellationToken cancellationToken)
    {
        DemandActor(actor);
        if (await database.Clients.AsNoTracking().CountAsync(
                c => c.OrganisationId == actor.OrganisationId, cancellationToken) >= MaxBeneficiaries)
            throw BeneficiaryCreationSyntheticScope.Unavailable();

        var instant = startsAtUtc.UtcDateTime;
        var client = Client.CreateSelfAssigned(input.FirstName, input.LastName, input.DateOfBirth,
            input.Gender, input.Pronouns, input.Box, input.Emails, input.PhoneNumbers,
            actor.MembershipId, actor.SubjectId, instant);
        var assignment = SocialCase.StartSelfAssignment(client, worker.Id, instant);
        var receipt = new IdempotencyReceipt
        {
            Client = client,
            ActorMembershipId = actor.MembershipId,
            Operation = Operation,
            ClientKey = idempotencyKey,
            CanonicalMetadata = Metadata(scope.ActiveKeyVersion, actor.OrganisationId, actor.MembershipId,
                actor.SubjectId, idempotencyKey, input, worker.Id, instant),
            ResultVersion = 1,
            RetainUntilUtc = instant.Add(Retention)
        };
        client.AssignToOrganisation(actor.OrganisationId);
        assignment.AssignToOrganisation(actor.OrganisationId);
        receipt.AssignToOrganisation(actor.OrganisationId);
        try
        {
            await database.SaveInitialBeneficiaryAsync(client, assignment, receipt, input, cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ReceiptKeyIndex, SchemaName: "public",
                TableName: "IdempotencyReceipts"
            })
        {
            throw new BeneficiaryCreationReceiptCollisionException();
        }
        return client.Id;
    }

    public async Task<DateTimeOffset> ReadDatabaseUtcAsync(CancellationToken cancellationToken)
    {
        await using var command = database.Database.GetDbConnection().CreateCommand();
        command.Transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT pg_catalog.clock_timestamp()";
        if (!attempt.Allows(command) || await command.ExecuteScalarAsync(cancellationToken) is not DateTime
            { Kind: DateTimeKind.Utc } now)
            throw BeneficiaryCreationSyntheticScope.Unavailable();
        return new DateTimeOffset(now);
    }

    private void DemandActor(BeneficiaryCreationActor actor)
    {
        if (actor.OrganisationId == Guid.Empty || actor.MembershipId == Guid.Empty || actor.SubjectId == Guid.Empty
            || operation.OrganisationId != actor.OrganisationId || operation.MembershipId != actor.MembershipId
            || !Guid.TryParseExact(operation.SubjectId, "D", out var subject) || subject != actor.SubjectId
            || !attempt.IsActive
            || attempt.OrganisationId != actor.OrganisationId)
            throw new TenantAccessException(AccessFailure.Denied);
    }

    private string Metadata(int version, Guid organisation, Guid member, Guid subject, string key,
        CreateBeneficiaryV1 input, int workerId, DateTime startedAtUtc) =>
        "v" + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
        Convert.ToHexString(scope.Sign(version, new
        {
            Operation, Organisation = organisation, Member = member, Subject = subject, Key = key,
            Worker = workerId, StartedAtUtc = startedAtUtc, Input = input
        }));

    private static int ReadMetadataVersion(string metadata)
    {
        var separator = metadata.IndexOf(':');
        if (separator <= 1 || metadata[0] != 'v' || metadata.Length - separator != 65
            || !BeneficiaryCreationSyntheticScope.TryReadVersion(metadata[1..separator], out var version))
            throw BeneficiaryCreationSyntheticScope.Unavailable();
        return version;
    }

    private static bool EqualDigest(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(expected),
            System.Text.Encoding.ASCII.GetBytes(actual));
}
