namespace Loyalty.Business.Helpers
{
    /// <summary>"Cashback + Möhür" kartında bir sifarişin bölgüsü.</summary>
    /// <param name="Steps">Yazılacaq möhür.</param>
    /// <param name="RulePoints">Məhsul qaydasının sabit xalı (PointsPerUnit) — faizin üstünə gəlir.</param>
    /// <param name="Base">Faiz bazası (CashbackBase) və istisna detalları.</param>
    public sealed record HybridEarnResult(int Steps, decimal RulePoints, EarnBaseResult Base);

    /// <summary>
    /// "Cashback + Möhür" kartı: bir sifarişdə möhür məhsullarına möhür, qalan məhsullara faiz.
    /// Bir məhsula həm möhür, həm cashback yazılmır — qaydası olan sətirlər faiz bazasından çıxır.
    /// </summary>
    public static class HybridEarn
    {
        /// <param name="ruleEarn">EarnExclusionMath.ApplyEarnRules nəticəsi (qaydalı sətirlər, möhür, sabit xal).</param>
        /// <param name="plainBase">Sətir bölgüsü olmadan hesablanmış baza (yalnız bonussuz məhsullar çıxılıb).</param>
        /// <param name="welcomeReplacesStamps">
        /// İlk sifariş faiz bonusu bu sifarişdə veriləcək: möhür yazılmır, bonus bütün uyğun məhsullara
        /// (möhür məhsulları daxil) hesablanır; möhürlər növbəti alışdan başlayır.
        /// </param>
        public static HybridEarnResult Split(
            IReadOnlyList<EarnLine> lines,
            IReadOnlyList<EarnItemDiscount> itemDiscounts,
            decimal totalSum,
            decimal nonEarnPaid,
            EarnExclusionMap map,
            StampEarnResult ruleEarn,
            EarnBaseResult plainBase,
            bool welcomeReplacesStamps)
        {
            if (welcomeReplacesStamps)
                return new HybridEarnResult(0, 0m, plainBase);

            var split = ruleEarn.RuleLines.Count > 0
                ? EarnExclusionMath.Compute(lines, itemDiscounts, totalSum, nonEarnPaid, false, map, ruleEarn.RuleLines)
                : plainBase;
            return new HybridEarnResult(ruleEarn.Steps, ruleEarn.Points, split);
        }
    }
}
