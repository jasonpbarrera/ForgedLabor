using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SmallBusinessSite.Api.Payments
{
    public sealed class StripePaymentProvider : IPaymentProvider
    {
        private const string StripeApiBaseUrl = "https://api.stripe.com/v1";

        private readonly HttpClient _httpClient;
        private readonly ILogger<StripePaymentProvider> _logger;
        private readonly string? _secretKey;

        public StripePaymentProvider(HttpClient httpClient, ILogger<StripePaymentProvider> logger)
        {
            _httpClient = httpClient;
            _logger = logger;
            _secretKey = Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY")?.Trim();
        }

        public string ProviderName => PaymentProviderNames.Stripe;
        public bool IsConfigured => !string.IsNullOrWhiteSpace(_secretKey);
        public bool SupportsAutomatedVerification => true;

        public async Task<PaymentCheckoutResult> CreateDepositCheckoutAsync(
            DepositCheckoutRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!IsConfigured)
            {
                return PaymentCheckoutResult.Fail(ProviderName, "Stripe secret key is not configured.");
            }

            string returnBase = string.IsNullOrWhiteSpace(request.ReturnUrlBase)
                ? "https://forgedlabor.com/appointments"
                : request.ReturnUrlBase.TrimEnd('/');

            string separator = returnBase.Contains('?') ? "&" : "?";
            string successUrl = $"{returnBase}{separator}payment=success&provider=stripe&bookingId={Uri.EscapeDataString(request.BookingId)}&session_id={{CHECKOUT_SESSION_ID}}";
            string cancelUrl = $"{returnBase}{separator}payment=cancelled&provider=stripe&bookingId={Uri.EscapeDataString(request.BookingId)}";

            var formFields = new Dictionary<string, string>
            {
                ["mode"] = "payment",
                ["success_url"] = successUrl,
                ["cancel_url"] = cancelUrl,
                ["client_reference_id"] = request.BookingId,
                ["customer_email"] = request.CustomerEmail,
                ["line_items[0][price_data][currency]"] = "usd",
                ["line_items[0][price_data][unit_amount]"] = request.DepositCents.ToString(CultureInfo.InvariantCulture),
                ["line_items[0][price_data][product_data][name]"] = $"Forged Labor Move Deposit ({request.CrewSize} Movers)",
                ["line_items[0][price_data][product_data][description]"] = $"{request.ServiceType} on {request.Date} ({request.TimeSlot}) — 100% applied toward final move invoice.",
                ["line_items[0][quantity]"] = "1",
                ["metadata[bookingId]"] = request.BookingId,
                ["metadata[businessId]"] = request.BusinessId,
                ["metadata[date]"] = request.Date,
                ["metadata[timeSlot]"] = request.TimeSlot,
                ["metadata[crewSize]"] = request.CrewSize.ToString(CultureInfo.InvariantCulture),
                ["metadata[serviceType]"] = request.ServiceType
            };

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{StripeApiBaseUrl}/checkout/sessions");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secretKey);
            httpReq.Content = new FormUrlEncodedContent(formFields);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(httpReq, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Network error calling Stripe checkout sessions endpoint.");
                return PaymentCheckoutResult.Fail(ProviderName, "Unable to reach Stripe checkout service.");
            }

            if (!response.IsSuccessStatusCode)
            {
                string err = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogError("Stripe checkout session creation failed ({Status}): {Error}", response.StatusCode, err);
                return PaymentCheckoutResult.Fail(ProviderName, $"Stripe returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            string? url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
            string? id = doc.RootElement.TryGetProperty("id", out var sid) ? sid.GetString() : null;

            if (string.IsNullOrWhiteSpace(url))
            {
                return PaymentCheckoutResult.Fail(ProviderName, "Stripe response did not include a checkout URL.");
            }

            return PaymentCheckoutResult.Ok(ProviderName, url, id, supportsAutomatedVerification: true);
        }

        public async Task<PaymentVerificationResult> VerifyCheckoutAsync(
            PaymentVerificationRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!IsConfigured)
            {
                return PaymentVerificationResult.Error(ProviderName, "Stripe secret key is not configured.");
            }

            if (string.IsNullOrWhiteSpace(request.SessionId))
            {
                return PaymentVerificationResult.Error(ProviderName, "Stripe session ID is required.");
            }

            using var httpReq = new HttpRequestMessage(
                HttpMethod.Get,
                $"{StripeApiBaseUrl}/checkout/sessions/{Uri.EscapeDataString(request.SessionId)}");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secretKey);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(httpReq, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Network error verifying Stripe checkout session {SessionId}.", request.SessionId);
                return PaymentVerificationResult.Error(ProviderName, "Unable to reach Stripe verification service.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return PaymentVerificationResult.Error(ProviderName, $"Stripe verification returned HTTP {(int)response.StatusCode}.");
            }

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            string paymentStatus = json.RootElement.TryGetProperty("payment_status", out var ps)
                ? ps.GetString() ?? ""
                : "";

            string? metadataBookingId = null;
            if (json.RootElement.TryGetProperty("metadata", out var metadata) &&
                metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty("bookingId", out var bIdProp))
            {
                metadataBookingId = bIdProp.GetString();
            }

            if (!string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
            {
                return PaymentVerificationResult.Unpaid(ProviderName, paymentStatus);
            }

            if (!string.IsNullOrWhiteSpace(metadataBookingId) &&
                !string.Equals(metadataBookingId, request.BookingId, StringComparison.Ordinal))
            {
                _logger.LogWarning("Stripe session {SessionId} bookingId mismatch (expected {Expected}, got {Actual}).",
                    request.SessionId, request.BookingId, metadataBookingId);
                return PaymentVerificationResult.Error(ProviderName, "Payment session does not match this booking.");
            }

            return PaymentVerificationResult.Paid(ProviderName, metadataBookingId);
        }

        /// <summary>
        /// Verifies the Stripe-Signature header (HMAC-SHA256 of "{timestamp}.{rawPayload}")
        /// with a 5-minute replay tolerance.
        /// </summary>
        public static bool VerifyWebhookSignature(string rawPayload, string? signatureHeader, string webhookSecret, int toleranceSeconds = 300)
        {
            if (string.IsNullOrWhiteSpace(signatureHeader) || string.IsNullOrWhiteSpace(webhookSecret))
            {
                return false;
            }

            string? timestamp = null;
            var signatures = new List<string>();

            foreach (var part in signatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;

                string key = kv[0].Trim();
                string value = kv[1].Trim();
                if (string.Equals(key, "t", StringComparison.Ordinal))
                {
                    timestamp = value;
                }
                else if (string.Equals(key, "v1", StringComparison.Ordinal))
                {
                    signatures.Add(value);
                }
            }

            if (timestamp == null || signatures.Count == 0)
            {
                return false;
            }

            if (!long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixTimestamp))
            {
                return false;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (Math.Abs(now - unixTimestamp) > toleranceSeconds)
            {
                return false;
            }

            string signedPayload = $"{timestamp}.{rawPayload}";
            byte[] secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
            byte[] payloadBytes = Encoding.UTF8.GetBytes(signedPayload);

            using var hmac = new HMACSHA256(secretBytes);
            string expectedHex = Convert.ToHexString(hmac.ComputeHash(payloadBytes)).ToLowerInvariant();
            byte[] expectedBytes = Encoding.ASCII.GetBytes(expectedHex);

            foreach (var sig in signatures)
            {
                byte[] candidateBytes = Encoding.ASCII.GetBytes(sig.ToLowerInvariant());
                if (expectedBytes.Length == candidateBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
