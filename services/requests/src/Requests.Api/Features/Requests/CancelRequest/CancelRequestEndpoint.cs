using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace BloodLink.Requests.Api.Features.Requests.CancelRequest;

public static class CancelRequestEndpoint
{
    public static IEndpointRouteBuilder MapCancelRequest(this IEndpointRouteBuilder endpoints)
    {
        endpoints
            .MapPost(
                "/api/v1/requests/{id:guid}/cancel",
                async Task<Accepted> (
                    [FromRoute] Guid id,
                    [FromBody] CancelRequestCommand command,
                    CancelRequestHandler handler,
                    CancellationToken cancellationToken
                ) =>
                {
                    await handler.HandleAsync(id, command, cancellationToken);
                    return TypedResults.Accepted($"/api/v1/requests/{id}");
                }
            )
            .WithName("CancelRequest")
            .WithSummary(
                "Requests cancellation of a blood request; the fulfillment saga compensates and cancels asynchronously (202 Accepted)"
            )
            .Produces(StatusCodes.Status202Accepted)
            .ProducesValidationProblem(StatusCodes.Status400BadRequest);

        return endpoints;
    }
}
