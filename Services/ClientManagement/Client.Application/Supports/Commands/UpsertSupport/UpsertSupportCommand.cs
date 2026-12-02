using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Common.Exceptions;
using ClientManagement.Core.Interfaces;
using FluentValidation.Results;
using MediatR;

namespace ClientManagement.Application.Supports.Commands.UpsertSupport;

[RequiresTenantPermission("Clients.EditAll", "Clients.EditAssigned")]
public class UpsertSupportCommand : IRequest<int>
{
    public int? SupportId { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public int SocialWorkerId { get; set; }
    public int ClientId { get; set; }
    public string? Note { get; set; }

    public class UpsertSupportCommandHandler(
        IRepositoryManager repository, IClientParentLock locks, TenantOperation operation)
        : IRequestHandler<UpsertSupportCommand, int>
    {
        public async Task<int> Handle(UpsertSupportCommand request, CancellationToken cancellationToken)
        {
            if (request.SupportId is not { } supportId)
                throw new SocialCaseTimelineMutationException();

            if (supportId <= 0 || request.ClientId <= 0 || request.SocialWorkerId <= 0
                || !IsStoredTimestamp(request.StartDate)
                || (request.EndDate is { } end && !IsStoredTimestamp(end))
                || (request.Note is { } note && (note.Length > 255 || note.Contains('\0'))))
                throw new ValidationException([new ValidationFailure("Support", "The support note request is invalid.")]);

            var clientId = await locks.ResolveCaseClientAsync(supportId, cancellationToken)
                ?? throw MissingSupport();
            try
            {
                await locks.LockAsync(clientId, cancellationToken);
            }
            catch (TenantAccessException error) when (error.Failure == AccessFailure.Denied)
            {
                throw MissingSupport();
            }

            Guid? assignedMembershipId = operation.AssignedOnly ? operation.MembershipId : null;
            var support = await repository.Support.GetForNoteUpdateAsync(
                operation.OrganisationId, clientId, supportId, assignedMembershipId, cancellationToken)
                ?? throw MissingSupport();
            try
            {
                await locks.LockWorkerAsync(support.SocialWorkerId, cancellationToken);
            }
            catch (TenantAccessException error) when (error.Failure == AccessFailure.Denied)
            {
                throw MissingSupport();
            }

            // A staff projection can change while the worker lock is pending. Recheck
            // assigned write eligibility before comparing any values supplied by the caller.
            if (assignedMembershipId.HasValue)
                support = await repository.Support.GetForNoteUpdateAsync(
                    operation.OrganisationId, clientId, supportId, assignedMembershipId, cancellationToken)
                    ?? throw MissingSupport();

            if (support.ClientId != request.ClientId || support.SocialWorkerId != request.SocialWorkerId
                || support.StartDate != request.StartDate || support.EndDate != request.EndDate)
                throw new SocialCaseTimelineMutationException();

            // These timestamps are only equality checks on stored values. A note edit
            // does not reinterpret the stored interval or mark its columns modified.
            support.Note = request.Note;
            await repository.SaveAsync();
            return support.Id;
        }

        private static bool IsStoredTimestamp(DateTime value) =>
            value.Kind == DateTimeKind.Unspecified
            && value != DateTime.MinValue && value != DateTime.MaxValue
            && value.Ticks % 10 == 0;

        private static NotFoundException MissingSupport() => new("The specified support was not found.");
    }
}
