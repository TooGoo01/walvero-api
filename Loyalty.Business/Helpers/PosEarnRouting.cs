using Loyalty.DataAccess.Entities.Main;
using Loyalty.DataAccess.Enums;

namespace Loyalty.Business.Helpers
{
    /// <summary>
    /// POS (iiko / Monyo) qazanc qərarları — kartın proqramına görə (DB-siz, test olunur).
    /// </summary>
    public static class PosEarnRouting
    {
        /// <summary>
        /// Kartın proqramına aid məhsul qaydaları (açar = ExternalProductId): proqram-spesifik qayda ümumidən
        /// (LoyaltyProgramId null) üstündür; başqa proqramın qaydası düşür. Dublikat açar atmır.
        /// </summary>
        public static Dictionary<string, PosProductEarnRule> RulesForProgram(IEnumerable<PosProductEarnRule> rules, int programId)
            => rules
                .Where(r => !string.IsNullOrWhiteSpace(r.ExternalProductId)
                            && (r.LoyaltyProgramId == null || r.LoyaltyProgramId == programId))
                .GroupBy(r => r.ExternalProductId.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(r => r.LoyaltyProgramId.HasValue).ThenByDescending(r => r.Id).First(),
                    StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Kartın proqramına aid qaydalar (məhsul / qrup / kateqoriya): eyni (Kind, ExternalProductId) üçün proqram-spesifik
        /// qayda ümumidən üstündür, sonra ən yeni; başqa proqramın qaydası düşür.
        /// </summary>
        public static List<PosProductEarnRule> SelectForProgram(IEnumerable<PosProductEarnRule> rules, int programId)
            => rules
                .Where(r => !string.IsNullOrWhiteSpace(r.ExternalProductId)
                            && (r.LoyaltyProgramId == null || r.LoyaltyProgramId == programId))
                .GroupBy(r => (r.Kind, Id: r.ExternalProductId.Trim().ToLowerInvariant()))
                .Select(g => g.OrderByDescending(r => r.LoyaltyProgramId.HasValue).ThenByDescending(r => r.Id).First())
                .ToList();

        /// <summary>OrderClosed-da Walvero qazancı hesablasınmı (PosMirror-da iiko hesablayır).</summary>
        public static bool ComputeOrderEarn(PosEarnSource source) => source != PosEarnSource.PosMirror;

        /// <summary>OrderClosed-da iiko cüzdan ödənişi balansdan çıxılsınmı (PosMirror-da güzgü gətirir — ikiqat çıxılmasın).</summary>
        public static bool ApplyOrderWalletPayment(PosEarnSource source) => source != PosEarnSource.PosMirror;

        /// <summary>iiko cüzdan güzgüsü (iiko_webhook) kart balansını yazsınmı (WalveroRules-da yox — yalnız marker).</summary>
        public static bool MirrorWritesBalance(PosEarnSource source) => source != PosEarnSource.WalveroRules;

        /// <summary>OrderClosed qazancından sonra yeni balans iiko cüzdanına göndərilsinmi (yalnız WalveroRules).</summary>
        public static bool PushBalanceAfterOrderEarn(PosEarnSource source) => source == PosEarnSource.WalveroRules;

        /// <summary>
        /// OrderClosed-da verilən ilk sifariş (xoş gəldin) bonusundan sonra balans iiko cüzdanına göndərilsinmi.
        /// Legacy-də yox: kassa həmin sifarişə öz bonusunu (ilk sifariş kampaniyası daxil) özü yazır, push ikiqat yaradır (pims 2026-12).
        /// </summary>
        public static bool PushWelcomeBonusToPos(PosEarnSource source) => source != PosEarnSource.Legacy;

        /// <summary>
        /// Möhür proqramında heç bir məhsul qaydası uyğun gəlmədikdə sifariş başına möhür (LoyaltyProgram.StepsPerOrder).
        /// </summary>
        public static int StepsForOrder(int? stepsPerOrder, bool anyRuleMatched, CardTemplateType effectiveType)
            => !anyRuleMatched && effectiveType == CardTemplateType.ProgressBased && stepsPerOrder is > 0
                ? stepsPerOrder.Value
                : 0;

        /// <summary>
        /// Məhsul qaydası uyğun gəlmədikdə məbləğ əsaslı fallback (tier % / PointsPerCurrency) işləsinmi.
        /// Möhür (ProgressBased) kartında yox: manat→möhür çevrilməsi mənasızdır (22.80 ₼ → 22 möhür);
        /// sifariş başına möhür lazımdırsa StepsPerOrder istifadə olunur.
        /// </summary>
        public static bool AllowAmountFallback(CardTemplateType effectiveType)
            => effectiveType != CardTemplateType.ProgressBased;
    }
}
