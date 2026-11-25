using Loyalty.Business.Dtos.Chatbot;
using Loyalty.Business.Helpers;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Loyalty.Business.Services.Implementations.Main
{
    /// <summary>
    /// Aktiv kampaniyalar (Offers) üzərində açar söz + məkan adı axtarışı. Ana səhifədəki siyahı ilə eyni
    /// qaydalar (aktiv, tarixi keçməyib/başlayıb) + gizli/silinmiş/deaktiv tenant-ların kampaniyaları çıxarılır.
    /// </summary>
    public class AssistantOfferSearch : IAssistantOfferSearch
    {
        private const string CacheKey = "assistant:offers";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(120);
        private const int MaxDescription = 400;

        private sealed class Row
        {
            public int Id { get; init; }
            public int? TenantId { get; init; }
            public string? TenantName { get; init; }
            public string Title { get; init; } = string.Empty;
            public string? Description { get; init; }
            public string? Terms { get; init; }
            public int? DiscountPercent { get; init; }
            public DateTime? ValidFrom { get; init; }
            public DateTime? ValidTo { get; init; }
            public DateTime RegDate { get; init; }
            public string Haystack { get; init; } = string.Empty;
            public string TenantNorm { get; init; } = string.Empty;
        }

        private readonly LoyaltyWalletDbContext _db;
        private readonly IMemoryCache _cache;

        public AssistantOfferSearch(LoyaltyWalletDbContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        public async Task<List<OfferResultDto>> SearchAsync(
            string[] keywords, string? placeName, int take = 8, CancellationToken ct = default)
        {
            var rows = await GetRowsAsync(ct);
            var now = DateTime.UtcNow;

            // Tarix yoxlaması cache-dən sonra: cache ömrü ərzində bitən kampaniya göstərilməsin.
            IEnumerable<Row> active = rows.Where(r =>
                (r.ValidTo == null || r.ValidTo >= now) && (r.ValidFrom == null || r.ValidFrom <= now));

            if (!string.IsNullOrWhiteSpace(placeName))
            {
                var place = ReferencePlaceRanking.Compact(placeName);
                if (place.Length > 0)
                    active = active.Where(r => r.TenantNorm.Length > 0 &&
                        (r.TenantNorm.Contains(place, StringComparison.Ordinal) ||
                         place.Contains(r.TenantNorm, StringComparison.Ordinal)));
            }

            var tokens = (keywords ?? Array.Empty<string>())
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(ReferencePlaceRanking.Normalize)
                .Where(k => k.Length > 1)
                .Distinct()
                .ToList();

            IEnumerable<Row> ordered;
            if (tokens.Count == 0)
            {
                ordered = active.OrderByDescending(r => r.RegDate).ThenByDescending(r => r.Id);
            }
            else
            {
                ordered = active
                    .Select(r => (Row: r, Score: tokens.Count(t => r.Haystack.Contains(t, StringComparison.Ordinal))))
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Row.RegDate)
                    .Select(x => x.Row);
            }

            return ordered.Take(Math.Clamp(take, 1, 20)).Select(r => new OfferResultDto
            {
                TenantId = r.TenantId,
                Place = r.TenantName,
                Title = r.Title,
                Description = r.Description,
                DiscountPercent = r.DiscountPercent,
                ValidTo = r.ValidTo,
                Terms = r.Terms
            }).ToList();
        }

        private async Task<List<Row>> GetRowsAsync(CancellationToken ct)
        {
            if (_cache.TryGetValue(CacheKey, out List<Row>? cached) && cached is not null)
                return cached;

            var raw = await _db.Offers.AsNoTracking()
                .Where(o => o.IsActive)
                .Where(o => o.Tenant == null || (o.Tenant.IsActive && !o.Tenant.IsDeleted && !o.Tenant.HideInApp))
                .Select(o => new
                {
                    o.Id, o.TenantId,
                    TenantName = o.Tenant != null ? o.Tenant.CompanyName : null,
                    o.AzTitle, o.EnTitle, o.RuTitle,
                    o.AzDescription, o.EnDescription, o.RuDescription,
                    o.AzTerms, o.EnTerms, o.RuTerms,
                    o.DiscountPercent, o.ValidFrom, o.ValidTo, o.RegDate
                })
                .ToListAsync(ct);

            var rows = raw.Select(o => new Row
            {
                Id = o.Id,
                TenantId = o.TenantId,
                TenantName = o.TenantName,
                Title = First(o.AzTitle, o.EnTitle, o.RuTitle) ?? string.Empty,
                Description = Truncate(First(o.AzDescription, o.EnDescription, o.RuDescription)),
                Terms = Truncate(First(o.AzTerms, o.EnTerms, o.RuTerms)),
                DiscountPercent = o.DiscountPercent,
                ValidFrom = o.ValidFrom,
                ValidTo = o.ValidTo,
                RegDate = o.RegDate,
                // Axtarış bütün dillərdəki mətn üzərində gedir (istifadəçi istənilən dildə soruşa bilər).
                Haystack = ReferencePlaceRanking.Normalize(string.Join(' ',
                    o.TenantName, o.AzTitle, o.EnTitle, o.RuTitle,
                    o.AzDescription, o.EnDescription, o.RuDescription)),
                TenantNorm = ReferencePlaceRanking.Compact(o.TenantName)
            }).ToList();

            _cache.Set(CacheKey, rows, CacheTtl);
            return rows;
        }

        private static string? First(params string?[] values)
            => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

        private static string? Truncate(string? s)
            => s is null || s.Length <= MaxDescription ? s : s[..MaxDescription] + "…";
    }
}
