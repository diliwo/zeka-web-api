using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ClientManagement.API.Controllers;

public sealed class BeneficiaryCreationOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo.DeclaringType != typeof(ClientsController))
            return;

        var create = context.MethodInfo.Name == nameof(ClientsController.CreateBeneficiary);
        if (!create && context.MethodInfo.Name != nameof(ClientsController.GetCreationReceipt))
            return;

        operation.Parameters ??= new List<OpenApiParameter>();
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = BeneficiaryCreationRequest.KeyHeader,
            In = ParameterLocation.Header,
            Required = true,
            Schema = new OpenApiSchema { Type = "string", Format = "uuid" }
        });
        if (!create) return;

        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new()
                {
                    Schema = new OpenApiSchema
                    {
                        Type = "object",
                        AdditionalPropertiesAllowed = false,
                        Required = new HashSet<string>(StringComparer.Ordinal)
                        {
                            "contractVersion", "firstName", "lastName"
                        },
                        Properties = new Dictionary<string, OpenApiSchema>(StringComparer.Ordinal)
                        {
                            ["contractVersion"] = new() { Type = "integer", Minimum = 1, Maximum = 1 },
                            ["firstName"] = Text(100, nullable: false),
                            ["lastName"] = Text(100, nullable: false),
                            ["dateOfBirth"] = new() { Type = "string", Format = "date", Nullable = true },
                            ["gender"] = Text(80),
                            ["pronouns"] = Text(80),
                            ["street"] = Text(160),
                            ["number"] = Text(32),
                            ["box"] = Text(BeneficiaryCreationRequest.MaximumAddressBoxLength),
                            ["city"] = Text(100),
                            ["zip"] = Text(20),
                            ["country"] = Text(100),
                            ["emails"] = Contacts(254, "email"),
                            ["phoneNumbers"] = Contacts(40)
                        }
                    }
                }
            }
        };
    }

    private static OpenApiSchema Text(int maximum, bool nullable = true) => new()
    {
        Type = "string", MinLength = 1, MaxLength = maximum, Nullable = nullable
    };

    private static OpenApiSchema Contacts(int maximumLength, string? format = null) => new()
    {
        Type = "array",
        MaxItems = BeneficiaryCreationRequest.MaximumContacts,
        Nullable = true,
        Items = new OpenApiSchema { Type = "string", Format = format, MinLength = 1, MaxLength = maximumLength }
    };
}
