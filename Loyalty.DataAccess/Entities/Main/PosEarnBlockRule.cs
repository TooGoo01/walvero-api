using Loyalty.DataAccess.Abstractions;
using Loyalty.DataAccess.Entities.Base;

namespace Loyalty.DataAccess.Entities.Main
{
    public enum PosEarnBlockKind : byte
    {
        /// <summary>Ödəniş növü (faktura, imzalı qəbz və s.).</summary>
        PaymentType = 1,
        /// <summary>Endirim növü (əməkdaş kartı endirimi və s.).</summary>
        DiscountType = 2
    }

    /// <summary>
    /// Bonussuz sifariş qaydası: sifarişdə bu ödəniş və ya endirim növü varsa, bütün sifariş üzrə nə cashback,
    /// nə möhür, nə də ilk sifariş bonusu yazılır. İnteqrasiya səviyyəsindədir (bütün proqramlara aiddir).
    /// </summary>
    public class PosEarnBlockRule : EntityBase, IEntity
    {
        public int TenantIntegrationId { get; set; }
        public PosEarnBlockKind Kind { get; set; }
        /// <summary>Kassadakı identifikator (PaymentTypeId / DiscountTypeId). Boşdursa uyğunluq ada görədir.</summary>
        public string ExternalId { get; set; } = string.Empty;
        public string? Name { get; set; }

        public TenantIntegration TenantIntegration { get; set; } = null!;
    }

    /// <summary>
    /// POS sifarişlərində görünmüş ödəniş növü — super admin bonussuz ödəniş növünü GUID yazmadan bu siyahıdan seçir.
    /// </summary>
    public class PosObservedPaymentType : EntityBase, IEntity
    {
        public int TenantIntegrationId { get; set; }
        public string PaymentTypeId { get; set; } = string.Empty;
        public string? Name { get; set; }
        public DateTime FirstSeenAtUtc { get; set; }
        public DateTime LastSeenAtUtc { get; set; }

        public TenantIntegration TenantIntegration { get; set; } = null!;
    }
}
