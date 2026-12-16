using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Entities.Main;

namespace Loyalty.Business.Helpers
{
    /// <summary>
    /// Kassa ödəniş növləri üzrə qaydalar. Compliment (pulsuz, müəssisə hesabına) ilə ödənən hissə
    /// cashback/xal bazasına düşmür.
    /// </summary>
    public static class PosPaymentRules
    {
        private static readonly string[] ComplimentMarkers =
        {
            "compliment", "complement", "kompliment", "komplement", "комплимент"
        };

        public static bool IsCompliment(string? paymentTypeName)
        {
            if (string.IsNullOrWhiteSpace(paymentTypeName)) return false;
            var name = paymentTypeName.Trim();
            foreach (var marker in ComplimentMarkers)
                if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>Compliment ödənişlərinin cəmi. Walvero cüzdan ödənişi (Credential dolu) sayılmır.</summary>
        public static decimal ComplimentSum(IEnumerable<IikoOrderPayment>? payments)
            => (payments ?? Enumerable.Empty<IikoOrderPayment>())
                .Where(p => string.IsNullOrWhiteSpace(p.Credential) && IsCompliment(p.PaymentTypeName))
                .Sum(p => Math.Max(0m, p.Sum));

        /// <summary>
        /// Qazanc bazasından çıxan ödənişlərin cəmi: Compliment + açıq işarələnmiş (ExcludeFromEarn, məs. POS API "credit").
        /// Walvero cüzdan ödənişi (Credential dolu) burada sayılmır — o ayrıca çıxılır.
        /// </summary>
        public static decimal NonEarnSum(IEnumerable<IikoOrderPayment>? payments)
            => (payments ?? Enumerable.Empty<IikoOrderPayment>())
                .Where(p => string.IsNullOrWhiteSpace(p.Credential) && (p.ExcludeFromEarn || IsCompliment(p.PaymentTypeName)))
                .Sum(p => Math.Max(0m, p.Sum));

        /// <summary>
        /// Bonussuz sifariş qaydaları: sifarişdə qaydadakı ödəniş və ya endirim növü varsa bütün sifariş bonussuzdur
        /// (qismən ödənişdə belə — "tam nağd / kartla ödənilmiş" şərti). Qaytarır: uyğun gələn qaydanın təsviri, yoxdursa null.
        /// Uyğunluq identifikatora görədir; qaydada identifikator boşdursa ada görə (tam uyğunluq, registrsiz).
        /// Walvero cüzdan ödənişi (Credential dolu) və sıfır məbləğli ödəniş yoxlanmır.
        /// </summary>
        public static string? BlockedByRules(
            IEnumerable<IikoOrderPayment>? payments,
            IEnumerable<IikoOrderDiscount>? discounts,
            IEnumerable<PosEarnBlockRule>? rules)
        {
            var list = rules?.ToList();
            if (list == null || list.Count == 0) return null;

            foreach (var p in payments ?? Enumerable.Empty<IikoOrderPayment>())
            {
                if (!string.IsNullOrWhiteSpace(p.Credential) || p.Sum <= 0m) continue;
                var hit = list.FirstOrDefault(r => r.Kind == PosEarnBlockKind.PaymentType && Matches(r, p.PaymentTypeId, p.PaymentTypeName));
                if (hit != null) return "ödəniş növü: " + Label(hit, p.PaymentTypeName);
            }

            foreach (var d in discounts ?? Enumerable.Empty<IikoOrderDiscount>())
            {
                var hit = list.FirstOrDefault(r => r.Kind == PosEarnBlockKind.DiscountType && Matches(r, d.DiscountTypeId, d.DiscountTypeName));
                if (hit != null) return "endirim növü: " + Label(hit, d.DiscountTypeName);
            }

            return null;
        }

        private static bool Matches(PosEarnBlockRule rule, string? id, string? name)
        {
            var ruleId = (rule.ExternalId ?? "").Trim();
            if (ruleId.Length > 0)
                return string.Equals(ruleId, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
            var ruleName = NormalizeName(rule.Name);
            return ruleName.Length > 0 && ruleName == NormalizeName(name);
        }

        /// <summary>
        /// Ad müqayisəsi üçün: boşluqlar kəsilir, registr və Azərbaycan / türk "İ, I, ı" fərqi nəzərə alınmır
        /// ("İmzalı qəbz" = "imzalı qəbz" — OrdinalIgnoreCase bunları fərqli sayır).
        /// </summary>
        private static string NormalizeName(string? s)
            => (s ?? "").Trim().Replace('İ', 'i').Replace('I', 'i').Replace('ı', 'i').ToLowerInvariant();

        private static string Label(PosEarnBlockRule rule, string? seenName)
            => !string.IsNullOrWhiteSpace(rule.Name) ? rule.Name!.Trim()
                : !string.IsNullOrWhiteSpace(seenName) ? seenName!.Trim()
                : rule.ExternalId;
    }
}
