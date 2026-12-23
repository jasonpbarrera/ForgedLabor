namespace SmallBusinessSite.Api.Payments
{
    public static class PaymentProviderNames
    {
        public const string Auto = "auto";
        public const string Stripe = "stripe";
        public const string Commerce360 = "commerce360";
        public const string GoDaddyPayLinks = "godaddy_paylinks";
        public const string None = "none";
    }

    public sealed class DepositCheckoutRequest
    {
        public string BookingId { get; init; } = string.Empty;
        public string BusinessId { get; init; } = string.Empty;
        public string ServiceType { get; init; } = string.Empty;
        public int CrewSize { get; init; }
        public string Date { get; init; } = string.Empty;
        public string TimeSlot { get; init; } = string.Empty;
        public string CustomerName { get; init; } = string.Empty;
        public string CustomerEmail { get; init; } = string.Empty;
        public int DepositCents { get; init; }
        public string ReturnUrlBase { get; init; } = "https://forgedlabor.com/appointments";
    }

    public sealed class PaymentCheckoutResult
    {
        public bool Success { get; init; }
        public string ProviderName { get; init; } = PaymentProviderNames.None;
        public string? CheckoutUrl { get; init; }
        public string? SessionId { get; init; }
        public bool SupportsAutomatedVerification { get; init; }
        public string? ErrorMessage { get; init; }

        public static PaymentCheckoutResult Ok(
            string providerName,
            string checkoutUrl,
            string? sessionId,
            bool supportsAutomatedVerification) => new()
        {
            Success = true,
            ProviderName = providerName,
            CheckoutUrl = checkoutUrl,
            SessionId = sessionId,
            SupportsAutomatedVerification = supportsAutomatedVerification
        };

        public static PaymentCheckoutResult Fail(string providerName, string errorMessage) => new()
        {
            Success = false,
            ProviderName = providerName,
            ErrorMessage = errorMessage
        };
    }

    public sealed class PaymentVerificationRequest
    {
        public string BookingId { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
    }

    public sealed class PaymentVerificationResult
    {
        public bool Verified { get; init; }
        public string ProviderName { get; init; } = PaymentProviderNames.None;
        public string PaymentStatus { get; init; } = string.Empty;
        public string? BookingIdFromMetadata { get; init; }
        public string? ErrorMessage { get; init; }

        public static PaymentVerificationResult Paid(
            string providerName,
            string? bookingIdFromMetadata = null) => new()
        {
            Verified = true,
            ProviderName = providerName,
            PaymentStatus = "paid",
            BookingIdFromMetadata = bookingIdFromMetadata
        };

        public static PaymentVerificationResult Unpaid(string providerName, string paymentStatus) => new()
        {
            Verified = false,
            ProviderName = providerName,
            PaymentStatus = paymentStatus
        };

        public static PaymentVerificationResult Error(string providerName, string errorMessage) => new()
        {
            Verified = false,
            ProviderName = providerName,
            PaymentStatus = "error",
            ErrorMessage = errorMessage
        };
    }

    /// <summary>
    /// Abstraction over deposit payment gateways (Stripe today, Commerce360/Worldpay later,
    /// and static GoDaddy Pay Links as fallback).
    /// </summary>
    public interface IPaymentProvider
    {
        string ProviderName { get; }
        bool IsConfigured { get; }
        bool SupportsAutomatedVerification { get; }

        Task<PaymentCheckoutResult> CreateDepositCheckoutAsync(
            DepositCheckoutRequest request,
            CancellationToken cancellationToken = default);

        Task<PaymentVerificationResult> VerifyCheckoutAsync(
            PaymentVerificationRequest request,
            CancellationToken cancellationToken = default);
    }

    public interface IPaymentProviderFactory
    {
        IPaymentProvider? GetActiveProvider();
        IPaymentProvider? GetProviderByName(string? providerName);
        IReadOnlyCollection<IPaymentProvider> GetAllProviders();
    }
}
