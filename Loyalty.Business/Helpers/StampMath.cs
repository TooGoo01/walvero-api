using Loyalty.DataAccess.Entities.Main;

namespace Loyalty.Business.Helpers
{
    /// <summary>
    /// "Cashback + Möhür" kartında möhür sayğacı (CurrentSteps / CompletedCycles). Pul balansına (CurrentPoints)
    /// toxunmur — adi möhür kartından fərqi budur (orada CurrentPoints möhür cəmini güzgüləyir, bax BalanceMath).
    /// </summary>
    public static class StampMath
    {
        /// <summary>Kartdakı bütün möhürlər: tamamlanmış dövrlər + cari addım.</summary>
        public static int Total(LoyaltyCard card, int totalStepsPerCycle)
            => Math.Max(0, card.CompletedCycles) * Math.Max(1, totalStepsPerCycle) + Math.Max(0, card.CurrentSteps);

        /// <summary>Möhür əlavə edir (mənfi dəyər geri alır). Cəm 0-dan aşağı düşmür; dövrlər yenidən hesablanır.</summary>
        public static void Add(LoyaltyCard card, int totalStepsPerCycle, int steps)
        {
            int max = Math.Max(1, totalStepsPerCycle);
            int total = Math.Max(0, Total(card, max) + steps);
            card.CompletedCycles = total / max;
            card.CurrentSteps = total % max;
        }

        /// <summary>Hədiyyə verilir: tam dövrlər silinir. Qaytarır: faktiki silinən dövr sayı (kartda olandan çox olmur).</summary>
        public static int ConsumeCycles(LoyaltyCard card, int count)
        {
            int consumed = Math.Min(Math.Max(0, card.CompletedCycles), Math.Max(0, count));
            card.CompletedCycles -= consumed;
            return consumed;
        }
    }
}
