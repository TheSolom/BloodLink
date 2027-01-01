using BloodLink.BuildingBlocks.Messaging;
using BloodLink.Requests.Api.Infrastructure.Messaging.Consumers;
using BloodLink.Requests.Api.Infrastructure.Persistence;
using BloodLink.Requests.Api.Sagas;
using MassTransit;

namespace BloodLink.Requests.Api.Infrastructure.Messaging;

public static class RequestsMessagingExtensions
{
    public static IServiceCollection AddRequestsMessaging(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddScoped<IEventPublisher, MassTransitEventPublisher>();
        services.AddScoped<DomainEventOutboxInterceptor>(sp => new DomainEventOutboxInterceptor(
            sp
        ));

        services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();

            x.AddConsumer<UnitReceivedConsumer, UnitReceivedConsumerDefinition>();
            x.AddConsumer<UnitStatusChangedConsumer, UnitStatusChangedConsumerDefinition>();

            // Fulfillment saga (Phase 6): EF Core saga repository over RequestsDbContext,
            // sharing the transactional outbox so saga state, aggregate changes and
            // outbound messages commit together.
            x.AddSagaStateMachine<BloodRequestStateMachine, BloodRequestSagaState>()
                .EntityFrameworkRepository(o =>
                {
                    o.ExistingDbContext<RequestsDbContext>();
                });

            x.AddEntityFrameworkOutbox<RequestsDbContext>(o =>
            {
                o.UseSqlServer();
                o.UseBusOutbox();
                o.QueryDelay = TimeSpan.FromSeconds(1);
                o.DuplicateDetectionWindow = TimeSpan.FromMinutes(30);
            });

            x.UsingRabbitMq(
                (context, cfg) =>
                {
                    IConfigurationSection rabbitMqSection = configuration.GetSection("RabbitMq");
                    string host = rabbitMqSection["Host"] ?? "localhost";
                    ushort port = ushort.TryParse(rabbitMqSection["Port"], out ushort p)
                        ? p
                        : (ushort)5672;
                    string virtualHost = rabbitMqSection["VirtualHost"] ?? "/";
                    string username = rabbitMqSection["UserName"] ?? "guest";
                    string password = rabbitMqSection["Password"] ?? "guest";

                    cfg.Host(host, port, virtualHost, h =>
                    {
                        h.Username(username);
                        h.Password(password);
                    });

                    // Durable saga timeouts via the RabbitMQ delayed-message exchange
                    // (masstransit/rabbitmq image); survives service and broker restarts.
                    cfg.UseDelayedMessageScheduler();

                    cfg.UseMessageRetry(r =>
                        r.Exponential(
                            3,
                            TimeSpan.FromMilliseconds(200),
                            TimeSpan.FromSeconds(2),
                            TimeSpan.FromMilliseconds(200)
                        )
                    );

                    cfg.ConfigureEndpoints(context);
                }
            );
        });

        return services;
    }
}
