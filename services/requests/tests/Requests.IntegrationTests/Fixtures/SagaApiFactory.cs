using Microsoft.AspNetCore.Hosting;

namespace BloodLink.Requests.IntegrationTests.Fixtures;

/// <summary>
/// RequestsApiFactory with additional configuration settings (e.g. short Saga timeouts so the
/// delayed-message scheduling can be exercised against real RabbitMQ within test time limits).
/// </summary>
public class SagaApiFactory(DatabaseFixture databaseFixture, Dictionary<string, string> settings)
    : RequestsApiFactory(databaseFixture)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        foreach ((string key, string value) in settings)
        {
            builder.UseSetting(key, value);
        }
    }
}
