using Microsoft.Extensions.Logging;

namespace SmallBusinessSite.Api.Payments
{
    /// <summary>
    /// Resolves the active payment provider via DI based on PAYMENT_PROVIDER env var:
    ///   - "stripe"           -> StripePaymentProvider (if configured)
    ///   - "commerce360"      -> Commerce360PaymentProvider (if configured)
    ///   - "godaddy_paylinks" -> GoDaddyPayLinksPaymentProvider (if configured)
    ///   - "auto" (default)   -> Stripe -> Commerce360 -> GoDaddy Pay Links
    /// </summary>
    public sealed class PaymentProviderFactory : IPaymentProviderFactory
    {
        private readonly IReadOnlyList<IPaymentProvider> _providers;
        private readonly ILogger<PaymentProviderFactory> _logger;
        private readonly string _preferredProvider;

        public PaymentProviderFactory(
            IEnumerable<IPaymentProvider> providers,
            ILogger<PaymentProviderFactory> logger)
        {
            _providers = providers.ToList();
            _logger = logger;
            _preferredProvider = (Environment.GetEnvironmentVariable("PAYMENT_PROVIDER") ?? PaymentProviderNames.Auto)
                .Trim()
                .ToLowerInvariant();
        }

        public IReadOnlyCollection<IPaymentProvider> GetAllProviders() => _providers;

        public IPaymentProvider? GetProviderByName(string? providerName)
        {
            if (string.IsNullOrWhiteSpace(providerName))
            {
                return null;
            }

            string normalized = providerName.Trim().ToLowerInvariant();
            return _providers.FirstOrDefault(p =>
                string.Equals(p.ProviderName, normalized, StringComparison.OrdinalIgnoreCase));
        }

        public IPaymentProvider? GetActiveProvider()
        {
            if (!string.Equals(_preferredProvider, PaymentProviderNames.Auto, StringComparison.OrdinalIgnoreCase))
            {
                var explicitProvider = GetProviderByName(_preferredProvider);
                if (explicitProvider != null && explicitProvider.IsConfigured)
                {
                    return explicitProvider;
                }

                _logger.LogWarning(
                    "Configured PAYMENT_PROVIDER='{Preferred}' is not registered or missing credentials; falling back to auto-selection.",
                    _preferredProvider);
            }

            string[] priorityOrder =
            {
                PaymentProviderNames.Stripe,
                PaymentProviderNames.Commerce360,
                PaymentProviderNames.GoDaddyPayLinks
            };

            foreach (string name in priorityOrder)
            {
                var candidate = GetProviderByName(name);
                if (candidate != null && candidate.IsConfigured)
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}
