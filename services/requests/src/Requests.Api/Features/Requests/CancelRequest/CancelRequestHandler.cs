using BloodLink.BuildingBlocks.Domain;
using BloodLink.BuildingBlocks.Messaging;
using BloodLink.Requests.Api.Infrastructure.Auth;
using BloodLink.Requests.Api.Infrastructure.Persistence;
using BloodLink.Requests.Contracts;
using BloodLink.Requests.Domain.BloodRequests;
using BloodLink.Requests.Domain.Errors;
using Microsoft.EntityFrameworkCore;

namespace BloodLink.Requests.Api.Features.Requests.CancelRequest;

/// <summary>
/// Validates the cancel request synchronously (existence, hospital ownership, cancellable status),
/// then publishes <see cref="CancelBloodRequestCommand"/> through the transactional outbox.
/// The fulfillment saga performs the actual cancellation and compensation (releasing reserved
/// units) based on its current state; the HTTP call returns 202 Accepted (Phase 6, ADR-0008).
/// </summary>
public class CancelRequestHandler(
    RequestsDbContext dbContext,
    IHospitalContext hospitalContext,
    IEventPublisher eventPublisher
)
{
    public async Task HandleAsync(
        Guid requestId,
        CancelRequestCommand command,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        Guid hospitalId = hospitalContext.GetHospitalId();

        BloodRequest? request = await dbContext
            .BloodRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken);

        if (request == null)
        {
            throw new DomainException(
                $"Blood request '{requestId}' was not found.",
                RequestsDomainErrors.BloodRequest.NotFound
            );
        }

        if (request.HospitalId != hospitalId)
        {
            throw new DomainException(
                "You do not have permission to cancel this request.",
                RequestsDomainErrors.BloodRequest.Forbidden
            );
        }

        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            throw new DomainException(
                "Cancellation reason is required.",
                RequestsDomainErrors.BloodRequest.ReasonRequired
            );
        }

        if (request.Status == BloodRequestStatus.InTransit)
        {
            throw new DomainException(
                "Cannot cancel request once blood units are in transit.",
                RequestsDomainErrors.BloodRequest.CannotCancelInTransit
            );
        }

        if (
            request.Status
            is BloodRequestStatus.Fulfilled
                or BloodRequestStatus.Failed
                or BloodRequestStatus.Cancelled
        )
        {
            throw new DomainException(
                $"Cannot cancel request in terminal status '{request.Status}'.",
                RequestsDomainErrors.BloodRequest.CannotCancelTerminal
            );
        }

        await eventPublisher.PublishAsync(
            new CancelBloodRequestCommand(requestId, command.Reason),
            cancellationToken
        );
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
