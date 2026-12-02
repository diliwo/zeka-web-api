using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ClientManagement.API.Controllers;

public sealed class SupportNoteOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo.DeclaringType != typeof(SupportsController)
            || context.MethodInfo.Name != nameof(SupportsController.Upsert))
            return;

        var properties = new Dictionary<string, OpenApiSchema>(StringComparer.Ordinal)
        {
            ["supportId"] = Identifier("Existing support ID."),
            ["clientId"] = Identifier("Exact stored client ID."),
            ["socialWorkerId"] = Identifier("Exact stored worker ID."),
            ["startDate"] = Timestamp("Exact stored start, without a timezone offset or conversion."),
            ["endDate"] = Timestamp("Exact stored end, without a timezone offset or conversion. Send null for an open end.", nullable: true),
            ["note"] = new() { Type = "string", Nullable = true, MaxLength = 255 }
        };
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
                        Properties = properties,
                        Required = properties.Keys.ToHashSet(StringComparer.Ordinal),
                        AdditionalPropertiesAllowed = false
                    }
                }
            }
        };
    }

    private static OpenApiSchema Identifier(string description) => new()
    {
        Type = "integer", Format = "int32", Minimum = 1, Description = description
    };

    private static OpenApiSchema Timestamp(string description, bool nullable = false) => new()
    {
        Type = "string",
        Pattern = @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?$",
        Nullable = nullable,
        Description = description
    };
}
