using Microsoft.Extensions.DependencyInjection;

namespace SmallBusinessSite.Api.Payments
{
    public static class PaymentServiceCollectionExtensions
    {
        public static IServiceCollection AddPaymentServices(this IServiceCollection services)
        {
            // Typed HttpClient providers (Stripe today, Commerce360 ready for later tier upgrade)
            services.AddHttpClient<StripePaymentProvider>();
            services.AddTransient<IPaymentProvider>(sp => sp.GetRequiredService<StripePaymentProvider>());

            services.AddHttpClient<Commerce360PaymentProvider>();
            services.AddTransient<IPaymentProvider>(sp => sp.GetRequiredService<Commerce360PaymentProvider>());

            // Static GoDaddy Pay Links fallback while Stripe keys are being activated
            services.AddSingleton<GoDaddyPayLinksPaymentProvider>();
            services.AddSingleton<IPaymentProvider>(sp => sp.GetRequiredService<GoDaddyPayLinksPaymentProvider>());

            // Factory to select active provider via PAYMENT_PROVIDER ("auto", "stripe", "commerce360", "godaddy_paylinks")
            services.AddSingleton<IPaymentProviderFactory, PaymentProviderFactory>();

            return services;
        }
    }
}
