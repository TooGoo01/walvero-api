using Loyalty.Business.Results;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Context;
using Loyalty.DataAccess.Entities.Main;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Loyalty.Business.Services.Implementations.Main
{
    /// <summary>
    /// Bonussuz sifariş qaydaları: sifarişdə seçilmiş ödəniş və ya endirim növü varsa bütün sifariş üzrə qazanc yazılmır
    /// (bax PosPaymentRules.BlockedByRules). Sifariş emalı qaydaları birbaşa DB-dən oxuyur — burada yalnız idarəetmə.
    /// </summary>
    public class PosEarnBlockRuleService : IPosEarnBlockRuleService
    {
        private static readonly TimeSpan ObservedCacheTtl = TimeSpan.FromHours(12);

        private readonly LoyaltyWalletDbContext _db;
        private readonly IMemoryCache _cache;
        private readonly ILogger<PosEarnBlockRuleService> _logger;

        public PosEarnBlockRuleService(LoyaltyWalletDbContext db, IMemoryCache cache, ILogger<PosEarnBlockRuleService> logger)
        {
            _db = db;
            _cache = cache;
            _logger = logger;
        }

        public async Task<ServiceResult<PosEarnBlockRulesDto>> GetAsync(int tenantIntegrationId, CancellationToken ct = default)
        {
            var rules = await _db.PosEarnBlockRules.AsNoTracking()
                .Where(x => x.TenantIntegrationId == tenantIntegrationId && x.IsActive)
                .OrderBy(x => x.Kind).ThenBy(x => x.Name)
                .Select(x => new PosEarnBlockRuleDto { Id = x.Id, Kind = x.Kind, ExternalId = x.ExternalId, Name = x.Name, RegDate = x.RegDate })
                .ToListAsync(ct);

            var payments = await _db.PosObservedPaymentTypes.AsNoTracking()
                .Where(x => x.TenantIntegrationId == tenantIntegrationId)
                .OrderByDescending(x => x.LastSeenAtUtc)
                .Select(x => new PosObservedTypeDto { Id = x.PaymentTypeId, Name = x.Name, LastSeenAtUtc = x.LastSeenAtUtc })
                .ToListAsync(ct);

            var discounts = await _db.PosObservedDiscounts.AsNoTracking()
                .Where(x => x.TenantIntegrationId == tenantIntegrationId)
                .OrderByDescending(x => x.LastSeenAtUtc)
                .Select(x => new PosObservedTypeDto { Id = x.DiscountTypeId, Name = x.Name, LastSeenAtUtc = x.LastSeenAtUtc })
                .ToListAsync(ct);

            return ServiceResult<PosEarnBlockRulesDto>.Ok(new PosEarnBlockRulesDto
            {
                Rules = rules,
                ObservedPaymentTypes = payments,
                ObservedDiscountTypes = discounts
            });
        }

        public async Task<ServiceResult<PosEarnBlockRuleDto>> AddAsync(int tenantIntegrationId, PosEarnBlockRuleCreateDto dto, int userId, CancellationToken ct = default)
        {
            if (dto == null) return ServiceResult<PosEarnBlockRuleDto>.Fail("Məlumat boşdur.");
            if (!Enum.IsDefined(typeof(PosEarnBlockKind), dto.Kind))
                return ServiceResult<PosEarnBlockRuleDto>.Fail("Qayda növü düzgün deyil.");

            var externalId = Clean(dto.ExternalId, 100) ?? string.Empty;
            var name = Clean(dto.Name, 300);
            if (externalId.Length == 0 && name == null)
                return ServiceResult<PosEarnBlockRuleDto>.Fail("Identifikator və ya ad daxil edilməlidir.");

            if (!await _db.TenantIntegrations.AsNoTracking().AnyAsync(x => x.Id == tenantIntegrationId, ct))
                return ServiceResult<PosEarnBlockRuleDto>.Fail("İnteqrasiya tapılmadı.");

            var existing = await _db.PosEarnBlockRules
                .Where(x => x.TenantIntegrationId == tenantIntegrationId && x.Kind == dto.Kind && x.ExternalId == externalId)
                .ToListAsync(ct);
            // Identifikatorsuz (ada görə) qaydalarda eyni ad təkrar əlavə olunmasın
            var row = externalId.Length > 0
                ? existing.FirstOrDefault()
                : existing.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

            var now = DateTime.UtcNow;
            if (row == null)
            {
                row = new PosEarnBlockRule
                {
                    TenantIntegrationId = tenantIntegrationId,
                    Kind = dto.Kind,
                    ExternalId = externalId,
                    Name = name,
                    RegUserId = userId,
                    RegDate = now,
                    IsActive = true
                };
                _db.PosEarnBlockRules.Add(row);
            }
            else
            {
                row.Name = name ?? row.Name;
                row.IsActive = true;
                row.EditDate = now;
            }

            await _db.SaveChangesAsync(ct);
            return ServiceResult<PosEarnBlockRuleDto>.Ok(new PosEarnBlockRuleDto
            {
                Id = row.Id, Kind = row.Kind, ExternalId = row.ExternalId, Name = row.Name, RegDate = row.RegDate
            });
        }

        public async Task<ServiceResult<bool>> DeleteAsync(int tenantIntegrationId, int id, CancellationToken ct = default)
        {
            var row = await _db.PosEarnBlockRules.FirstOrDefaultAsync(x => x.Id == id && x.TenantIntegrationId == tenantIntegrationId, ct);
            if (row == null) return ServiceResult<bool>.Fail("Qayda tapılmadı.");
            _db.PosEarnBlockRules.Remove(row);
            await _db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }

        public async Task RecordPaymentsAsync(int tenantIntegrationId, IReadOnlyList<IikoOrderPayment> payments, CancellationToken ct = default)
        {
            var incoming = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in payments)
            {
                var id = Clean(p.PaymentTypeId, 100);
                if (id == null) continue;
                var name = Clean(p.PaymentTypeName, 300);
                // Eyni ödəniş növü keş müddətində təkrar yazılmasın
                if (_cache.TryGetValue($"obsp:{tenantIntegrationId}:{id}", out string? cached) && cached == (name ?? "")) continue;
                incoming[id] = name;
            }
            if (incoming.Count == 0) return;

            var ids = incoming.Keys.ToList();
            var existing = await _db.PosObservedPaymentTypes
                .Where(x => x.TenantIntegrationId == tenantIntegrationId && ids.Contains(x.PaymentTypeId))
                .ToListAsync(ct);
            var now = DateTime.UtcNow;

            foreach (var (id, name) in incoming)
            {
                var row = existing.FirstOrDefault(x => string.Equals(x.PaymentTypeId, id, StringComparison.OrdinalIgnoreCase));
                if (row == null)
                {
                    _db.PosObservedPaymentTypes.Add(new PosObservedPaymentType
                    {
                        TenantIntegrationId = tenantIntegrationId,
                        PaymentTypeId = id,
                        Name = name,
                        FirstSeenAtUtc = now,
                        LastSeenAtUtc = now,
                        RegUserId = 1,
                        RegDate = now
                    });
                }
                else
                {
                    row.Name = name ?? row.Name;
                    row.LastSeenAtUtc = now;
                    row.EditDate = now;
                }
            }

            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                // Paralel sifariş eyni növü artıq yazıb (unikal indeks) — növbəti sifarişdə yenilənəcək.
                _logger.LogDebug(ex, "Observed payment types upsert conflict. TenantIntegrationId={Id}", tenantIntegrationId);
                return;
            }

            foreach (var (id, name) in incoming)
                _cache.Set($"obsp:{tenantIntegrationId}:{id}", name ?? "", ObservedCacheTtl);
        }

        private static string? Clean(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var t = s.Trim();
            return t.Length <= max ? t : t[..max];
        }
    }
}
