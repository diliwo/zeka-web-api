using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ClientManagement.Application.Common.Exceptions;
using ClientManagement.Core.Interfaces;
using MediatR;

namespace ClientManagement.Application.Clients.Commands.UpdateNativeLanguage
{
    [ClientManagement.Application.Common.Authorization.RequiresTenantPermission("Clients.EditAll", "Clients.EditAssigned")]
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public class UpdateNativeLanguageCommand : IRequest<int>
    {
        [Range(1, int.MaxValue)]
        public int ClientId { get; set; }
        public string Language { get; set; }

        public class UpdateNativeLanguageCommandHandler : IRequestHandler<UpdateNativeLanguageCommand, int>
        {
            private readonly IRepositoryManager _repository;

            public UpdateNativeLanguageCommandHandler(IRepositoryManager repository)
            {
                _repository = repository;
            }

            public async Task<int> Handle(UpdateNativeLanguageCommand request, CancellationToken cancellationToken)
            {
                if (request.ClientId <= 0) throw new NotFoundException("Client");
                var entity = await _repository.Client.GetAsync(request.ClientId, trackChanges: true);

                if (entity == null)
                {
                    throw new NotFoundException(nameof(entity));
                }


                entity.UpdateNativeLanguage(request.Language);

                _repository.Client.Persist(entity);

                await _repository.SaveAsync();

                return entity.Id;
            }
        }
    }
}
