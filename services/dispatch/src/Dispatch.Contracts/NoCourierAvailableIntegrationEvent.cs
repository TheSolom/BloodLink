namespace BloodLink.Dispatch.Contracts;

/// <summary>Published by Dispatch when no courier is available for a blood request.</summary>
public record NoCourierAvailableIntegrationEvent(Guid RequestId, string Reason);
