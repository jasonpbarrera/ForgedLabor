namespace SmallBusinessSite.Api.Payments
{
    /// <summary>
    /// Static GoDaddy Payments Pay Link fallback provider.
    /// Used automatically when neither Stripe nor Commerce360 API keys are configured,
    /// or when PAYMENT_PROVIDER=godaddy_paylinks is explicitly set.
    /// </summary>
    public sealed class GoDaddyPayLinksPaymentProvider : IPaymentProvider
    {
        private const string DefaultDeposit150Url = "https://fb245a92-2453-473e-b9ca-5f0665849ff6.paylinks.godaddy.com/ReservationStation";
        private const string DefaultDeposit250Url = "https://fb245a92-2453-473e-b9ca-5f0665849ff6.paylinks.godaddy.com/DibsAndDollars";

        private readonly string? _deposit150Url;
        private readonly string? _deposit250Url;

        public GoDaddyPayLinksPaymentProvider()
        {
            _deposit150Url = Normalize(Environment.GetEnvironmentVariable("DEPOSIT_LINK_150") ?? DefaultDeposit150Url);
            _deposit250Url = Normalize(Environment.GetEnvironmentVariable("DEPOSIT_LINK_250") ?? DefaultDeposit250Url);
        }

        public string ProviderName => PaymentProviderNames.GoDaddyPayLinks;

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_deposit150Url) &&
            !string.IsNullOrWhiteSpace(_deposit250Url);

        public bool SupportsAutomatedVerification => false;

        public Task<PaymentCheckoutResult> CreateDepositCheckoutAsync(
            DepositCheckoutRequest request,
            CancellationToken cancellationToken = default)
        {
            string? url = request.DepositCents >= 25000 ? _deposit250Url : _deposit150Url;
            if (string.IsNullOrWhiteSpace(url))
            {
                return Task.FromResult(PaymentCheckoutResult.Fail(
                    ProviderName,
                    "GoDaddy deposit payment link is not configured."));
            }

            return Task.FromResult(PaymentCheckoutResult.Ok(
                ProviderName,
                url,
                sessionId: null,
                supportsAutomatedVerification: false));
        }

        public Task<PaymentVerificationResult> VerifyCheckoutAsync(
            PaymentVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(PaymentVerificationResult.Error(
                ProviderName,
                "Static GoDaddy Pay Links require manual confirmation in /admin/schedule."));
        }

        private static string? Normalize(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
