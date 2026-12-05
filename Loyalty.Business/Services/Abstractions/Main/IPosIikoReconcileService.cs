namespace Loyalty.Business.Services.Abstractions.Main
{
    /// <summary>
    /// Kassa (iiko) loyalty tranzaksiyaları ↔ Walvero sifariş markerləri tutuşdurması.
    /// Plugin-in Walvero-ya göndərmədiyi (timeout, şəbəkə) sifarişləri tapır və istəyə görə yenidən emal edir.
    /// </summary>
    public interface IPosIikoReconcileService
    {
        /// <summary>Read-only hesabat. Müştərilər (mapping-i olanlar) skip/take ilə səhifələnir — hər müştəri üçün kassaya sorğu gedir.</summary>
        Task<Results.ServiceResult<IikoReconcileReportDto>> ReconcileAsync(
            int tenantId, DateTime from, DateTime to, int skip, int take, bool onlyMissing,
            int? customerId = null, bool withBalances = false, CancellationToken ct = default);

        /// <summary>
        /// Seçilmiş Walvero müştərilərinin itən sifarişlərini kassadan yenidən oxuyub adi iiko emal job-una göndərir.
        /// dryRun=true → heç nə yazılmır, yalnız nə ediləcəyi qaytarılır. Emal idempotentdir (PosOrderMarker).
        /// </summary>
        Task<Results.ServiceResult<IikoReconcileReplayResultDto>> ReplayAsync(
            int tenantId, IikoReconcileReplayDto dto, CancellationToken ct = default);
    }

    public class IikoReconcileReportDto
    {
        public int TenantId { get; set; }
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public int TotalCustomers { get; set; }
        public int Skip { get; set; }
        public int Take { get; set; }
        public int CustomersScanned { get; set; }
        public int CustomersFailed { get; set; }
        public int IikoOrders { get; set; }
        public int Matched { get; set; }
        public int Missing { get; set; }
        public decimal MissingIikoEarn { get; set; }
        public List<IikoReconcileTerminalStatDto> ByTerminal { get; set; } = new();
        public List<IikoReconcileOrderDto> Orders { get; set; } = new();
        /// <summary>Sifarişə bağlı olmayan kassa tranzaksiyaları (əl ilə topup/chargeoff, kampaniya, idxal).</summary>
        public List<IikoReconcileNonOrderTxDto> NonOrderTransactions { get; set; } = new();
        /// <summary>Uyğun gələn, amma kassa ilə Walvero bonusu fərqli olan sifarişlərin sayı (|fərq| ≥ 0.01).</summary>
        public int EarnMismatch { get; set; }
        public decimal EarnDiffTotal { get; set; }
        /// <summary>withBalances=true və ya customerId verildikdə: müştəri üzrə balans xülasəsi.</summary>
        public List<IikoReconcileCustomerDto> Customers { get; set; } = new();
        /// <summary>
        /// Walvero-da emal olunub, amma kassanın loyalty tarixçəsində olmayan sifarişlər —
        /// kassa sifarişi qonağa bağlayıb, iiko loyalty isə bonus yazmayıb.
        /// </summary>
        public List<IikoReconcileWalveroOnlyDto> WalveroOnlyOrders { get; set; } = new();
        public int WalveroOnly { get; set; }
        public decimal WalveroOnlyEarn { get; set; }
        public List<string> Errors { get; set; } = new();
        /// <summary>Kassanın ilk xam tranzaksiya JSON-u — sahə adlarını yoxlamaq üçün (yalnız skip=0).</summary>
        public string? SampleRaw { get; set; }
    }

    public class IikoReconcileTerminalStatDto
    {
        public string? TerminalGroupId { get; set; }
        public string? BranchName { get; set; }
        public int IikoOrders { get; set; }
        public int Missing { get; set; }
    }

    public class IikoReconcileOrderDto
    {
        public string OrderId { get; set; } = string.Empty;
        public int? OrderNumber { get; set; }
        public string? When { get; set; }
        public string? TerminalGroupId { get; set; }
        public string? BranchName { get; set; }
        public int CustomerId { get; set; }
        public string? CustomerName { get; set; }
        public string IikoCustomerId { get; set; } = string.Empty;
        public decimal OrderSum { get; set; }
        /// <summary>Kassanın bu sifarişdən yazdığı müsbət cəm (cashback).</summary>
        public decimal IikoEarn { get; set; }
        public decimal IikoRedeem { get; set; }
        public List<string> Types { get; set; } = new();
        public bool Matched { get; set; }
        public decimal? WalveroEarn { get; set; }
        public decimal? WalveroRedeem { get; set; }
        /// <summary>Kassa bonusu − Walvero bonusu (yalnız uyğun gələn sifarişlərdə).</summary>
        public decimal? EarnDiff { get; set; }
    }

    public class IikoReconcileWalveroOnlyDto
    {
        public string OrderId { get; set; } = string.Empty;
        public string? OrderNumber { get; set; }
        public DateTime RegDate { get; set; }
        public int CustomerId { get; set; }
        public string? CustomerName { get; set; }
        public int? BranchId { get; set; }
        public decimal TotalSum { get; set; }
        public decimal WalveroEarn { get; set; }
    }

    public class IikoReconcileNonOrderTxDto
    {
        public int CustomerId { get; set; }
        public string? CustomerName { get; set; }
        public string? When { get; set; }
        public decimal Sum { get; set; }
        public string? Type { get; set; }
        public string? Comment { get; set; }
    }

    public class IikoReconcileCustomerDto
    {
        public int CustomerId { get; set; }
        public string? Name { get; set; }
        public string IikoCustomerId { get; set; } = string.Empty;
        public decimal? IikoBalance { get; set; }
        public decimal? WalveroBalance { get; set; }
        /// <summary>Walvero − kassa.</summary>
        public decimal? Diff { get; set; }
        public int MissingOrders { get; set; }
        public decimal MissingIikoEarn { get; set; }
        public decimal MissingIikoRedeem { get; set; }
        public decimal MatchedEarnDiff { get; set; }
        public decimal NonOrderSum { get; set; }
        public int WalveroOnlyOrders { get; set; }
        public decimal WalveroOnlyEarn { get; set; }
        public string? Note { get; set; }
    }

    public class IikoReconcileReplayDto
    {
        public DateTime From { get; set; }
        public DateTime To { get; set; }
        public List<int> CustomerIds { get; set; } = new();
        /// <summary>Boşdursa həmin müştərilərin bütün itən sifarişləri.</summary>
        public List<string>? OrderIds { get; set; }
        public bool DryRun { get; set; } = true;
    }

    public class IikoReconcileReplayResultDto
    {
        public bool DryRun { get; set; }
        public int Enqueued { get; set; }
        public List<IikoReconcileOrderDto> Orders { get; set; } = new();
        public List<string> JobIds { get; set; } = new();
        public List<string> Errors { get; set; } = new();
    }
}
