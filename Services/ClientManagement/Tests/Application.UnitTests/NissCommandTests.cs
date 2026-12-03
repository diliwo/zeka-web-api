using ClientManagement.Application.Clients.Commands.UpdateNativeLanguage;
using ClientManagement.Application.Common.Exceptions;

namespace Application.UnitTests;

public sealed class NissCommandTests
{
    [Fact]
    public void Retired_NISS_commands_cannot_create_or_patch_a_client()
    {
        var application = typeof(UpdateNativeLanguageCommand).Assembly;
        Assert.Null(application.GetType("ClientManagement.Application.Clients.Commands.AddClient.AddClientCommand"));
        Assert.Null(application.GetType("ClientManagement.Application.Clients.Commands.UpSertIbisNumber.UpSertIbisNumberCommand"));
    }

    [Fact]
    public async Task Update_lookup_rejects_noncanonical_input_before_repository_access()
    {
        var handler = new UpdateNativeLanguageCommand.UpdateNativeLanguageCommandHandler(null!);
        Assert.Null(typeof(UpdateNativeLanguageCommand).GetProperty("Niss"));
        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(
            new UpdateNativeLanguageCommand { ClientId = 0, Language = "Français" }, default));
    }

}
