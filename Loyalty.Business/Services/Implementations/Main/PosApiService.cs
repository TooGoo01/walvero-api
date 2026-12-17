using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Loyalty.Business.Helpers;
using Loyalty.Business.Models.PosApi;
using Loyalty.Business.Models.TenantIntegration;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Context;
using Loyalty.DataAccess.Entities.Main;
using Loyalty.DataAccess.Enums;
using Loyalty.DataAccess.Repositories.Abstractions.Main;
using Loyalty.Infrastructure.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Loyalty.Business.Services.Implementations.Main
{
    /// <summary>
    /// Walvero POS Loyalty API v1. Kart axtarışı r_keeper ilə ortaqdır, sifariş emalı ProcessIikoOrderEventAsync
    /// (SourcePrefix "pos_api"), eyni orderId-nin yenidən bağlanması PosOrderMarkers versiyaları ilə (.r1, .r2…).
    /// Bonusla ödəniş OTP ilə təsdiqlənir (balans hold YOXDUR — close balansı yenidən yoxlayır).
    /// </summary>
    public sealed class PosApiService : IPosApiService
    {
        public const string Source = "pos_api";

        public const int OtpLength = 6;
        public static readonly TimeSpan OtpTtl = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan AuthorizationTtl = TimeSpan.FromMinutes(15);
        public const int MaxOtpAttempts = 5;
        public const int ResendAfterSeconds = 60;
        /// <summary>SMS spam qoruması: bir karta 10 dəqiqədə ən çox bu qədər kod.</summary>
        public const int MaxSendsPer10Min = 5;
        public const int MaxOrderIdLength = 50;

        // App Store yoxlaması üçün test hesabı — RedeemService ilə eyni sabit kod
        private const string ReviewPhone = "+994222222222";
        private const string ReviewCode = "994789";

        private readonly LoyaltyWalletDbContext _db;
        private readonly IRkeeperLoyaltyService _cardFinder;
        private readonly ILoyaltyProgramRepository _programRepo;
        private readonly ITenantIntegrationResolver _resolver;
        private readonly IWalletWebhookService _webhookService;
        private readonly IOtpGenerator _otpGenerator;
        private readonly INotificationService _notificationService;
        private readonly ILogger<PosApiService> _logger;

        public PosApiService(
            LoyaltyWalletDbContext db,
            IRkeeperLoyaltyService cardFinder,
            ILoyaltyProgramRepository programRepo,
            ITenantIntegrationResolver resolver,
            IWalletWebhookService webhookService,
            IOtpGenerator otpGenerator,
            INotificationService notificationService,
            ILogger<PosApiService> logger)
        {
            _db = db;
            _cardFinder = cardFinder;
            _programRepo = programRepo;
            _resolver = resolver;
            _webhookService = webhookService;
            _otpGenerator = otpGenerator;
            _notificationService = notificationService;
            _logger = logger;
        }

        // ───────────────────────────── Card lookup / validate ─────────────────────────────

        public async Task<PosApiResult<PosCardLookupResponse>> LookupCardAsync(WalletWebhookResolvedContext ctx, PosCardLookupRequest request, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(request.Identifier))
                return PosApiResult<PosCardLookupResponse>.Fail(400, PosApiErrors.InvalidRequest, "identifier is required");

            var card = await _cardFinder.FindActiveCardAsync(ctx, request.Identifier.Trim(), 0, ct);
            if (card == null)
            {
                _logger.LogInformation("pos_api lookup NOT_FOUND. TenantId={TenantId} Store={Store}", ctx.TenantId, request.StoreCode);
                return PosApiResult<PosCardLookupResponse>.Fail(404, PosApiErrors.CardNotFound, "No active card for this identifier");
            }

            var branchCtx = await WithBranchAsync(ctx, request.StoreCode, ct);
            var info = await DescribeCardAsync(branchCtx, card, ct);
            _logger.LogInformation("pos_api lookup OK. TenantId={TenantId} CardId={CardId} Balance={Balance} Otp={Otp}",
                ctx.TenantId, card.Id, info.Card.Balance, info.Card.OtpRequiredForBonus);
            return PosApiResult<PosCardLookupResponse>.Ok(new PosCardLookupResponse { Card = info.Card });
        }

        public async Task<PosApiResult<PosOrderValidateResponse>> ValidateOrderAsync(WalletWebhookResolvedContext ctx, PosOrderValidateRequest request, CancellationToken ct = default)
        {
            if (request.BonusAmount < 0 || request.Total < 0)
                return PosApiResult<PosOrderValidateResponse>.Fail(400, PosApiErrors.InvalidRequest, "amounts must not be negative");

            var card = await ResolveCardAsync(ctx, request.CardId, request.Identifier, ct);
            if (card == null)
                return PosApiResult<PosOrderValidateResponse>.Fail(404, PosApiErrors.CardNotFound, "No active card for this identifier");

            var branchCtx = await WithBranchAsync(ctx, request.StoreCode, ct);
            var info = await DescribeCardAsync(branchCtx, card, ct);
            var c = info.Card;
            decimal max = c.CanPayWithBonus ? (request.Total > 0 ? Math.Min(c.Balance, request.Total) : c.Balance) : 0m;
            bool allowed = c.CanPayWithBonus && request.BonusAmount <= c.Balance
                           && (request.Total <= 0 || request.BonusAmount <= request.Total);

            string message = !c.CanPayWithBonus
                ? (c.Locked ? "Walvero: card is blocked" : "Walvero: this card cannot pay with bonus")
                : allowed
                    ? $"Walvero: {Fmt(request.BonusAmount)} AZN can be paid with bonus"
                    : request.BonusAmount > c.Balance
                        ? $"Walvero: insufficient balance ({Fmt(c.Balance)} AZN)"
                        : "Walvero: bonus amount exceeds order total";

            return PosApiResult<PosOrderValidateResponse>.Ok(new PosOrderValidateResponse
            {
                Allowed = allowed,
                Balance = c.Balance,
                MaxBonusAmount = max,
                OtpRequiredForBonus = c.OtpRequiredForBonus,
                Message = message
            });
        }

        // ───────────────────────────── OTP ─────────────────────────────

        public async Task<PosApiResult<PosOtpSendResponse>> SendOtpAsync(WalletWebhookResolvedContext ctx, PosOtpSendRequest request, CancellationToken ct = default)
        {
            var orderId = request.OrderId?.Trim() ?? "";
            if (orderId.Length == 0 || orderId.Length > MaxOrderIdLength)
                return PosApiResult<PosOtpSendResponse>.Fail(400, PosApiErrors.InvalidRequest, $"orderId is required (max {MaxOrderIdLength} chars)");
            if (request.BonusAmount <= 0)
                return PosApiResult<PosOtpSendResponse>.Fail(400, PosApiErrors.InvalidRequest, "bonusAmount must be greater than 0");

            var card = await ResolveCardAsync(ctx, request.CardId, request.Identifier, ct);
            if (card == null)
                return PosApiResult<PosOtpSendResponse>.Fail(404, PosApiErrors.CardNotFound, "No active card for this identifier");

            var branchCtx = await WithBranchAsync(ctx, request.StoreCode, ct);
            var info = await DescribeCardAsync(branchCtx, card, ct);
            var bonusError = BonusPaymentError<PosOtpSendResponse>(info.Card, request.BonusAmount, card.CurrentPoints);
            if (bonusError != null) return bonusError;

            var customer = info.Customer;
            var phone = PhoneNormalizer.ToE164(customer?.PhoneNumber);
            if (phone == null)
                return PosApiResult<PosOtpSendResponse>.Fail(422, PosApiErrors.OtpUnavailable, "Guest has no phone number; bonus payment is not possible");

            var now = DateTime.UtcNow;

            // SMS spam qoruması
            var since = now.AddMinutes(-10);
            int recentSends = await _db.PosBonusOtps.CountAsync(o => o.LoyaltyCardId == card.Id && o.LastSentUtc >= since, ct);
            if (recentSends >= MaxSendsPer10Min)
                return PosApiResult<PosOtpSendResponse>.Fail(429, PosApiErrors.OtpResendTooSoon,
                    "Too many codes for this card; try again later", retryAfter: 600);

            // Eyni sifariş + kart üçün əvvəlki istifadə olunmamış sorğular: resend gözləməsi, sonra ləğv
            var previous = await _db.PosBonusOtps
                .Where(o => o.TenantIntegrationId == ctx.TenantIntegrationId && o.OrderId == orderId
                            && o.LoyaltyCardId == card.Id && o.UsedUtc == null
                            && (o.Status == PosBonusOtpStatus.Pending || o.Status == PosBonusOtpStatus.Verified))
                .ToListAsync(ct);
            var last = previous.OrderByDescending(o => o.LastSentUtc).FirstOrDefault();
            if (last != null)
            {
                int waited = (int)(now - last.LastSentUtc).TotalSeconds;
                if (waited < ResendAfterSeconds)
                    return PosApiResult<PosOtpSendResponse>.Fail(429, PosApiErrors.OtpResendTooSoon,
                        $"Wait {ResendAfterSeconds - waited} s before sending a new code", retryAfter: ResendAfterSeconds - waited);
            }
            foreach (var p in previous)
            {
                p.Status = PosBonusOtpStatus.Cancelled;
                p.EditDate = now;
            }

            // Test/review nömrəsi: sabit kod, heç nə göndərilmir (SMS provayderi saxta nömrəni rədd edir → 503 olardı)
            bool isReviewPhone = string.Equals(phone, ReviewPhone, StringComparison.Ordinal);
            string code = isReviewPhone ? ReviewCode : _otpGenerator.GenerateNumeric(OtpLength);
            var otp = new PosBonusOtp
            {
                TenantId = ctx.TenantId,
                TenantIntegrationId = ctx.TenantIntegrationId,
                LoyaltyCardId = card.Id,
                BranchId = branchCtx.BranchId,
                OrderId = orderId,
                Amount = request.BonusAmount,
                CodeHash = HashCode(orderId, code),
                CodeExpiresUtc = now.Add(OtpTtl),
                LastSentUtc = now,
                SentTo = MaskPhone(phone),
                Status = PosBonusOtpStatus.Pending,
                RegUserId = 1,
                RegDate = now,
                IsActive = true
            };
            _db.PosBonusOtps.Add(otp);
            await _db.SaveChangesAsync(ct);

            var channels = isReviewPhone
                ? new List<string> { "test" }
                : await DeliverOtpAsync(ctx, customer!, phone, code, request.BonusAmount, otp.Id, ct);
            if (channels.Count == 0)
            {
                otp.Status = PosBonusOtpStatus.Cancelled;
                await _db.SaveChangesAsync(ct);
                return PosApiResult<PosOtpSendResponse>.Fail(503, PosApiErrors.ServerError, "The code could not be delivered; retry");
            }

            _logger.LogInformation(
                "pos_api OTP sent. TenantId={TenantId} OtpId={OtpId} CardId={CardId} Order={Order} Amount={Amount} Channels={Channels} Cancelled={Cancelled}",
                ctx.TenantId, otp.Id, card.Id, orderId, request.BonusAmount, string.Join(",", channels), previous.Count);

            return PosApiResult<PosOtpSendResponse>.Ok(new PosOtpSendResponse
            {
                OtpRequestId = otp.Id.ToString(CultureInfo.InvariantCulture),
                SentTo = otp.SentTo!,
                Channels = channels,
                ExpiresAt = ToBaku(otp.CodeExpiresUtc),
                ResendAfterSeconds = ResendAfterSeconds,
                ScreenMessage = $"Code sent to {otp.SentTo}"
            });
        }

        public async Task<PosApiResult<PosOtpVerifyResponse>> VerifyOtpAsync(WalletWebhookResolvedContext ctx, PosOtpVerifyRequest request, CancellationToken ct = default)
        {
            var code = new string((request.Code ?? "").Where(char.IsDigit).ToArray());
            if (!int.TryParse(request.OtpRequestId, NumberStyles.None, CultureInfo.InvariantCulture, out var otpId) || code.Length == 0)
                return PosApiResult<PosOtpVerifyResponse>.Fail(400, PosApiErrors.InvalidRequest, "otpRequestId and code are required");

            var otp = await _db.PosBonusOtps.FirstOrDefaultAsync(o => o.Id == otpId && o.TenantIntegrationId == ctx.TenantIntegrationId, ct);
            if (otp == null || otp.Status == PosBonusOtpStatus.Cancelled)
                return PosApiResult<PosOtpVerifyResponse>.Fail(404, PosApiErrors.OtpRequestNotFound, "Unknown or cancelled otpRequestId; send a new code");
            if (otp.Status == PosBonusOtpStatus.Locked)
                return PosApiResult<PosOtpVerifyResponse>.Fail(429, PosApiErrors.OtpAttemptsExceeded, "Too many wrong attempts; send a new code or take another payment");

            var now = DateTime.UtcNow;
            bool match = HashEquals(otp.CodeHash, HashCode(otp.OrderId, code));

            // Artıq təsdiqlənib (kassa cavabı itirib təkrar göndərir) → eyni avtorizasiya
            if (otp.Status == PosBonusOtpStatus.Verified && match)
                return PosApiResult<PosOtpVerifyResponse>.Ok(ToVerifyResponse(otp));

            if (otp.CodeExpiresUtc <= now)
                return PosApiResult<PosOtpVerifyResponse>.Fail(422, PosApiErrors.OtpExpired, "The code has expired; send a new code");

            if (!match)
            {
                otp.FailedAttempts++;
                otp.EditDate = now;
                if (otp.FailedAttempts >= MaxOtpAttempts)
                    otp.Status = PosBonusOtpStatus.Locked;
                await _db.SaveChangesAsync(ct);
                _logger.LogWarning("pos_api OTP wrong. TenantId={TenantId} OtpId={OtpId} Attempts={Attempts}", ctx.TenantId, otp.Id, otp.FailedAttempts);
                return otp.Status == PosBonusOtpStatus.Locked
                    ? PosApiResult<PosOtpVerifyResponse>.Fail(429, PosApiErrors.OtpAttemptsExceeded, "Too many wrong attempts; send a new code or take another payment")
                    : PosApiResult<PosOtpVerifyResponse>.Fail(422, PosApiErrors.OtpInvalid, "Wrong code", attemptsLeft: MaxOtpAttempts - otp.FailedAttempts);
            }

            otp.Status = PosBonusOtpStatus.Verified;
            otp.AuthorizationId = NewAuthorizationId();
            otp.AuthorizationExpiresUtc = now.Add(AuthorizationTtl);
            otp.EditDate = now;
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation("pos_api OTP verified. TenantId={TenantId} OtpId={OtpId} CardId={CardId} Amount={Amount}",
                ctx.TenantId, otp.Id, otp.LoyaltyCardId, otp.Amount);
            return PosApiResult<PosOtpVerifyResponse>.Ok(ToVerifyResponse(otp));
        }

        // ───────────────────────────── Order close ─────────────────────────────

        public async Task<PosApiResult<PosOrderCloseResponse>> CloseOrderAsync(WalletWebhookResolvedContext ctx, PosOrderCloseRequest request, CancellationToken ct = default)
        {
            var invalid = ValidateClose(request);
            if (invalid != null)
                return invalid;

            string orderId = request.OrderId!.Trim();
            var payments = request.Payments!;
            decimal bonusPaid = payments.Where(IsBonus).Sum(p => p.Amount);

            var card = await ResolveCardAsync(ctx, request.CardId, request.Identifier, ct);
            if (card == null)
                return PosApiResult<PosOrderCloseResponse>.Fail(404, PosApiErrors.CardNotFound, "No active card for this identifier");

            var branchCtx = await WithBranchAsync(ctx, request.StoreCode, ct);
            string baseOrderId = BaseOrderId(ctx, orderId);
            var markers = await LoadMarkersAsync(baseOrderId, ct);
            var version = RkeeperLoyaltyService.ResolveCheckVersion(baseOrderId, false, request.Total, bonusPaid,
                markers.Select(m => (m.OrderKey, m.TotalSum, m.WalletRedeem)), Source);

            if (version.Duplicate)
            {
                var dup = markers.FirstOrDefault(m => m.OrderKey == ClosedKey(version.OrderId));
                var currentBalance = await _db.LoyaltyCards.AsNoTracking().Where(x => x.Id == card.Id).Select(x => x.CurrentPoints).FirstAsync(ct);
                _logger.LogInformation("pos_api close DUPLICATE. TenantId={TenantId} Order={Order} CardId={CardId}", ctx.TenantId, orderId, card.Id);
                return PosApiResult<PosOrderCloseResponse>.Ok(CloseResponse("duplicate", orderId, card.Id, dup, currentBalance));
            }

            // Hamısı qaytarılıb, aktiv versiya yoxdur → bu orderId artıq bağlanıb-qaytarılıb
            if (version.ReverseFirstOrderId == null && markers.Count > 0 && version.OrderId != baseOrderId)
                return PosApiResult<PosOrderCloseResponse>.Fail(409, PosApiErrors.OrderRefunded, "This order was already refunded; use a new orderId");

            PosBonusOtp? authorization = null;
            if (bonusPaid > 0m)
            {
                var info = await DescribeCardAsync(branchCtx, card, ct);
                if (info.Card.Locked)
                    return PosApiResult<PosOrderCloseResponse>.Fail(422, PosApiErrors.CardLocked, "Card is blocked");
                // Balans 0 olsa belə yenidən bağlanmada əvvəlki çıxılma geri qayıdır → burada yalnız kart növü/müddət
                if (info.Card.ProgramType == "stamps" || card.IsPointsExpired())
                    return PosApiResult<PosOrderCloseResponse>.Fail(422, PosApiErrors.BonusNotAllowed, "This card cannot pay with bonus");

                if (info.Card.OtpRequiredForBonus)
                {
                    var authIds = payments.Where(IsBonus).Select(p => p.AuthorizationId?.Trim()).Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
                    if (authIds.Count == 0)
                        return PosApiResult<PosOrderCloseResponse>.Fail(422, PosApiErrors.OtpRequired, "Bonus payment needs a confirmed code (authorizationId)");
                    if (authIds.Count > 1)
                        return PosApiResult<PosOrderCloseResponse>.Fail(400, PosApiErrors.InvalidRequest, "Use one authorizationId per order");

                    string authId = authIds[0]!;
                    authorization = await _db.PosBonusOtps.FirstOrDefaultAsync(
                        o => o.AuthorizationId == authId && o.TenantIntegrationId == ctx.TenantIntegrationId, ct);
                    var authError = CheckAuthorization(authorization, orderId, card.Id, bonusPaid, DateTime.UtcNow);
                    if (authError != null)
                    {
                        _logger.LogWarning("pos_api close AUTH_REJECTED. TenantId={TenantId} Order={Order} CardId={CardId} Code={Code}",
                            ctx.TenantId, orderId, card.Id, authError.Value.Code);
                        return PosApiResult<PosOrderCloseResponse>.Fail(authError.Value.Http, authError.Value.Code, authError.Value.Message);
                    }
                }

                // Yenidən bağlanmada əvvəlki versiyanın çıxılması geri qayıdacaq
                decimal available = card.CurrentPoints + version.RefundOnReverse;
                if (available < bonusPaid)
                    return PosApiResult<PosOrderCloseResponse>.Fail(422, PosApiErrors.InsufficientBalance,
                        $"Balance {Fmt(available)} AZN is less than bonus payment {Fmt(bonusPaid)} AZN");
            }

            if (version.ReverseFirstOrderId != null)
            {
                var reverse = BuildOrderEvent(request, card, version.ReverseFirstOrderId, isReturn: true);
                var reversed = await _webhookService.ProcessIikoOrderEventAsync(branchCtx, reverse, ct);
                _logger.LogInformation("pos_api close REPLACE reverse. TenantId={TenantId} Order={Order} Old={Old} New={New} Success={Success} Message={Message}",
                    ctx.TenantId, orderId, version.ReverseFirstOrderId, version.OrderId, reversed.Success, reversed.Message);
                if (!reversed.Success)
                    return PosApiResult<PosOrderCloseResponse>.Fail(500, PosApiErrors.ServerError, "Walvero could not reverse the previous version; retry");
            }

            var evt = BuildOrderEvent(request, card, version.OrderId, isReturn: false);
            var result = await _webhookService.ProcessIikoOrderEventAsync(branchCtx, evt, ct);
            _logger.LogInformation(
                "pos_api close. TenantId={TenantId} Order={Order} Version={Version} CardId={CardId} Total={Total} Bonus={Bonus} BranchId={BranchId} Success={Success} Message={Message}",
                ctx.TenantId, orderId, version.OrderId, card.Id, request.Total, bonusPaid, branchCtx.BranchId, result.Success, result.Message);
            if (!result.Success)
                return PosApiResult<PosOrderCloseResponse>.Fail(500, PosApiErrors.ServerError, "Walvero could not process the order; retry with the same orderId");

            if (authorization != null && authorization.UsedUtc == null)
            {
                authorization.UsedUtc = DateTime.UtcNow;
                authorization.EditDate = authorization.UsedUtc;
                await _db.SaveChangesAsync(ct);
            }

            var marker = await _db.PosOrderMarkers.AsNoTracking().FirstOrDefaultAsync(m => m.OrderKey == ClosedKey(version.OrderId), ct);
            decimal balanceAfter = marker?.BalanceAfter
                ?? await _db.LoyaltyCards.AsNoTracking().Where(x => x.Id == card.Id).Select(x => x.CurrentPoints).FirstAsync(ct);
            string status = version.ReverseFirstOrderId != null ? "replaced" : "applied";
            return PosApiResult<PosOrderCloseResponse>.Ok(CloseResponse(status, orderId, card.Id, marker, balanceAfter));
        }

        /// <summary>Avtorizasiya yoxlaması (saf funksiya — test olunur). null = keçərlidir.</summary>
        public static (int Http, string Code, string Message)? CheckAuthorization(
            PosBonusOtp? auth, string orderId, int cardId, decimal bonusPaid, DateTime nowUtc)
        {
            if (auth == null || auth.Status != PosBonusOtpStatus.Verified || auth.AuthorizationId == null)
                return (422, PosApiErrors.OtpRequired, "Unknown authorizationId; confirm the bonus payment with a code");
            if (!string.Equals(auth.OrderId, orderId, StringComparison.Ordinal) || auth.LoyaltyCardId != cardId)
                return (422, PosApiErrors.OtpRequired, "authorizationId belongs to another order or card");
            if (bonusPaid > auth.Amount)
                return (422, PosApiErrors.AuthorizationAmountExceeded,
                    $"Bonus payment {Fmt(bonusPaid)} AZN is above the confirmed {Fmt(auth.Amount)} AZN");
            // İstifadə olunmuş avtorizasiya eyni sifarişin təkrar/yenidən bağlanması üçün müddətsiz keçərlidir (kassa növbəsi 7 gün)
            if (auth.UsedUtc == null && (auth.AuthorizationExpiresUtc == null || auth.AuthorizationExpiresUtc <= nowUtc))
                return (422, PosApiErrors.OtpExpired, "authorizationId has expired; send a new code");
            return null;
        }

        // ───────────────────────────── Refund / status ─────────────────────────────

        public async Task<PosApiResult<PosOrderRefundResponse>> RefundOrderAsync(WalletWebhookResolvedContext ctx, PosOrderRefundRequest request, CancellationToken ct = default)
        {
            var orderId = request.OrderId?.Trim() ?? "";
            if (orderId.Length == 0 || orderId.Length > MaxOrderIdLength)
                return PosApiResult<PosOrderRefundResponse>.Fail(400, PosApiErrors.InvalidRequest, $"orderId is required (max {MaxOrderIdLength} chars)");
            if (string.IsNullOrWhiteSpace(request.RefundId))
                return PosApiResult<PosOrderRefundResponse>.Fail(400, PosApiErrors.InvalidRequest, "refundId is required");

            string baseOrderId = BaseOrderId(ctx, orderId);
            var markers = await LoadMarkersAsync(baseOrderId, ct);
            if (markers.Count == 0)
                return PosApiResult<PosOrderRefundResponse>.Fail(404, PosApiErrors.OrderNotFound, "Walvero has no closed order with this orderId");

            var version = RkeeperLoyaltyService.ResolveCheckVersion(baseOrderId, true, 0m, 0m,
                markers.Select(m => (m.OrderKey, m.TotalSum, m.WalletRedeem)), Source);
            int cardId = markers[0].LoyaltyCardId;

            if (version.Duplicate)
            {
                var balance = await _db.LoyaltyCards.AsNoTracking().Where(x => x.Id == cardId).Select(x => x.CurrentPoints).FirstAsync(ct);
                return PosApiResult<PosOrderRefundResponse>.Ok(new PosOrderRefundResponse
                {
                    Status = "duplicate", OrderId = orderId, BalanceAfter = balance
                });
            }

            var closed = markers.FirstOrDefault(m => m.OrderKey == ClosedKey(version.OrderId));
            if (closed == null)
                return PosApiResult<PosOrderRefundResponse>.Fail(404, PosApiErrors.OrderNotFound, "Walvero has no closed order with this orderId");

            var card = await _db.LoyaltyCards.AsNoTracking().FirstAsync(x => x.Id == closed.LoyaltyCardId, ct);
            var branchCtx = await WithBranchAsync(ctx, request.StoreCode, ct);
            var evt = new IikoOrderEventRequest
            {
                SourcePrefix = Source,
                EventType = "OrderReturned",
                OrderId = version.OrderId,
                TotalSum = closed.TotalSum,
                FullSum = closed.TotalSum,
                CustomerCardNumber = card.CardNumber
            };
            var result = await _webhookService.ProcessIikoOrderEventAsync(branchCtx, evt, ct);
            _logger.LogInformation("pos_api refund. TenantId={TenantId} Order={Order} Version={Version} RefundId={RefundId} Reason={Reason} Success={Success} Message={Message}",
                ctx.TenantId, orderId, version.OrderId, request.RefundId, request.Reason, result.Success, result.Message);
            if (!result.Success)
                return PosApiResult<PosOrderRefundResponse>.Fail(500, PosApiErrors.ServerError, "Walvero could not process the refund; retry with the same refundId");

            var returned = await _db.PosOrderMarkers.AsNoTracking().FirstOrDefaultAsync(m => m.OrderKey == $"{Source}:{version.OrderId}:OrderReturned", ct);
            decimal balanceAfter = await _db.LoyaltyCards.AsNoTracking().Where(x => x.Id == card.Id).Select(x => x.CurrentPoints).FirstAsync(ct);
            return PosApiResult<PosOrderRefundResponse>.Ok(new PosOrderRefundResponse
            {
                Status = "refunded",
                OrderId = orderId,
                BonusReversed = closed.EarnedValue + closed.WelcomeBonus,
                BonusReturned = closed.WalletRedeem,
                BalanceAfter = returned?.BalanceAfter ?? balanceAfter
            });
        }

        public async Task<PosApiResult<PosOrderStatusResponse>> GetOrderAsync(WalletWebhookResolvedContext ctx, string orderId, CancellationToken ct = default)
        {
            orderId = orderId?.Trim() ?? "";
            if (orderId.Length == 0 || orderId.Length > MaxOrderIdLength)
                return PosApiResult<PosOrderStatusResponse>.Fail(400, PosApiErrors.InvalidRequest, "orderId is required");

            string baseOrderId = BaseOrderId(ctx, orderId);
            var markers = await LoadMarkersAsync(baseOrderId, ct);
            var closedMarkers = markers.Where(m => m.OrderKey.EndsWith(":OrderClosed", StringComparison.Ordinal)).OrderBy(m => m.Id).ToList();
            if (closedMarkers.Count == 0)
                return PosApiResult<PosOrderStatusResponse>.Fail(404, PosApiErrors.OrderNotFound, "Walvero has no closed order with this orderId");

            var returnedKeys = markers.Where(m => m.OrderKey.EndsWith(":OrderReturned", StringComparison.Ordinal))
                .Select(m => m.OrderKey[..^":OrderReturned".Length] + ":OrderClosed").ToHashSet();
            var latest = closedMarkers[^1];
            bool refunded = returnedKeys.Contains(latest.OrderKey);
            string status = refunded ? "refunded" : closedMarkers.Count > 1 ? "replaced" : "applied";

            return PosApiResult<PosOrderStatusResponse>.Ok(new PosOrderStatusResponse
            {
                OrderId = orderId,
                Status = status,
                CardId = latest.LoyaltyCardId.ToString(CultureInfo.InvariantCulture),
                Total = latest.TotalSum,
                Spent = latest.WalletRedeem,
                Earned = latest.EarnedValue + latest.WelcomeBonus,
                ProcessedAt = DateTime.SpecifyKind(latest.RegDate, DateTimeKind.Utc),
                Refunded = refunded
            });
        }

        // ───────────────────────────── Helpers ─────────────────────────────

        private sealed record CardDescription(PosCardDto Card, Customer? Customer);

        private async Task<CardDescription> DescribeCardAsync(WalletWebhookResolvedContext ctx, LoyaltyCard card, CancellationToken ct)
        {
            var customer = await _db.Customers.AsNoTracking().Include(c => c.applicationUser)
                .FirstOrDefaultAsync(c => c.Id == card.CustomerId, ct);
            var program = await _programRepo.GetByIdNameAsync(card.LoyaltyProgramId, ct);
            var template = program?.CardTemplate;
            var type = template?.EffectiveType ?? CardTemplateType.PointsBased;
            bool stampsOnly = type == CardTemplateType.ProgressBased;
            bool hasStamps = stampsOnly || template?.HasSeparateStamps == true;
            bool locked = !card.IsActive || card.Status != CardStatus.Active;
            bool expired = card.IsPointsExpired();
            decimal balance = stampsOnly || expired ? 0m : card.CurrentPoints;
            int perReward = Math.Max(1, template?.TotalSteps ?? 10);

            var holder = $"{customer?.FirstName} {customer?.LastName}".Trim();
            if (holder.Length == 0) holder = MaskPhone(PhoneNormalizer.ToE164(customer?.PhoneNumber)) ?? card.CardNumber;

            string message = stampsOnly
                ? $"Walvero: {card.CurrentSteps}/{perReward} stamps, {card.CompletedCycles} free item"
                : $"Walvero balance: {Fmt(balance)} AZN{(expired ? " (expired)" : "")}";

            var dto = new PosCardDto
            {
                CardId = card.Id.ToString(CultureInfo.InvariantCulture),
                CardNumber = card.CardNumber,
                CustomerId = card.CustomerId.ToString(CultureInfo.InvariantCulture),
                HolderName = holder,
                ProgramType = stampsOnly ? "stamps" : "cashback",
                Balance = balance,
                Stamps = hasStamps ? new PosStampsDto { Current = card.CurrentSteps, PerReward = perReward, RewardsAvailable = card.CompletedCycles } : null,
                CanPayWithBonus = !locked && !stampsOnly && !expired && balance > 0m,
                OtpRequiredForBonus = await IsOtpRequiredAsync(ctx, ct),
                Locked = locked,
                ScreenMessage = Truncate(message, 255),
                ReceiptMessage = Truncate(message, 255)
            };
            return new CardDescription(dto, customer);
        }

        /// <summary>Filial ayarı tenant ayarını üstələyir (RedeemService ilə eyni qayda).</summary>
        private async Task<bool> IsOtpRequiredAsync(WalletWebhookResolvedContext ctx, CancellationToken ct)
        {
            if (ctx.BranchId.HasValue)
            {
                var branchFlag = await _db.Branches.AsNoTracking().Where(b => b.Id == ctx.BranchId.Value)
                    .Select(b => b.RequireOtpConfirm).FirstOrDefaultAsync(ct);
                if (branchFlag.HasValue) return branchFlag.Value;
            }
            return await _db.Tenants.AsNoTracking().Where(t => t.Id == ctx.TenantId)
                .Select(t => t.RequireConfirmation).FirstOrDefaultAsync(ct);
        }

        private static PosApiResult<T>? BonusPaymentError<T>(PosCardDto card, decimal amount, decimal balance)
        {
            if (card.Locked) return PosApiResult<T>.Fail(422, PosApiErrors.CardLocked, "Card is blocked");
            if (card.ProgramType == "stamps" || (!card.CanPayWithBonus && balance > 0m))
                return PosApiResult<T>.Fail(422, PosApiErrors.BonusNotAllowed, "This card cannot pay with bonus");
            if (amount > card.Balance)
                return PosApiResult<T>.Fail(422, PosApiErrors.InsufficientBalance,
                    $"Balance {Fmt(card.Balance)} AZN is less than bonus payment {Fmt(amount)} AZN");
            return null;
        }

        private async Task<List<string>> DeliverOtpAsync(WalletWebhookResolvedContext ctx, Customer customer, string phone,
            string code, decimal amount, int otpId, CancellationToken ct)
        {
            var merchant = await _db.Tenants.AsNoTracking().Where(t => t.Id == ctx.TenantId).Select(t => t.CompanyName).FirstOrDefaultAsync(ct);
            // ASCII — tək SMS seqmenti
            string text = $"{Ascii(merchant) ?? "Walvero"}: {Fmt(amount)} AZN bonus odenisi. Tesdiq kodu: {code}. Kodu yalniz kassire deyin.";
            var channels = new List<string>();

            try
            {
                if (await Helper.SendSmsAsync(phone, text, ct))
                    channels.Add("sms");
                else
                    _logger.LogWarning("pos_api OTP SMS failed. OtpId={OtpId} Phone={Phone}", otpId, MaskPhone(phone));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "pos_api OTP SMS error. OtpId={OtpId} Phone={Phone}", otpId, MaskPhone(phone));
            }

            var appUserId = customer.applicationUser?.Id;
            if (appUserId.HasValue)
            {
                try
                {
                    var data = new Dictionary<string, string>
                    {
                        { "type", "otp" },
                        { "otpCode", code },
                        { "expiryMinutes", ((int)OtpTtl.TotalMinutes).ToString(CultureInfo.InvariantCulture) }
                    };
                    if (await _notificationService.SendToUserAsync(appUserId.Value, "Təsdiq", text, data) > 0)
                        channels.Add("push");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "pos_api OTP push error. OtpId={OtpId}", otpId);
                }
            }
            return channels;
        }

        private async Task<LoyaltyCard?> ResolveCardAsync(WalletWebhookResolvedContext ctx, string? cardId, string? identifier, CancellationToken ct)
        {
            long account = long.TryParse(cardId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a : 0;
            string code = identifier?.Trim() ?? "";
            if (account <= 0 && code.Length == 0) return null;
            return await _cardFinder.FindActiveCardAsync(ctx, code, account, ct);
        }

        /// <summary>storeCode → TenantIntegrationVenue (ExternalVenueId) → BranchId (yalnız eyni inteqrasiya).</summary>
        private async Task<WalletWebhookResolvedContext> WithBranchAsync(WalletWebhookResolvedContext ctx, string? storeCode, CancellationToken ct)
        {
            if (ctx.BranchId.HasValue || string.IsNullOrWhiteSpace(storeCode))
                return ctx;
            var venueCtx = await _resolver.ResolveByVenueAndSourceAsync(storeCode.Trim(), Source, ct);
            if (venueCtx == null || venueCtx.TenantIntegrationId != ctx.TenantIntegrationId || !venueCtx.BranchId.HasValue)
                return ctx;
            return new WalletWebhookResolvedContext
            {
                TenantId = ctx.TenantId,
                LoyaltyProgramId = ctx.LoyaltyProgramId,
                Source = ctx.Source,
                TenantIntegrationId = ctx.TenantIntegrationId,
                ExternalVenueId = venueCtx.ExternalVenueId,
                BranchId = venueCtx.BranchId,
                TenantIntegrationVenueId = venueCtx.TenantIntegrationVenueId,
                CardTrackMode = ctx.CardTrackMode,
                CardTrackDigits = ctx.CardTrackDigits
            };
        }

        private async Task<List<PosOrderMarker>> LoadMarkersAsync(string baseOrderId, CancellationToken ct)
        {
            string prefix = $"{Source}:{baseOrderId}";
            string p1 = prefix + ":", p2 = prefix + ".r";
            return await _db.PosOrderMarkers.AsNoTracking()
                .Where(m => m.OrderKey.StartsWith(p1) || m.OrderKey.StartsWith(p2))
                .OrderBy(m => m.Id)
                .ToListAsync(ct);
        }

        private static string BaseOrderId(WalletWebhookResolvedContext ctx, string orderId) => $"{ctx.TenantIntegrationId}:{orderId}";
        private static string ClosedKey(string versionOrderId) => $"{Source}:{versionOrderId}:OrderClosed";

        public static bool IsCredit(PosPaymentDto p) => string.Equals(p.Type?.Trim(), "credit", StringComparison.OrdinalIgnoreCase);

        public static bool IsBonus(PosPaymentDto p) => string.Equals(p.Type?.Trim(), "bonus", StringComparison.OrdinalIgnoreCase);

        private static readonly HashSet<string> PaymentTypes = new(StringComparer.OrdinalIgnoreCase) { "cash", "card", "bonus", "other", "credit" };

        /// <summary>Close sorğusunun formal yoxlaması (saf funksiya — test olunur).</summary>
        public static PosApiResult<PosOrderCloseResponse>? ValidateClose(PosOrderCloseRequest r)
        {
            static PosApiResult<PosOrderCloseResponse> Bad(string m) => PosApiResult<PosOrderCloseResponse>.Fail(400, PosApiErrors.InvalidRequest, m);

            var orderId = r.OrderId?.Trim() ?? "";
            if (orderId.Length == 0 || orderId.Length > MaxOrderIdLength) return Bad($"orderId is required (max {MaxOrderIdLength} chars)");
            if (string.IsNullOrWhiteSpace(r.CardId) && string.IsNullOrWhiteSpace(r.Identifier)) return Bad("cardId or identifier is required");
            if (r.ClosedAt == null) return Bad("closedAt is required");
            if (r.Total < 0) return Bad("total must not be negative");
            if (r.Payments == null || r.Payments.Count == 0) return Bad("payments is required");
            foreach (var p in r.Payments)
            {
                if (string.IsNullOrWhiteSpace(p.Type) || !PaymentTypes.Contains(p.Type.Trim()))
                    return Bad("payments[].type must be cash, card, bonus, other or credit");
                if (p.Amount < 0) return Bad("payments[].amount must not be negative");
            }
            if (r.Items != null && r.Items.Any(i => i.Amount < 0 || i.Quantity < 0))
                return Bad("items[] amounts must not be negative");
            if (Math.Abs(r.Payments.Sum(p => p.Amount) - r.Total) > 0.01m)
                return PosApiResult<PosOrderCloseResponse>.Fail(400, PosApiErrors.AmountMismatch,
                    $"Sum of payments {Fmt(r.Payments.Sum(p => p.Amount))} differs from total {Fmt(r.Total)}");
            return null;
        }

        /// <summary>POS sifarişi → mövcud sifariş emalı event-i. Bonus ödənişi Credential-lı payment → balansdan çıxılır, qazanc bazasına düşmür.</summary>
        public static IikoOrderEventRequest BuildOrderEvent(PosOrderCloseRequest r, LoyaltyCard card, string versionOrderId, bool isReturn)
        {
            var evt = new IikoOrderEventRequest
            {
                SourcePrefix = Source,
                EventType = isReturn ? "OrderReturned" : "OrderClosed",
                OrderId = versionOrderId,
                OrderNumber = int.TryParse(r.OrderNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null,
                TotalSum = r.Total,
                FullSum = r.Total + (r.Items?.Sum(i => Math.Max(0m, i.Discount)) ?? 0m),
                CustomerCardNumber = card.CardNumber
            };
            if (isReturn) return evt;

            foreach (var i in r.Items ?? new List<PosOrderItemDto>())
            {
                evt.Items.Add(new IikoOrderItem
                {
                    ProductId = i.Sku?.Trim() ?? "",
                    ProductNumber = i.Sku?.Trim(),
                    ProductName = i.Name,
                    CategoryId = string.IsNullOrWhiteSpace(i.CategoryCode) ? i.GroupCode?.Trim() : i.CategoryCode.Trim(),
                    CategoryName = i.GroupCode?.Trim(),
                    Price = i.Price,
                    Amount = i.Quantity,
                    Sum = i.Amount
                });
            }
            foreach (var p in r.Payments ?? new List<PosPaymentDto>())
            {
                if (p.Amount == 0m) continue;
                bool bonus = IsBonus(p);
                evt.Payments.Add(new IikoOrderPayment
                {
                    PaymentTypeId = p.Code?.Trim(),
                    PaymentTypeName = string.IsNullOrWhiteSpace(p.Name) ? (bonus ? "Walvero" : p.Type?.Trim()) : p.Name.Trim(),
                    Sum = p.Amount,
                    Credential = bonus ? card.CardNumber : null,
                    // Veresiye: sifarişin bu hissəsinə bonus düşmür
                    ExcludeFromEarn = IsCredit(p)
                });
            }
            return evt;
        }

        private static PosOrderCloseResponse CloseResponse(string status, string orderId, int cardId, PosOrderMarker? m, decimal balanceAfter)
        {
            decimal earned = (m?.EarnedValue ?? 0m) + (m?.WelcomeBonus ?? 0m);
            decimal spent = m?.WalletRedeem ?? 0m;
            int stamps = m?.EarnedSteps ?? 0;
            string receipt = earned > 0m
                ? $"Walvero: +{Fmt(earned)} AZN, balance {Fmt(balanceAfter)} AZN"
                : $"Walvero balance: {Fmt(balanceAfter)} AZN";
            if (stamps > 0) receipt += $", +{stamps} stamps";
            return new PosOrderCloseResponse
            {
                Status = status,
                OrderId = orderId,
                CardId = cardId.ToString(CultureInfo.InvariantCulture),
                Spent = spent,
                Earned = earned,
                StampsEarned = stamps,
                BalanceAfter = balanceAfter,
                ReceiptMessage = Truncate(receipt, 255)
            };
        }

        private static PosOtpVerifyResponse ToVerifyResponse(PosBonusOtp otp) => new()
        {
            Verified = true,
            AuthorizationId = otp.AuthorizationId!,
            CardId = otp.LoyaltyCardId.ToString(CultureInfo.InvariantCulture),
            OrderId = otp.OrderId,
            AuthorizedAmount = otp.Amount,
            ExpiresAt = ToBaku(otp.AuthorizationExpiresUtc ?? DateTime.UtcNow)
        };

        public static string HashCode(string orderId, string code)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"walvero-pos-otp|{orderId}|{code}"));
            return Convert.ToHexString(bytes);
        }

        private static bool HashEquals(string a, string b) =>
            a.Length == b.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

        private static string NewAuthorizationId() => "A-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

        /// <summary>"+994501234566" → "+994 50 ***-**-66".</summary>
        public static string? MaskPhone(string? e164)
        {
            if (string.IsNullOrEmpty(e164)) return null;
            var d = new string(e164.Where(char.IsDigit).ToArray());
            if (d.StartsWith("994") && d.Length == 12)
                return $"+994 {d.Substring(3, 2)} ***-**-{d[^2..]}";
            return d.Length > 4 ? $"+{new string('*', d.Length - 2)}{d[^2..]}" : "***";
        }

        private static DateTimeOffset ToBaku(DateTime utc) =>
            new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(TimeSpan.FromHours(4));

        private static string Fmt(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

        private static string? Ascii(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var map = new Dictionary<char, string>
            {
                ['ə'] = "e", ['Ə'] = "E", ['ı'] = "i", ['İ'] = "I", ['ö'] = "o", ['Ö'] = "O", ['ü'] = "u", ['Ü'] = "U",
                ['ş'] = "s", ['Ş'] = "S", ['ç'] = "c", ['Ç'] = "C", ['ğ'] = "g", ['Ğ'] = "G"
            };
            var sb = new StringBuilder();
            foreach (var ch in s.Trim())
                sb.Append(map.TryGetValue(ch, out var r) ? r : ch < 128 ? ch.ToString() : "");
            var result = sb.ToString().Trim();
            return result.Length == 0 ? null : Truncate(result, 30);
        }
    }
}
