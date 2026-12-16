using Loyalty.DataAccess.Abstractions;
using Loyalty.DataAccess.Entities.Base;

namespace Loyalty.DataAccess.Entities.Main
{
    public enum PosBonusOtpStatus
    {
        /// <summary>Kod göndərilib, kassir hələ daxil etməyib.</summary>
        Pending = 0,
        /// <summary>Kod düzgün daxil edilib — AuthorizationId verilib.</summary>
        Verified = 1,
        /// <summary>Yeni kod göndərildi / məbləğ dəyişdi — bu sorğu etibarsızdır.</summary>
        Cancelled = 2,
        /// <summary>5 səhv cəhd.</summary>
        Locked = 3
    }

    /// <summary>
    /// POS Loyalty API v1 — bonusla ödənişin OTP təsdiqi. Kassa /bonus/otp/send → qonağa SMS+push,
    /// /bonus/otp/verify → AuthorizationId, /orders/close bonus sətrində AuthorizationId.
    /// Balans rezerv (hold) olunmur: close balansı yenidən yoxlayır.
    /// </summary>
    public class PosBonusOtp : EntityBase, IEntity
    {
        public int TenantId { get; set; }
        public int TenantIntegrationId { get; set; }
        public int LoyaltyCardId { get; set; }
        public int? BranchId { get; set; }

        /// <summary>Kassanın orderId-si (inteqrasiya daxilində unikal) — avtorizasiya bu sifarişə bağlıdır.</summary>
        public string OrderId { get; set; } = string.Empty;
        public decimal Amount { get; set; }

        /// <summary>SHA-256(Id-siz duz + kod) — kod açıq saxlanmır.</summary>
        public string CodeHash { get; set; } = string.Empty;
        public DateTime CodeExpiresUtc { get; set; }
        public int FailedAttempts { get; set; }
        public DateTime LastSentUtc { get; set; }
        public string? SentTo { get; set; }

        public PosBonusOtpStatus Status { get; set; } = PosBonusOtpStatus.Pending;

        public string? AuthorizationId { get; set; }
        public DateTime? AuthorizationExpiresUtc { get; set; }
        /// <summary>İlk uğurlu /orders/close vaxtı. Eyni orderId-nin təkrar/yenidən bağlanması müddətdən asılı olmayaraq qəbul olunur.</summary>
        public DateTime? UsedUtc { get; set; }
    }
}
