using Microsoft.Extensions.Logging;

namespace SmallBusinessSite.Api.Payments
{
    /// <summary>
    /// Placeholder adapter for future Commerce360 / Worldpay eCommerce API integration.
    /// Remains inactive (IsConfigured == false) until Ben's account tier enables API access
    /// and COMMERCE360_API_KEY + COMMERCE360_MERCHANT_ID are configured in Azure SWA settings.
    /// </summary>
    public sealed class Commerce360PaymentProvider : IPaymentProvider
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<Commerce360PaymentProvider> _logger;
        private readonly string? _apiKey;
        private readonly string? _merchantId;
        private readonly string? _baseUrl;

        public Commerce360PaymentProvider(HttpClient httpClient, ILogger<Commerce360PaymentProvider> logger)
        {
            _httpClient = httpClient;
            _logger = logger;
            _apiKey = Environment.GetEnvironmentVariable("COMMERCE360_API_KEY")?.Trim();
            _merchantId = Environment.GetEnvironmentVariable("COMMERCE360_MERCHANT_ID")?.Trim();
            _baseUrl = Environment.GetEnvironmentVariable("COMMERCE360_API_BASE_URL")?.Trim().TrimEnd('/');
        }

        public string ProviderName => PaymentProviderNames.Commerce360;

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_apiKey) &&
            !string.IsNullOrWhiteSpace(_merchantId) &&
            !string.IsNullOrWhiteSpace(_baseUrl);

        public bool SupportsAutomatedVerification => true;

        public Task<PaymentCheckoutResult> CreateDepositCheckoutAsync(
            DepositCheckoutRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!IsConfigured)
            {
                return Task.FromResult(PaymentCheckoutResult.Fail(
                    ProviderName,
                    "Commerce360 API integration is not configured for this account tier yet."));
            }

            _logger.LogInformation(
                "Commerce360 checkout requested for booking {BookingId} (merchant {MerchantId}).",
                request.BookingId, _merchantId);

            // TODO: Once Commerce360 / Worldpay eCommerce API credentials are issued for Ben's tier:
            // 1. POST to {_baseUrl}/hosted-checkout (or equivalent) with Authorization header using _apiKey
            // 2. Pass request.DepositCents, USD currency, bookingId reference, and success/cancel return URLs
            // 3. Return PaymentCheckoutResult.Ok(ProviderName, hostedCheckoutUrl, sessionId, supportsAutomatedVerification: true)
            _ = _httpClient;

            return Task.FromResult(PaymentCheckoutResult.Fail(
                ProviderName,
                "Commerce360 API adapter is scaffolded and awaiting API specification/credentials."));
        }

        public Task<PaymentVerificationResult> VerifyCheckoutAsync(
            PaymentVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!IsConfigured)
            {
                return Task.FromResult(PaymentVerificationResult.Error(
                    ProviderName,
                    "Commerce360 API integration is not configured."));
            }

            // TODO: GET transaction/session status from {_baseUrl} using _apiKey and request.SessionId,
            // verify captured/authorized status and booking reference match, and return Paid/Unpaid.
            return Task.FromResult(PaymentVerificationResult.Error(
                ProviderName,
                "Commerce360 API verification is scaffolded and awaiting API specification/credentials."));
        }
    }
}
