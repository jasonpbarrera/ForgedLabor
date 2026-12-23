using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmallBusinessSite.Api.Payments;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services =>
    {
        services.AddHttpClient();
        services.AddPaymentServices();
    })
    .Build();

host.Run();
