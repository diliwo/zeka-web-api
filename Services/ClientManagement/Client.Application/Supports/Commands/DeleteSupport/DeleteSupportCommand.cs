using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Common.Exceptions;
using MediatR;

namespace ClientManagement.Application.Supports.Commands.DeleteSupport;

[RequiresTenantPermission("Clients.Delete")]
public class DeleteSupportCommand : IRequest
{
    public int Id { get; set; }

    public class DeleteSupportCommandHandler : IRequestHandler<DeleteSupportCommand>
    {
        public Task Handle(DeleteSupportCommand request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SocialCaseTimelineMutationException();
        }
    }
}
