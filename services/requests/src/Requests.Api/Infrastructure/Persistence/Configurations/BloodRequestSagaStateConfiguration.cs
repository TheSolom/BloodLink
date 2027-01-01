using BloodLink.Requests.Api.Sagas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BloodLink.Requests.Api.Infrastructure.Persistence.Configurations;

/// <summary>
/// EF mapping for the fulfillment saga state (Phase 6). MassTransit 8.5's EF saga repository
/// (ExistingDbContext) discovers this entity through the DbContext model, so the saga table
/// lives in the requests schema alongside the transactional outbox tables.
/// </summary>
public class BloodRequestSagaStateConfiguration : IEntityTypeConfiguration<BloodRequestSagaState>
{
    public void Configure(EntityTypeBuilder<BloodRequestSagaState> builder)
    {
        builder.ToTable("BloodRequestSagas", "requests");

        builder.HasKey(s => s.CorrelationId);

        builder.Property(s => s.CurrentState).IsRequired().HasMaxLength(64);
        builder.Property(s => s.ExcludedUnitIdsJson).IsRequired();
        builder.Property(s => s.PendingUnitIdsJson).IsRequired();
        builder.Property(s => s.AssignedUnitIdsJson).IsRequired();
        builder.Property(s => s.FailureReason).HasMaxLength(512);
        builder.Property(s => s.PendingMatchFailureReason).HasMaxLength(512);
    }
}
