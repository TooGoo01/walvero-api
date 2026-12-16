using System.Text.Json.Serialization;

namespace Loyalty.Business.Models.PosApi
{
    // Walvero POS Loyalty API v1 — JSON kontrakt (camelCase). Məbləğlər manatla decimal, ID-lər string.

    public sealed class PosCardLookupRequest
    {
        public string? Identifier { get; set; }
        public string? StoreCode { get; set; }
        public string? TerminalCode { get; set; }
    }

    public sealed class PosCardLookupResponse
    {
        public bool Found { get; set; } = true;
        public PosCardDto Card { get; set; } = new();
    }

    public sealed class PosCardDto
    {
        public string CardId { get; set; } = "";
        public string CardNumber { get; set; } = "";
        public string CustomerId { get; set; } = "";
        public string HolderName { get; set; } = "";
        /// <summary>cashback | stamps</summary>
        public string ProgramType { get; set; } = "cashback";
        public string Currency { get; set; } = "AZN";
        public decimal Balance { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PosStampsDto? Stamps { get; set; }
        public bool CanPayWithBonus { get; set; }
        public bool OtpRequiredForBonus { get; set; }
        public bool Locked { get; set; }
        public string ScreenMessage { get; set; } = "";
        public string ReceiptMessage { get; set; } = "";
    }

    public sealed class PosStampsDto
    {
        public int Current { get; set; }
        public int PerReward { get; set; }
        public int RewardsAvailable { get; set; }
    }

    public sealed class PosOrderValidateRequest
    {
        public string? OrderId { get; set; }
        public string? StoreCode { get; set; }
        public string? CardId { get; set; }
        public string? Identifier { get; set; }
        public decimal Total { get; set; }
        public decimal BonusAmount { get; set; }
    }

    public sealed class PosOrderValidateResponse
    {
        public bool Allowed { get; set; }
        public decimal Balance { get; set; }
        public decimal MaxBonusAmount { get; set; }
        public bool OtpRequiredForBonus { get; set; }
        public string Message { get; set; } = "";
    }

    public sealed class PosOtpSendRequest
    {
        public string? OrderId { get; set; }
        public string? StoreCode { get; set; }
        public string? TerminalCode { get; set; }
        public string? CardId { get; set; }
        public string? Identifier { get; set; }
        public decimal BonusAmount { get; set; }
    }

    public sealed class PosOtpSendResponse
    {
        public string OtpRequestId { get; set; } = "";
        public string SentTo { get; set; } = "";
        public List<string> Channels { get; set; } = new();
        public DateTimeOffset ExpiresAt { get; set; }
        public int ResendAfterSeconds { get; set; }
        public string ScreenMessage { get; set; } = "";
    }

    public sealed class PosOtpVerifyRequest
    {
        public string? OtpRequestId { get; set; }
        public string? Code { get; set; }
    }

    public sealed class PosOtpVerifyResponse
    {
        public bool Verified { get; set; } = true;
        public string AuthorizationId { get; set; } = "";
        public string CardId { get; set; } = "";
        public string OrderId { get; set; } = "";
        public decimal AuthorizedAmount { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    public sealed class PosOrderCloseRequest
    {
        public string? OrderId { get; set; }
        public string? OrderNumber { get; set; }
        public string? StoreCode { get; set; }
        public string? TerminalCode { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? CardId { get; set; }
        public string? Identifier { get; set; }
        public string? Currency { get; set; }
        public decimal Total { get; set; }
        public List<PosOrderItemDto>? Items { get; set; }
        public List<PosPaymentDto>? Payments { get; set; }
    }

    public sealed class PosOrderItemDto
    {
        public string? Sku { get; set; }
        public string? Name { get; set; }
        public string? CategoryCode { get; set; }
        public string? GroupCode { get; set; }
        public decimal Quantity { get; set; }
        public decimal Price { get; set; }
        public decimal Amount { get; set; }
        public decimal Discount { get; set; }
    }

    public sealed class PosPaymentDto
    {
        /// <summary>cash | card | bonus | other</summary>
        public string? Type { get; set; }
        public string? Code { get; set; }
        public string? Name { get; set; }
        public decimal Amount { get; set; }
        public string? AuthorizationId { get; set; }
    }

    public sealed class PosOrderCloseResponse
    {
        /// <summary>applied | duplicate | replaced</summary>
        public string Status { get; set; } = "applied";
        public string OrderId { get; set; } = "";
        public string CardId { get; set; } = "";
        public decimal Spent { get; set; }
        public decimal Earned { get; set; }
        public int StampsEarned { get; set; }
        public decimal BalanceAfter { get; set; }
        public string ReceiptMessage { get; set; } = "";
    }

    public sealed class PosOrderRefundRequest
    {
        public string? OrderId { get; set; }
        public string? RefundId { get; set; }
        public string? StoreCode { get; set; }
        public DateTimeOffset? RefundedAt { get; set; }
        public string? Reason { get; set; }
    }

    public sealed class PosOrderRefundResponse
    {
        /// <summary>refunded | duplicate</summary>
        public string Status { get; set; } = "refunded";
        public string OrderId { get; set; } = "";
        public decimal BonusReversed { get; set; }
        public decimal BonusReturned { get; set; }
        public decimal BalanceAfter { get; set; }
    }

    public sealed class PosOrderStatusResponse
    {
        public string OrderId { get; set; } = "";
        /// <summary>applied | replaced | refunded</summary>
        public string Status { get; set; } = "applied";
        public string CardId { get; set; } = "";
        public decimal Total { get; set; }
        public decimal Spent { get; set; }
        public decimal Earned { get; set; }
        public DateTime ProcessedAt { get; set; }
        public bool Refunded { get; set; }
    }

    /// <summary>Servis nəticəsi: uğur (Value) və ya HTTP status + sabit xəta kodu.</summary>
    public sealed class PosApiResult<T>
    {
        public T? Value { get; init; }
        public int HttpStatus { get; init; } = 200;
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
        public int? AttemptsLeft { get; init; }
        public int? RetryAfterSeconds { get; init; }
        public bool IsSuccess => ErrorCode == null;

        public static PosApiResult<T> Ok(T value) => new() { Value = value };

        public static PosApiResult<T> Fail(int httpStatus, string code, string message, int? attemptsLeft = null, int? retryAfter = null) =>
            new() { HttpStatus = httpStatus, ErrorCode = code, ErrorMessage = message, AttemptsLeft = attemptsLeft, RetryAfterSeconds = retryAfter };
    }

    public static class PosApiErrors
    {
        public const string InvalidRequest = "invalid_request";
        public const string AmountMismatch = "amount_mismatch";
        public const string InvalidApiKey = "invalid_api_key";
        public const string MerchantInactive = "merchant_inactive";
        public const string CardNotFound = "card_not_found";
        public const string OrderNotFound = "order_not_found";
        public const string OrderRefunded = "order_refunded";
        public const string CardLocked = "card_locked";
        public const string InsufficientBalance = "insufficient_balance";
        public const string BonusNotAllowed = "bonus_not_allowed";
        public const string ServerError = "server_error";

        public const string OtpRequired = "otp_required";
        public const string OtpInvalid = "otp_invalid";
        public const string OtpExpired = "otp_expired";
        public const string OtpAttemptsExceeded = "otp_attempts_exceeded";
        public const string OtpResendTooSoon = "otp_resend_too_soon";
        public const string OtpUnavailable = "otp_unavailable";
        public const string OtpRequestNotFound = "otp_request_not_found";
        public const string AuthorizationAmountExceeded = "authorization_amount_exceeded";
    }
}
