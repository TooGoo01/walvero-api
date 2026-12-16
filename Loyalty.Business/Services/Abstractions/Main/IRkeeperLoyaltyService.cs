using Loyalty.Business.Models.TenantIntegration;

namespace Loyalty.Business.Services.Abstractions.Main
{
    /// <summary>
    /// r_keeper 7 FarCards HTTP (ExtDllHTTP.dll) — Walvero kart serveri kimi.
    /// Kassa sinxron çağırır: kart skanında GetCardInfoEx, çek bağlananda / ləğvində TransactionsEx.
    /// Hər iki metod hazır FarCards XML cavabı qaytarır.
    /// </summary>
    public interface IRkeeperLoyaltyService
    {
        Task<string> GetCardInfoAsync(WalletWebhookResolvedContext context, string requestXml, CancellationToken ct = default);

        Task<string> ProcessTransactionsAsync(WalletWebhookResolvedContext context, string requestXml, CancellationToken ct = default);

        /// <summary>
        /// Kassa identifikatoru → tenant-ın aktiv kartı: Account (LoyaltyCard.Id) → kart nömrəsi/barkod → WalveroId → telefon → son N rəqəm.
        /// POS Loyalty API (pos_api) da eyni axtarışı işlədir.
        /// </summary>
        Task<Loyalty.DataAccess.Entities.Main.LoyaltyCard?> FindActiveCardAsync(WalletWebhookResolvedContext context, string code, long account, CancellationToken ct = default);
    }
}
