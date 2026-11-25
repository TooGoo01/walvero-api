using Loyalty.Business.Results;
using Loyalty.DataAccess.Entities.Main;

namespace Loyalty.Business.Services.Abstractions.Main
{
    /// <summary>
    /// Super admin: bonussuz sifariş qaydaları (ödəniş növü / endirim növü) + sifarişlərdə görünmüş ödəniş növləri.
    /// </summary>
    public interface IPosEarnBlockRuleService
    {
        Task<ServiceResult<PosEarnBlockRulesDto>> GetAsync(int tenantIntegrationId, CancellationToken ct = default);
        Task<ServiceResult<PosEarnBlockRuleDto>> AddAsync(int tenantIntegrationId, PosEarnBlockRuleCreateDto dto, int userId, CancellationToken ct = default);
        Task<ServiceResult<bool>> DeleteAsync(int tenantIntegrationId, int id, CancellationToken ct = default);

        /// <summary>Sifarişdəki ödəniş növlərini (PaymentTypeId + ad) seçim siyahısı üçün yazır. Xəta atmır.</summary>
        Task RecordPaymentsAsync(int tenantIntegrationId, IReadOnlyList<IikoOrderPayment> payments, CancellationToken ct = default);
    }

    public class PosEarnBlockRuleDto
    {
        public int Id { get; set; }
        public PosEarnBlockKind Kind { get; set; }
        public string ExternalId { get; set; } = string.Empty;
        public string? Name { get; set; }
        public DateTime RegDate { get; set; }
    }

    public class PosEarnBlockRuleCreateDto
    {
        public PosEarnBlockKind Kind { get; set; }
        /// <summary>Kassadakı identifikator. Boşdursa uyğunluq ada görədir (Name məcburidir).</summary>
        public string? ExternalId { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>Sifarişlərdə görünmüş növ (seçim üçün).</summary>
    public class PosObservedTypeDto
    {
        public string Id { get; set; } = string.Empty;
        public string? Name { get; set; }
        public DateTime LastSeenAtUtc { get; set; }
    }

    public class PosEarnBlockRulesDto
    {
        public List<PosEarnBlockRuleDto> Rules { get; set; } = new();
        public List<PosObservedTypeDto> ObservedPaymentTypes { get; set; } = new();
        public List<PosObservedTypeDto> ObservedDiscountTypes { get; set; } = new();
    }
}
