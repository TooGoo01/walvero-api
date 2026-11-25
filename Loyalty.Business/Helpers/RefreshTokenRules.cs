using Loyalty.DataAccess.Entities.Users;

namespace Loyalty.Business.Helpers
{
    public enum RefreshDecision
    {
        /// <summary>Token aktivdir: revoke et, yenisini ver (adi rotasiya).</summary>
        Rotate,

        /// <summary>
        /// Token artıq əvəz olunub, amma client yeni tokeni heç vaxt işlətməyib — yəni rotasiyanın cavabı
        /// ona çatmayıb. Eyni varis tokeni yenidən ver.
        /// </summary>
        ReuseSuccessor,

        /// <summary>Token etibarsızdır — client yenidən daxil olmalıdır.</summary>
        Reject
    }

    /// <summary>
    /// Refresh token qərarı. Rotasiya bir dəfəlik olanda cavab yolda itsə (timeout, deploy zamanı restart,
    /// app-da iki paralel refresh) client köhnə tokenlə qalır və hesabdan çıxarılırdı. Burada köhnə token,
    /// varisi istifadə olunana qədər, varisi yenidən almaq üçün keçərli sayılır. Pure, test olunur.
    /// </summary>
    public static class RefreshTokenRules
    {
        /// <summary>Rotasiya zamanı köhnə tokenə yazılan revoke səbəbi.</summary>
        public const string ReplacedReason = "Replaced by new token";

        /// <param name="presented">Client-in göndərdiyi token (DB-də tapılmayıbsa null).</param>
        /// <param name="successor">
        /// <paramref name="presented"/>-i əvəz edən, hələ revoke olunmamış token (yoxdursa null).
        /// Yalnız <see cref="NeedsSuccessor"/> true olanda axtarmaq kifayətdir.
        /// </param>
        public static RefreshDecision Decide(RefreshToken? presented, RefreshToken? successor, DateTime utcNow)
        {
            if (presented is null) return RefreshDecision.Reject;

            // Öz müddəti bitmiş token heç bir halda işləmir (30 günlük sessiya həddi).
            if (utcNow >= presented.ExpiresAt) return RefreshDecision.Reject;

            if (presented.RevokedAt is null) return RefreshDecision.Rotate;

            // Yalnız rotasiya ilə əvəz olunmuş token yenidən istifadə oluna bilər; şifrə sıfırlanması
            // və ya başqa səbəblə revoke olunmuş token qəti etibarsızdır.
            if (!NeedsSuccessor(presented)) return RefreshDecision.Reject;

            // Varis revoke olunubsa client onu artıq işlədib (və ya o da ləğv edilib) — köhnə tokeni
            // indi göndərən qanuni client deyil.
            if (successor is null || successor.RevokedAt is not null || utcNow >= successor.ExpiresAt)
                return RefreshDecision.Reject;

            return RefreshDecision.ReuseSuccessor;
        }

        /// <summary>Token rotasiya ilə əvəz olunub — varisi axtarmağa dəyər.</summary>
        public static bool NeedsSuccessor(RefreshToken presented)
            => presented.RevokedAt is not null
               && string.Equals(presented.ReasonRevoked, ReplacedReason, StringComparison.Ordinal);
    }
}
