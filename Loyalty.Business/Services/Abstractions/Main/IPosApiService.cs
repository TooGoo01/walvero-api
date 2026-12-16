using Loyalty.Business.Models.PosApi;
using Loyalty.Business.Models.TenantIntegration;

namespace Loyalty.Business.Services.Abstractions.Main
{
    /// <summary>
    /// Walvero POS Loyalty API v1 (JSON, X-Api-Key) — r_keeper/1C tipli kassalar üçün ümumi inteqrasiya.
    /// Sifariş emalı mövcud POS axınından keçir (ProcessIikoOrderEventAsync, SourcePrefix "pos_api").
    /// Bonusla ödəniş OTP ilə təsdiqlənə bilər (branch.RequireOtpConfirm ?? tenant.RequireConfirmation).
    /// </summary>
    public interface IPosApiService
    {
        Task<PosApiResult<PosCardLookupResponse>> LookupCardAsync(WalletWebhookResolvedContext ctx, PosCardLookupRequest request, CancellationToken ct = default);
        Task<PosApiResult<PosOrderValidateResponse>> ValidateOrderAsync(WalletWebhookResolvedContext ctx, PosOrderValidateRequest request, CancellationToken ct = default);
        Task<PosApiResult<PosOtpSendResponse>> SendOtpAsync(WalletWebhookResolvedContext ctx, PosOtpSendRequest request, CancellationToken ct = default);
        Task<PosApiResult<PosOtpVerifyResponse>> VerifyOtpAsync(WalletWebhookResolvedContext ctx, PosOtpVerifyRequest request, CancellationToken ct = default);
        Task<PosApiResult<PosOrderCloseResponse>> CloseOrderAsync(WalletWebhookResolvedContext ctx, PosOrderCloseRequest request, CancellationToken ct = default);
        Task<PosApiResult<PosOrderRefundResponse>> RefundOrderAsync(WalletWebhookResolvedContext ctx, PosOrderRefundRequest request, CancellationToken ct = default);
        Task<PosApiResult<PosOrderStatusResponse>> GetOrderAsync(WalletWebhookResolvedContext ctx, string orderId, CancellationToken ct = default);
    }
}
