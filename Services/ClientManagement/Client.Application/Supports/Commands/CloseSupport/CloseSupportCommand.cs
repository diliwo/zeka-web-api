using ClientManagement.Application.Common.Authorization;
using ClientManagement.Application.Common.Exceptions;
using MediatR;

namespace ClientManagement.Application.Supports.Commands.CloseTrack;

[RequiresTenantPermission("Clients.EditAll", "Clients.EditAssigned")]
public class CloseSupportCommand : IRequest<int>
{
    public int? SupportId { get; set; }
    public string ReasonOfClosure { get; set; }
    public DateTime EndDate { get; set; }

    public class CloseSupportCommandHandler : IRequestHandler<CloseSupportCommand, int>
    {
        public Task<int> Handle(CloseSupportCommand request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SocialCaseTimelineMutationException();
        }
    }
}
