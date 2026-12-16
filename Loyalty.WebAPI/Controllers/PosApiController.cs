using System.Diagnostics;
using Loyalty.Business.Models.PosApi;
using Loyalty.Business.Models.TenantIntegration;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.Business.Services.Implementations.Main;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Loyalty.WebAPI.Controllers
{
    /// <summary>
    /// Walvero POS Loyalty API v1 — r_keeper/1C tipli kassalar üçün JSON API.
    /// Auth: <c>X-Api-Key</c> header = tenant inteqrasiyasının wallet token-i (Source "pos_api", DB-də yalnız hash).
    /// Xətalar: HTTP status + <c>{ "error": { "code", "message" } }</c>.
    /// [ApiController] qəsdən yoxdur: avtomatik 400 ProblemDetails əvəzinə səhv JSON da {error} formatında qayıdır (Run → ModelState).
    /// </summary>
    [Route("api/pos/v1")]
    [AllowAnonymous]
    [RequestSizeLimit(1_000_000)]
    public class PosApiController : ControllerBase
    {
        private const string ApiKeyHeader = "X-Api-Key";

        private readonly ITenantIntegrationResolver _resolver;
        private readonly ITenantStatusGuard _tenantStatusGuard;
        private readonly IPosApiService _service;
        private readonly ILogger<PosApiController> _logger;

        public PosApiController(
            ITenantIntegrationResolver resolver,
            ITenantStatusGuard tenantStatusGuard,
            IPosApiService service,
            ILogger<PosApiController> logger)
        {
            _resolver = resolver;
            _tenantStatusGuard = tenantStatusGuard;
            _service = service;
            _logger = logger;
        }

        [HttpGet("ping")]
        public Task<IActionResult> Ping(CancellationToken ct) =>
            Run("ping", ct, ctx => Task.FromResult(PosApiResult<object>.Ok(new { success = true, merchantId = ctx.TenantId.ToString() })));

        [HttpPost("cards/lookup")]
        public Task<IActionResult> Lookup([FromBody] PosCardLookupRequest request, CancellationToken ct) =>
            Run("cards/lookup", ct, ctx => _service.LookupCardAsync(ctx, request, ct));

        [HttpPost("orders/validate")]
        public Task<IActionResult> Validate([FromBody] PosOrderValidateRequest request, CancellationToken ct) =>
            Run("orders/validate", ct, ctx => _service.ValidateOrderAsync(ctx, request, ct));

        [HttpPost("bonus/otp/send")]
        public Task<IActionResult> SendOtp([FromBody] PosOtpSendRequest request, CancellationToken ct) =>
            Run("bonus/otp/send", ct, ctx => _service.SendOtpAsync(ctx, request, ct));

        [HttpPost("bonus/otp/verify")]
        public Task<IActionResult> VerifyOtp([FromBody] PosOtpVerifyRequest request, CancellationToken ct) =>
            Run("bonus/otp/verify", ct, ctx => _service.VerifyOtpAsync(ctx, request, ct));

        [HttpPost("orders/close")]
        public Task<IActionResult> Close([FromBody] PosOrderCloseRequest request, CancellationToken ct) =>
            Run("orders/close", ct, ctx => _service.CloseOrderAsync(ctx, request, ct));

        [HttpPost("orders/refund")]
        public Task<IActionResult> Refund([FromBody] PosOrderRefundRequest request, CancellationToken ct) =>
            Run("orders/refund", ct, ctx => _service.RefundOrderAsync(ctx, request, ct));

        [HttpGet("orders/{orderId}")]
        public Task<IActionResult> GetOrder(string orderId, CancellationToken ct) =>
            Run("orders/get", ct, ctx => _service.GetOrderAsync(ctx, orderId, ct));

        private async Task<IActionResult> Run<T>(string op, CancellationToken ct, Func<WalletWebhookResolvedContext, Task<PosApiResult<T>>> action)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (!ModelState.IsValid)
                    return Error(400, PosApiErrors.InvalidRequest, "Malformed JSON body");

                var key = Request.Headers[ApiKeyHeader].ToString().Trim();
                if (key.Length == 0)
                    return Error(401, PosApiErrors.InvalidApiKey, "X-Api-Key header is missing");

                var ctx = await _resolver.ResolveByWalletTokenAsync(key, ct);
                if (ctx == null || !string.Equals(ctx.Source, PosApiService.Source, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("pos_api {Op}: invalid api key. Source={Source}", op, ctx?.Source);
                    return Error(401, PosApiErrors.InvalidApiKey, "API key is wrong or revoked");
                }
                if (!await _tenantStatusGuard.IsActiveAsync(ctx.TenantId, ct))
                    return Error(403, PosApiErrors.MerchantInactive, "Walvero account of this restaurant is suspended");

                var result = await action(ctx);
                _logger.LogInformation("pos_api {Op} DONE. TenantId={TenantId} Status={Status} Error={Error} ElapsedMs={Elapsed}",
                    op, ctx.TenantId, result.HttpStatus, result.ErrorCode, sw.ElapsedMilliseconds);

                if (result.IsSuccess)
                    return Ok(result.Value);

                if (result.RetryAfterSeconds is > 0)
                    Response.Headers["Retry-After"] = result.RetryAfterSeconds.Value.ToString();
                return Error(result.HttpStatus, result.ErrorCode!, result.ErrorMessage ?? result.ErrorCode!, result.AttemptsLeft);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "pos_api {Op} unhandled error. ElapsedMs={Elapsed}", op, sw.ElapsedMilliseconds);
                return Error(500, PosApiErrors.ServerError, "Walvero-side error; retry with the same orderId");
            }
        }

        private ObjectResult Error(int status, string code, string message, int? attemptsLeft = null)
        {
            object error = attemptsLeft.HasValue
                ? new { code, message, attemptsLeft = attemptsLeft.Value }
                : new { code, message };
            return StatusCode(status, new { error });
        }
    }
}
