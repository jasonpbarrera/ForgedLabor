using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using SmallBusinessSite.Api.Payments;

namespace SmallBusinessSite.Api
{
    public class ScheduleFunction
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly HttpClient _httpClient;
        private readonly IPaymentProviderFactory _paymentProviderFactory;
        private readonly ILogger<ScheduleFunction> _logger;

        public ScheduleFunction(
            IHttpClientFactory httpClientFactory,
            IPaymentProviderFactory paymentProviderFactory,
            ILogger<ScheduleFunction> logger)
        {
            _httpClient = httpClientFactory.CreateClient();
            _paymentProviderFactory = paymentProviderFactory;
            _logger = logger;
        }

        // 1. Public Availability Endpoint (No PII returned)
        [Function("GetPublicSchedule")]
        public async Task<HttpResponseData> GetPublicSchedule(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "schedule")] HttpRequestData req)
        {
            string businessId = GetQueryParam(req.Url, "businessId") ?? "forged-labor";
            var activeProvider = _paymentProviderFactory.GetActiveProvider();
            var stripeProvider = _paymentProviderFactory.GetProviderByName(PaymentProviderNames.Stripe);
            var goDaddyProvider = _paymentProviderFactory.GetProviderByName(PaymentProviderNames.GoDaddyPayLinks);

            string activeProviderName = activeProvider?.ProviderName ?? PaymentProviderNames.None;
            bool stripeConfigured = stripeProvider?.IsConfigured == true;
            bool paymentLinksConfigured = goDaddyProvider?.IsConfigured == true;
            bool supportsAutomatedVerification = activeProvider?.SupportsAutomatedVerification == true;

            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                var fallbackResp = req.CreateResponse(HttpStatusCode.OK);
                await fallbackResp.WriteAsJsonAsync(new
                {
                    configured = false,
                    activePaymentProvider = activeProviderName,
                    paymentConfigured = activeProvider != null,
                    supportsAutomatedVerification,
                    stripeConfigured,
                    paymentLinksConfigured,
                    bookedSlots = Array.Empty<PublicSlotDto>()
                });
                return fallbackResp;
            }

            var docs = await QueryScheduleDocumentsAsync(endpoint, key, databaseId, businessId);
            var activeSlots = docs
                .Where(d => !string.Equals(d.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                .Select(d => new PublicSlotDto
                {
                    Date = d.Date,
                    TimeSlot = d.TimeSlot,
                    Status = d.Status,
                    CrewSize = d.CrewSize
                })
                .ToList();

            var resp = req.CreateResponse(HttpStatusCode.OK);
            await resp.WriteAsJsonAsync(new
            {
                configured = true,
                activePaymentProvider = activeProviderName,
                paymentConfigured = activeProvider != null,
                supportsAutomatedVerification,
                stripeConfigured,
                paymentLinksConfigured,
                bookedSlots = activeSlots
            });
            return resp;
        }

        // 2. Public Booking Submission + Optional Stripe Checkout Deposit
        [Function("CreateBooking")]
        public async Task<HttpResponseData> CreateBooking(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "bookings")] HttpRequestData req)
        {
            BookingRequestDto? input;
            try
            {
                input = await JsonSerializer.DeserializeAsync<BookingRequestDto>(req.Body, JsonOptions);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Invalid JSON payload on /api/bookings");
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (input == null)
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            // Honeypot check
            if (!string.IsNullOrWhiteSpace(input.Honeypot))
            {
                return req.CreateResponse(HttpStatusCode.OK);
            }

            // Validate required fields
            if (string.IsNullOrWhiteSpace(input.Name) ||
                string.IsNullOrWhiteSpace(input.Phone) ||
                string.IsNullOrWhiteSpace(input.Email) ||
                string.IsNullOrWhiteSpace(input.Date) ||
                string.IsNullOrWhiteSpace(input.TimeSlot) ||
                string.IsNullOrWhiteSpace(input.ServiceType))
            {
                var bad = req.CreateResponse(HttpStatusCode.BadRequest);
                await bad.WriteStringAsync("Name, Phone, Email, Service Type, Date, and Time Slot are required.");
                return bad;
            }

            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                _logger.LogError("Missing Azure Cosmos DB configuration.");
                return req.CreateResponse(HttpStatusCode.InternalServerError);
            }

            string businessId = string.IsNullOrWhiteSpace(input.BusinessId) ? "forged-labor" : input.BusinessId.Trim();
            int crewSize = Math.Clamp(input.CrewSize, 0, 5);
            bool isConsultation = input.ServiceType.Contains("Consultation", StringComparison.OrdinalIgnoreCase);

            // Check for double-booking conflict
            var existingDocs = await QueryScheduleDocumentsAsync(endpoint, key, databaseId, businessId);
            bool conflict = existingDocs.Any(d =>
                !string.Equals(d.Status, "cancelled", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.Date, input.Date.Trim(), StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(d.TimeSlot, "Full Day", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(input.TimeSlot.Trim(), "Full Day", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(d.TimeSlot, input.TimeSlot.Trim(), StringComparison.OrdinalIgnoreCase)));

            if (conflict)
            {
                var conflictResp = req.CreateResponse(HttpStatusCode.Conflict);
                await conflictResp.WriteAsJsonAsync(new
                {
                    error = "That date and time window was just reserved. Please select another open slot."
                });
                return conflictResp;
            }

            // Server-side deposit calculation (in cents)
            int depositCents = isConsultation ? 0 : (crewSize >= 4 ? 25000 : 15000);
            decimal depositDollars = depositCents / 100m;

            var bookingDoc = new CosmosScheduleDocument
            {
                Id = Guid.NewGuid().ToString(),
                BusinessId = businessId,
                DocType = "booking",
                CreatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Date = input.Date.Trim(),
                TimeSlot = input.TimeSlot.Trim(),
                ServiceType = input.ServiceType.Trim(),
                CrewSize = isConsultation ? 0 : Math.Max(2, crewSize),
                Name = input.Name.Trim(),
                Phone = input.Phone.Trim(),
                Email = input.Email.Trim(),
                OriginAddress = input.OriginAddress?.Trim() ?? "",
                DestinationAddress = input.DestinationAddress?.Trim() ?? "",
                RequestedMovers = input.RequestedMovers?.Trim() ?? "Any Available Crew",
                Notes = input.Notes?.Trim() ?? "",
                Source = "Website",
                DepositCents = depositCents,
                DepositPaid = false,
                Status = depositCents == 0 ? "confirmed" : "pending_deposit"
            };

            var (saved, statusCode, errorBody) = await CreateCosmosDocumentAsync(
                endpoint, key, databaseId, "leads", businessId, bookingDoc);

            if (!saved)
            {
                _logger.LogError("Cosmos DB booking insert failed ({StatusCode}): {Error}", statusCode, errorBody);
                return req.CreateResponse(HttpStatusCode.BadGateway);
            }

            // If deposit required, delegate checkout creation to the active DI payment provider
            // (Stripe today -> Commerce360 when upgraded -> GoDaddy Pay Links fallback)
            var activeProvider = _paymentProviderFactory.GetActiveProvider();
            var stripeProvider = _paymentProviderFactory.GetProviderByName(PaymentProviderNames.Stripe);
            var goDaddyProvider = _paymentProviderFactory.GetProviderByName(PaymentProviderNames.GoDaddyPayLinks);

            if (depositCents > 0 && activeProvider != null)
            {
                string returnBase = string.IsNullOrWhiteSpace(input.ReturnUrlBase)
                    ? "https://forgedlabor.com/appointments"
                    : input.ReturnUrlBase.TrimEnd('/');

                var checkoutResult = await activeProvider.CreateDepositCheckoutAsync(new DepositCheckoutRequest
                {
                    BookingId = bookingDoc.Id,
                    BusinessId = bookingDoc.BusinessId,
                    ServiceType = bookingDoc.ServiceType,
                    CrewSize = bookingDoc.CrewSize,
                    Date = bookingDoc.Date,
                    TimeSlot = bookingDoc.TimeSlot,
                    CustomerName = bookingDoc.Name,
                    CustomerEmail = bookingDoc.Email,
                    DepositCents = bookingDoc.DepositCents,
                    ReturnUrlBase = returnBase
                });

                if (checkoutResult.Success && !string.IsNullOrWhiteSpace(checkoutResult.CheckoutUrl))
                {
                    bookingDoc.PaymentProvider = checkoutResult.ProviderName;
                    bookingDoc.PaymentSessionId = checkoutResult.SessionId;
                    if (string.Equals(checkoutResult.ProviderName, PaymentProviderNames.Stripe, StringComparison.OrdinalIgnoreCase))
                    {
                        bookingDoc.StripeSessionId = checkoutResult.SessionId;
                    }

                    await ReplaceCosmosDocumentAsync(endpoint, key, databaseId, "leads", businessId, bookingDoc.Id, bookingDoc);

                    // Send instant Brevo notification with resolved payment provider details
                    await TrySendBookingNotificationAsync(bookingDoc, endpoint, key, databaseId);

                    var checkoutResp = req.CreateResponse(HttpStatusCode.Created);
                    await checkoutResp.WriteAsJsonAsync(new
                    {
                        status = "checkout_required",
                        bookingId = bookingDoc.Id,
                        checkoutUrl = checkoutResult.CheckoutUrl,
                        paymentProvider = checkoutResult.ProviderName,
                        supportsAutomatedVerification = checkoutResult.SupportsAutomatedVerification,
                        depositAmount = depositDollars,
                        stripeConfigured = stripeProvider?.IsConfigured == true,
                        paymentLinksConfigured = goDaddyProvider?.IsConfigured == true
                    });
                    return checkoutResp;
                }

                _logger.LogWarning(
                    "Active payment provider '{Provider}' failed to create checkout for booking {BookingId}: {Error}",
                    activeProvider.ProviderName, bookingDoc.Id, checkoutResult.ErrorMessage);
            }

            // Send instant Brevo notification (env vars or Cosmos clients container fallback)
            await TrySendBookingNotificationAsync(bookingDoc, endpoint, key, databaseId);

            var okResp = req.CreateResponse(HttpStatusCode.Created);
            await okResp.WriteAsJsonAsync(new
            {
                status = bookingDoc.Status,
                bookingId = bookingDoc.Id,
                paymentProvider = bookingDoc.PaymentProvider,
                supportsAutomatedVerification = false,
                depositAmount = depositDollars,
                stripeConfigured = stripeProvider?.IsConfigured == true,
                paymentLinksConfigured = goDaddyProvider?.IsConfigured == true
            });
            return okResp;
        }

        // 3. Verify Checkout Session on Return (provider-agnostic via IPaymentProviderFactory)
        [Function("VerifyBookingPayment")]
        public async Task<HttpResponseData> VerifyBookingPayment(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "bookings/verify")] HttpRequestData req)
        {
            VerifyPaymentDto? input;
            try
            {
                input = await JsonSerializer.DeserializeAsync<VerifyPaymentDto>(req.Body, JsonOptions);
            }
            catch
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (input == null || string.IsNullOrWhiteSpace(input.BookingId) || string.IsNullOrWhiteSpace(input.SessionId))
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                return req.CreateResponse(HttpStatusCode.InternalServerError);
            }

            string businessId = string.IsNullOrWhiteSpace(input.BusinessId) ? "forged-labor" : input.BusinessId.Trim();
            var doc = await GetCosmosDocumentAsync<CosmosScheduleDocument>(
                endpoint, key, databaseId, "leads", businessId, input.BookingId);

            if (doc == null)
            {
                return req.CreateResponse(HttpStatusCode.NotFound);
            }

            string providerName = !string.IsNullOrWhiteSpace(input.Provider)
                ? input.Provider.Trim()
                : (!string.IsNullOrWhiteSpace(doc.PaymentProvider) ? doc.PaymentProvider : PaymentProviderNames.Stripe);

            var provider = _paymentProviderFactory.GetProviderByName(providerName);
            if (provider == null || !provider.IsConfigured || !provider.SupportsAutomatedVerification)
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            var verification = await provider.VerifyCheckoutAsync(new PaymentVerificationRequest
            {
                BookingId = input.BookingId,
                SessionId = input.SessionId
            });

            if (string.Equals(verification.PaymentStatus, "error", StringComparison.OrdinalIgnoreCase))
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (!verification.Verified)
            {
                var unpaidResp = req.CreateResponse(HttpStatusCode.OK);
                await unpaidResp.WriteAsJsonAsync(new
                {
                    verified = false,
                    provider = provider.ProviderName,
                    paymentStatus = verification.PaymentStatus
                });
                return unpaidResp;
            }

            doc.DepositPaid = true;
            doc.Status = "confirmed";
            doc.PaymentProvider = provider.ProviderName;
            doc.PaymentSessionId = input.SessionId;
            if (string.Equals(provider.ProviderName, PaymentProviderNames.Stripe, StringComparison.OrdinalIgnoreCase))
            {
                doc.StripeSessionId = input.SessionId;
            }

            await ReplaceCosmosDocumentAsync(endpoint, key, databaseId, "leads", businessId, doc.Id, doc);

            var okResp = req.CreateResponse(HttpStatusCode.OK);
            await okResp.WriteAsJsonAsync(new
            {
                verified = true,
                provider = provider.ProviderName,
                status = doc.Status,
                date = doc.Date,
                timeSlot = doc.TimeSlot,
                crewSize = doc.CrewSize,
                serviceType = doc.ServiceType
            });
            return okResp;
        }

        // 3b. Stripe Webhook Handler (confirms deposits even if the customer closes their tab before redirect)
        [Function("StripeWebhook")]
        public async Task<HttpResponseData> StripeWebhook(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "payments/stripe/webhook")] HttpRequestData req)
        {
            string? webhookSecret = Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET")?.Trim();
            if (string.IsNullOrWhiteSpace(webhookSecret))
            {
                _logger.LogWarning("Stripe webhook received but STRIPE_WEBHOOK_SECRET is not configured.");
                return req.CreateResponse(HttpStatusCode.ServiceUnavailable);
            }

            string rawPayload;
            using (var reader = new StreamReader(req.Body, Encoding.UTF8))
            {
                rawPayload = await reader.ReadToEndAsync();
            }

            string? signatureHeader = req.Headers.TryGetValues("Stripe-Signature", out var sigValues)
                ? sigValues.FirstOrDefault()
                : null;

            if (!StripePaymentProvider.VerifyWebhookSignature(rawPayload, signatureHeader, webhookSecret))
            {
                _logger.LogWarning("Invalid Stripe webhook signature.");
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            using var json = JsonDocument.Parse(rawPayload);
            string eventType = json.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";

            if (string.Equals(eventType, "checkout.session.completed", StringComparison.Ordinal))
            {
                if (json.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("object", out var sessionObj))
                {
                    string paymentStatus = sessionObj.TryGetProperty("payment_status", out var ps)
                        ? ps.GetString() ?? ""
                        : "";
                    string? sessionId = sessionObj.TryGetProperty("id", out var sid)
                        ? sid.GetString()
                        : null;

                    string? bookingId = null;
                    string businessId = "forged-labor";
                    if (sessionObj.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
                    {
                        if (metadata.TryGetProperty("bookingId", out var bId))
                            bookingId = bId.GetString();
                        if (metadata.TryGetProperty("businessId", out var bizId) && !string.IsNullOrWhiteSpace(bizId.GetString()))
                            businessId = bizId.GetString()!;
                    }

                    if (string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(bookingId) &&
                        TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
                    {
                        var doc = await GetCosmosDocumentAsync<CosmosScheduleDocument>(
                            endpoint, key, databaseId, "leads", businessId, bookingId);
                        if (doc != null && !doc.DepositPaid)
                        {
                            doc.DepositPaid = true;
                            if (!string.Equals(doc.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                            {
                                doc.Status = "confirmed";
                            }
                            doc.PaymentProvider = PaymentProviderNames.Stripe;
                            doc.PaymentSessionId = sessionId;
                            doc.StripeSessionId = sessionId;
                            await ReplaceCosmosDocumentAsync(endpoint, key, databaseId, "leads", businessId, doc.Id, doc);
                            _logger.LogInformation("Confirmed deposit via Stripe webhook for booking {BookingId}.", bookingId);
                        }
                    }
                }
            }

            return req.CreateResponse(HttpStatusCode.OK);
        }

        // 4. Admin: List All Bookings & Manual Blocks
        [Function("AdminGetSchedule")]
        public async Task<HttpResponseData> AdminGetSchedule(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "dispatch/schedule")] HttpRequestData req)
        {
            if (!IsAdminAuthorized(req))
            {
                return req.CreateResponse(HttpStatusCode.Unauthorized);
            }

            string businessId = GetQueryParam(req.Url, "businessId") ?? "forged-labor";
            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                return req.CreateResponse(HttpStatusCode.InternalServerError);
            }

            var docs = await QueryScheduleDocumentsAsync(endpoint, key, databaseId, businessId);
            var ordered = docs
                .OrderBy(d => d.Date)
                .ThenBy(d => d.TimeSlot)
                .ToList();

            var resp = req.CreateResponse(HttpStatusCode.OK);
            await resp.WriteAsJsonAsync(ordered);
            return resp;
        }

        // 5. Admin: Block Date/Time Slot for Independent Bookings (Phone, MovingHelper, Personal)
        [Function("AdminBlockSlot")]
        public async Task<HttpResponseData> AdminBlockSlot(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "dispatch/schedule/block")] HttpRequestData req)
        {
            if (!IsAdminAuthorized(req))
            {
                return req.CreateResponse(HttpStatusCode.Unauthorized);
            }

            AdminBlockDto? input;
            try
            {
                input = await JsonSerializer.DeserializeAsync<AdminBlockDto>(req.Body, JsonOptions);
            }
            catch
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (input == null || string.IsNullOrWhiteSpace(input.Date) || string.IsNullOrWhiteSpace(input.TimeSlot))
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                return req.CreateResponse(HttpStatusCode.InternalServerError);
            }

            string businessId = string.IsNullOrWhiteSpace(input.BusinessId) ? "forged-labor" : input.BusinessId.Trim();
            var blockDoc = new CosmosScheduleDocument
            {
                Id = Guid.NewGuid().ToString(),
                BusinessId = businessId,
                DocType = "block",
                CreatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Date = input.Date.Trim(),
                TimeSlot = input.TimeSlot.Trim(),
                ServiceType = string.IsNullOrWhiteSpace(input.Source) ? "Independent Booking" : input.Source.Trim(),
                CrewSize = Math.Clamp(input.CrewSize, 2, 5),
                Name = string.IsNullOrWhiteSpace(input.CustomerName) ? "Blocked by Dispatch" : input.CustomerName.Trim(),
                Notes = input.Notes?.Trim() ?? "",
                Source = string.IsNullOrWhiteSpace(input.Source) ? "Phone / MovingHelper" : input.Source.Trim(),
                Status = "blocked"
            };

            var (saved, statusCode, errorBody) = await CreateCosmosDocumentAsync(
                endpoint, key, databaseId, "leads", businessId, blockDoc);

            if (!saved)
            {
                _logger.LogError("Failed to create schedule block ({Status}): {Error}", statusCode, errorBody);
                return req.CreateResponse(HttpStatusCode.BadGateway);
            }

            var resp = req.CreateResponse(HttpStatusCode.Created);
            await resp.WriteAsJsonAsync(blockDoc);
            return resp;
        }

        // 6. Admin: Cancel / Release a Booking or Block
        [Function("AdminCancelSlot")]
        public async Task<HttpResponseData> AdminCancelSlot(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "dispatch/schedule/cancel")] HttpRequestData req)
        {
            if (!IsAdminAuthorized(req))
            {
                return req.CreateResponse(HttpStatusCode.Unauthorized);
            }

            AdminCancelDto? input;
            try
            {
                input = await JsonSerializer.DeserializeAsync<AdminCancelDto>(req.Body, JsonOptions);
            }
            catch
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (input == null || string.IsNullOrWhiteSpace(input.Id))
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                return req.CreateResponse(HttpStatusCode.InternalServerError);
            }

            string businessId = string.IsNullOrWhiteSpace(input.BusinessId) ? "forged-labor" : input.BusinessId.Trim();
            var doc = await GetCosmosDocumentAsync<CosmosScheduleDocument>(
                endpoint, key, databaseId, "leads", businessId, input.Id);

            if (doc == null)
            {
                return req.CreateResponse(HttpStatusCode.NotFound);
            }

            doc.Status = "cancelled";
            await ReplaceCosmosDocumentAsync(endpoint, key, databaseId, "leads", businessId, doc.Id, doc);

            var resp = req.CreateResponse(HttpStatusCode.OK);
            await resp.WriteAsJsonAsync(new { cancelled = true, id = doc.Id });
            return resp;
        }

        // 7. Admin: Confirm Deposit Paid (e.g., after receiving GoDaddy Payments / Commerce360 receipt email)
        [Function("AdminConfirmDeposit")]
        public async Task<HttpResponseData> AdminConfirmDeposit(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "dispatch/schedule/confirm-deposit")] HttpRequestData req)
        {
            if (!IsAdminAuthorized(req))
            {
                return req.CreateResponse(HttpStatusCode.Unauthorized);
            }

            AdminCancelDto? input;
            try
            {
                input = await JsonSerializer.DeserializeAsync<AdminCancelDto>(req.Body, JsonOptions);
            }
            catch
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (input == null || string.IsNullOrWhiteSpace(input.Id))
            {
                return req.CreateResponse(HttpStatusCode.BadRequest);
            }

            if (!TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId))
            {
                return req.CreateResponse(HttpStatusCode.InternalServerError);
            }

            string businessId = string.IsNullOrWhiteSpace(input.BusinessId) ? "forged-labor" : input.BusinessId.Trim();
            var doc = await GetCosmosDocumentAsync<CosmosScheduleDocument>(
                endpoint, key, databaseId, "leads", businessId, input.Id);

            if (doc == null)
            {
                return req.CreateResponse(HttpStatusCode.NotFound);
            }

            doc.DepositPaid = true;
            if (!string.Equals(doc.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                doc.Status = "confirmed";
            }

            await ReplaceCosmosDocumentAsync(endpoint, key, databaseId, "leads", businessId, doc.Id, doc);

            var resp = req.CreateResponse(HttpStatusCode.OK);
            await resp.WriteAsJsonAsync(new { confirmed = true, id = doc.Id, status = doc.Status, depositPaid = doc.DepositPaid });
            return resp;
        }

        private static bool IsAdminAuthorized(HttpRequestData req)
        {
            string expectedPin = Environment.GetEnvironmentVariable("ADMIN_SCHEDULE_PIN") ?? "4254";
            if (!req.Headers.TryGetValues("X-Admin-Pin", out var values))
            {
                return false;
            }
            string provided = values.FirstOrDefault() ?? "";
            return string.Equals(provided.Trim(), expectedPin.Trim(), StringComparison.Ordinal);
        }

        private static string? GetQueryParam(Uri url, string key)
        {
            var query = url.Query.TrimStart('?');
            if (string.IsNullOrEmpty(query)) return null;
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && string.Equals(Uri.UnescapeDataString(parts[0]), key, StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }
            return null;
        }

        private async Task TrySendBookingNotificationAsync(
            CosmosScheduleDocument booking,
            string cosmosEndpoint,
            string cosmosKey,
            string databaseId)
        {
            string? brevoApiKey = Environment.GetEnvironmentVariable("BREVO_API_KEY");
            string? recipientEmail = Environment.GetEnvironmentVariable("LEAD_NOTIFICATION_EMAIL");
            string? senderEmail = Environment.GetEnvironmentVariable("BREVO_SENDER_EMAIL");

            if (string.IsNullOrWhiteSpace(brevoApiKey) || string.IsNullOrWhiteSpace(recipientEmail) || string.IsNullOrWhiteSpace(senderEmail))
            {
                var clientDoc = await GetCosmosDocumentAsync<CosmosClientRecord>(
                    cosmosEndpoint, cosmosKey, databaseId, "clients", booking.BusinessId, booking.BusinessId);
                if (clientDoc != null && clientDoc.IsActive)
                {
                    if (string.IsNullOrWhiteSpace(brevoApiKey))
                        brevoApiKey = clientDoc.BrevoApiKey;
                    if (string.IsNullOrWhiteSpace(recipientEmail))
                        recipientEmail = !string.IsNullOrWhiteSpace(clientDoc.LeadNotificationEmail) ? clientDoc.LeadNotificationEmail : clientDoc.PrimaryEmail;
                    if (string.IsNullOrWhiteSpace(senderEmail))
                        senderEmail = clientDoc.BrevoSenderEmail;
                }
            }

            if (string.IsNullOrWhiteSpace(senderEmail))
                senderEmail = "info@jbdigitalservices.net";

            if (string.IsNullOrWhiteSpace(brevoApiKey) || string.IsNullOrWhiteSpace(recipientEmail))
            {
                return;
            }

            try
            {
                string depositStr = booking.DepositCents <= 0
                    ? "Free Consultation ($0)"
                    : string.Equals(booking.PaymentProvider, PaymentProviderNames.Stripe, StringComparison.OrdinalIgnoreCase)
                        ? $"${booking.DepositCents / 100m:F2} ({booking.Status} — customer redirected to Stripe Checkout; status updates automatically once paid)"
                        : string.Equals(booking.PaymentProvider, PaymentProviderNames.GoDaddyPayLinks, StringComparison.OrdinalIgnoreCase)
                            ? $"${booking.DepositCents / 100m:F2} ({booking.Status} — customer directed to GoDaddy / Commerce360 pay link; match with payment receipt email and confirm in /admin/schedule)"
                            : $"${booking.DepositCents / 100m:F2} ({booking.Status})";

                string htmlBody = $@"
                    <h2>New Online Schedule Booking — Forged Labor</h2>
                    <table style='border-collapse:collapse;font-family:sans-serif;'>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Date:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.Date)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Time Slot:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.TimeSlot)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Service:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.ServiceType)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Crew Size:</td><td style='padding:6px 12px;'>{(booking.CrewSize > 0 ? $"{booking.CrewSize} Movers" : "N/A (Consultation)")}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Requested Movers:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.RequestedMovers)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Deposit:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(depositStr)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Customer:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.Name)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Phone:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.Phone)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Email:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.Email)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Origin:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.OriginAddress)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Destination:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.DestinationAddress)}</td></tr>
                        <tr><td style='padding:6px 12px;font-weight:bold;'>Notes:</td><td style='padding:6px 12px;'>{WebUtility.HtmlEncode(booking.Notes)}</td></tr>
                    </table>";

                var payload = new
                {
                    sender = new { name = "Forged Labor Scheduler", email = senderEmail },
                    to = new[] { new { email = recipientEmail, name = "Forged Labor" } },
                    replyTo = new { email = booking.Email, name = booking.Name },
                    subject = $"New Booking: {booking.Date} ({booking.TimeSlot}) — {booking.Name}",
                    htmlContent = htmlBody
                };

                using var emailReq = new HttpRequestMessage(HttpMethod.Post, "https://api.brevo.com/v3/smtp/email");
                emailReq.Headers.Add("api-key", brevoApiKey);
                emailReq.Content = JsonContent.Create(payload);
                await _httpClient.SendAsync(emailReq);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Brevo booking notification failed.");
            }
        }

        private async Task<List<CosmosScheduleDocument>> QueryScheduleDocumentsAsync(
            string cosmosEndpoint, string cosmosKey, string databaseId, string businessId)
        {
            string resourceLink = $"dbs/{databaseId}/colls/leads";
            string requestUri = $"{cosmosEndpoint}/{resourceLink}/docs";
            string utcDate = DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture);
            string authHeader = GenerateCosmosAuthToken("post", "docs", resourceLink, utcDate, cosmosKey);

            var queryPayload = new
            {
                query = "SELECT * FROM c WHERE c.businessId = @businessId AND (c.docType = 'booking' OR c.docType = 'block')",
                parameters = new[]
                {
                    new { name = "@businessId", value = businessId }
                }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
            request.Headers.Add("Authorization", authHeader);
            request.Headers.Add("x-ms-date", utcDate);
            request.Headers.Add("x-ms-version", "2018-12-31");
            request.Headers.Add("x-ms-documentdb-isquery", "True");
            request.Headers.Add("x-ms-documentdb-partitionkey", JsonSerializer.Serialize(new[] { businessId }));
            request.Content = new StringContent(
                JsonSerializer.Serialize(queryPayload, JsonOptions),
                Encoding.UTF8,
                "application/query+json");
            request.Content.Headers.ContentType!.CharSet = null;

            var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                string err = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Cosmos query failed ({Status}): {Error}", response.StatusCode, err);
                return new List<CosmosScheduleDocument>();
            }

            var result = await response.Content.ReadFromJsonAsync<CosmosQueryResponse<CosmosScheduleDocument>>(JsonOptions);
            return result?.Documents ?? new List<CosmosScheduleDocument>();
        }

        private async Task<T?> GetCosmosDocumentAsync<T>(
            string cosmosEndpoint, string cosmosKey, string databaseId, string containerId, string partitionKeyValue, string docId)
        {
            string resourceLink = $"dbs/{databaseId}/colls/{containerId}/docs/{Uri.EscapeDataString(docId)}";
            string requestUri = $"{cosmosEndpoint}/{resourceLink}";
            string utcDate = DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture);
            string authHeader = GenerateCosmosAuthToken("get", "docs", resourceLink, utcDate, cosmosKey);

            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Add("Authorization", authHeader);
            request.Headers.Add("x-ms-date", utcDate);
            request.Headers.Add("x-ms-version", "2018-12-31");
            request.Headers.Add("x-ms-documentdb-partitionkey", JsonSerializer.Serialize(new[] { partitionKeyValue }));

            var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode) return default;
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions);
        }

        private async Task<(bool Success, HttpStatusCode StatusCode, string ErrorBody)> CreateCosmosDocumentAsync<T>(
            string cosmosEndpoint, string cosmosKey, string databaseId, string containerId, string partitionKeyValue, T document)
        {
            string resourceLink = $"dbs/{databaseId}/colls/{containerId}";
            string requestUri = $"{cosmosEndpoint}/{resourceLink}/docs";
            string utcDate = DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture);
            string authHeader = GenerateCosmosAuthToken("post", "docs", resourceLink, utcDate, cosmosKey);

            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
            request.Headers.Add("Authorization", authHeader);
            request.Headers.Add("x-ms-date", utcDate);
            request.Headers.Add("x-ms-version", "2018-12-31");
            request.Headers.Add("x-ms-documentdb-partitionkey", JsonSerializer.Serialize(new[] { partitionKeyValue }));
            request.Content = new StringContent(JsonSerializer.Serialize(document, JsonOptions), Encoding.UTF8, "application/json");

            var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode) return (true, response.StatusCode, string.Empty);
            return (false, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private async Task<bool> ReplaceCosmosDocumentAsync<T>(
            string cosmosEndpoint, string cosmosKey, string databaseId, string containerId, string partitionKeyValue, string docId, T document)
        {
            string resourceLink = $"dbs/{databaseId}/colls/{containerId}/docs/{Uri.EscapeDataString(docId)}";
            string requestUri = $"{cosmosEndpoint}/{resourceLink}";
            string utcDate = DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture);
            string authHeader = GenerateCosmosAuthToken("put", "docs", resourceLink, utcDate, cosmosKey);

            using var request = new HttpRequestMessage(HttpMethod.Put, requestUri);
            request.Headers.Add("Authorization", authHeader);
            request.Headers.Add("x-ms-date", utcDate);
            request.Headers.Add("x-ms-version", "2018-12-31");
            request.Headers.Add("x-ms-documentdb-partitionkey", JsonSerializer.Serialize(new[] { partitionKeyValue }));
            request.Content = new StringContent(JsonSerializer.Serialize(document, JsonOptions), Encoding.UTF8, "application/json");

            var response = await _httpClient.SendAsync(request);
            return response.IsSuccessStatusCode;
        }

        private static bool TryGetCosmosCredentials(out string endpoint, out string key, out string databaseId)
        {
            endpoint = Environment.GetEnvironmentVariable("COSMOS_ENDPOINT")?.TrimEnd('/') ?? "";
            key = Environment.GetEnvironmentVariable("COSMOS_KEY") ?? "";
            databaseId = Environment.GetEnvironmentVariable("COSMOS_DATABASE_NAME") ?? "SmallBusinessPlatform";

            string connString = Environment.GetEnvironmentVariable("COSMOS_CONNECTION_STRING") ?? "";
            if (!string.IsNullOrWhiteSpace(connString))
            {
                foreach (var part in connString.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    int idx = part.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = part[..idx].Trim();
                    string v = part[(idx + 1)..].Trim();
                    if (k.Equals("AccountEndpoint", StringComparison.OrdinalIgnoreCase))
                        endpoint = v.TrimEnd('/');
                    else if (k.Equals("AccountKey", StringComparison.OrdinalIgnoreCase))
                        key = v;
                }
            }

            return !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(key);
        }

        private static string GenerateCosmosAuthToken(
            string verb, string resourceType, string resourceId, string utcDate, string masterKeyBase64)
        {
            byte[] keyBytes = Convert.FromBase64String(masterKeyBase64);
            string payload = $"{verb.ToLowerInvariant()}\n{resourceType.ToLowerInvariant()}\n{resourceId}\n{utcDate.ToLowerInvariant()}\n\n";
            using var hmac = new HMACSHA256(keyBytes);
            byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
            string signature = Convert.ToBase64String(hash);
            return Uri.EscapeDataString($"type=master&ver=1.0&sig={signature}");
        }
    }

    public class CosmosQueryResponse<T>
    {
        [JsonPropertyName("Documents")]
        public List<T> Documents { get; set; } = new();
    }

    public class PublicSlotDto
    {
        public string Date { get; set; } = string.Empty;
        public string TimeSlot { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int CrewSize { get; set; }
    }

    public class BookingRequestDto
    {
        public string BusinessId { get; set; } = "forged-labor";
        public string ServiceType { get; set; } = string.Empty;
        public int CrewSize { get; set; } = 2;
        public string Date { get; set; } = string.Empty;
        public string TimeSlot { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? OriginAddress { get; set; }
        public string? DestinationAddress { get; set; }
        public string? RequestedMovers { get; set; }
        public string? Notes { get; set; }
        public string? ReturnUrlBase { get; set; }
        public string Honeypot { get; set; } = string.Empty;
    }

    public class VerifyPaymentDto
    {
        public string BusinessId { get; set; } = "forged-labor";
        public string BookingId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string? Provider { get; set; }
    }

    public class AdminBlockDto
    {
        public string BusinessId { get; set; } = "forged-labor";
        public string Date { get; set; } = string.Empty;
        public string TimeSlot { get; set; } = string.Empty;
        public int CrewSize { get; set; } = 2;
        public string? Source { get; set; }
        public string? CustomerName { get; set; }
        public string? Notes { get; set; }
    }

    public class AdminCancelDto
    {
        public string BusinessId { get; set; } = "forged-labor";
        public string Id { get; set; } = string.Empty;
    }

    public class CosmosScheduleDocument
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("businessId")]
        public string BusinessId { get; set; } = string.Empty;

        [JsonPropertyName("docType")]
        public string DocType { get; set; } = "booking";

        [JsonPropertyName("createdAt")]
        public string CreatedAt { get; set; } = string.Empty;

        [JsonPropertyName("date")]
        public string Date { get; set; } = string.Empty;

        [JsonPropertyName("timeSlot")]
        public string TimeSlot { get; set; } = string.Empty;

        [JsonPropertyName("serviceType")]
        public string ServiceType { get; set; } = string.Empty;

        [JsonPropertyName("crewSize")]
        public int CrewSize { get; set; } = 2;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("phone")]
        public string Phone { get; set; } = string.Empty;

        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;

        [JsonPropertyName("originAddress")]
        public string OriginAddress { get; set; } = string.Empty;

        [JsonPropertyName("destinationAddress")]
        public string DestinationAddress { get; set; } = string.Empty;

        [JsonPropertyName("requestedMovers")]
        public string RequestedMovers { get; set; } = "Any Available Crew";

        [JsonPropertyName("notes")]
        public string Notes { get; set; } = string.Empty;

        [JsonPropertyName("source")]
        public string Source { get; set; } = "Website";

        [JsonPropertyName("depositCents")]
        public int DepositCents { get; set; }

        [JsonPropertyName("depositPaid")]
        public bool DepositPaid { get; set; }

        [JsonPropertyName("paymentProvider")]
        public string? PaymentProvider { get; set; }

        [JsonPropertyName("paymentSessionId")]
        public string? PaymentSessionId { get; set; }

        [JsonPropertyName("stripeSessionId")]
        public string? StripeSessionId { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "pending_deposit";
    }
}
