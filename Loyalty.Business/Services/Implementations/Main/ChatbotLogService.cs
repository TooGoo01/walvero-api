using Loyalty.Business.Dtos.Chatbot;
using Loyalty.Business.Services.Abstractions.Main;
using Loyalty.DataAccess.Context;
using Loyalty.DataAccess.Entities.Main;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Loyalty.Business.Services.Implementations.Main
{
    public class ChatbotLogService : IChatbotLogService
    {
        // Axtarış tool-ları: bunların hamısı boş qayıdıbsa sorğu "nəticəsiz" sayılır.
        private static readonly string[] SearchTools =
        {
            "search_places", "search_menu_items", "search_reference_places", "search_offers"
        };

        private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        private readonly IServiceScopeFactory _scopes;
        private readonly LoyaltyWalletDbContext _db;
        private readonly ILogger<ChatbotLogService> _logger;

        public ChatbotLogService(IServiceScopeFactory scopes, LoyaltyWalletDbContext db, ILogger<ChatbotLogService> logger)
        {
            _scopes = scopes;
            _db = db;
            _logger = logger;
        }

        public async Task<Guid?> SaveAsync(ChatLogEntry entry)
        {
            try
            {
                // Ayrı scope: sorğunun öz DbContext-i tool-lardan sonra hansı vəziyyətdə olursa olsun log yazılsın.
                // CancellationToken ötürülmür — istifadəçi bağlantını kəssə də qeyd itməsin.
                await using var scope = _scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<LoyaltyWalletDbContext>();

                var searches = entry.Tools.Where(t => SearchTools.Contains(t.Name)).ToList();
                var log = new AiChatLog
                {
                    PublicId = Guid.NewGuid(),
                    AskedAt = DateTime.UtcNow,
                    UserId = entry.UserId,
                    IsAuth = entry.IsAuth,
                    Question = Truncate(entry.Question, 1000) ?? string.Empty,
                    Reply = Truncate(entry.Reply, 4000),
                    ToolNames = Truncate(string.Join(",", entry.Tools.Select(t => t.Name)), 300),
                    ToolsJson = entry.Tools.Count == 0 ? null : JsonSerializer.Serialize(entry.Tools, JsonOpts),
                    Iterations = entry.Iterations,
                    PromptTokens = entry.PromptTokens,
                    CompletionTokens = entry.CompletionTokens,
                    DurationMs = entry.DurationMs,
                    PlacesCount = entry.PlacesCount,
                    HasGeo = entry.HasGeo,
                    Streamed = entry.Streamed,
                    NoResult = searches.Count > 0 && searches.All(t => (t.Count ?? 0) == 0),
                    Error = Truncate(entry.Error, 50),
                    Deployment = Truncate(entry.Deployment, 100)
                };

                db.AiChatLogs.Add(log);
                await db.SaveChangesAsync();
                return log.PublicId;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Chatbot log could not be saved.");
                return null;
            }
        }

        public async Task<bool> SetFeedbackAsync(Guid publicId, int value, CancellationToken ct = default)
        {
            var log = await _db.AiChatLogs.FirstOrDefaultAsync(l => l.PublicId == publicId, ct);
            if (log is null) return false;

            log.Feedback = value > 0 ? (short)1 : value < 0 ? (short)-1 : null;
            log.FeedbackAt = log.Feedback is null ? null : DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return true;
        }

        public async Task<ChatLogPageDto> GetPagedAsync(ChatLogFilter filter, CancellationToken ct = default)
        {
            var page = Math.Max(1, filter.Page);
            var pageSize = Math.Clamp(filter.PageSize, 1, 200);

            var q = _db.AiChatLogs.AsNoTracking();
            if (filter.Days is > 0)
            {
                var since = DateTime.UtcNow.AddDays(-filter.Days.Value);
                q = q.Where(l => l.AskedAt >= since);
            }

            q = (filter.Kind ?? "all").ToLowerInvariant() switch
            {
                "error" => q.Where(l => l.Error != null),
                "noresult" => q.Where(l => l.NoResult),
                "up" => q.Where(l => l.Feedback == 1),
                "down" => q.Where(l => l.Feedback == -1),
                _ => q
            };

            if (!string.IsNullOrWhiteSpace(filter.Search))
            {
                var s = filter.Search.Trim();
                q = q.Where(l => l.Question.Contains(s));
            }

            var total = await q.CountAsync(ct);
            var items = await q
                .OrderByDescending(l => l.AskedAt)
                .ThenByDescending(l => l.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(l => new ChatLogItemDto
                {
                    Id = l.PublicId,
                    AskedAt = l.AskedAt,
                    UserId = l.UserId,
                    IsAuth = l.IsAuth,
                    Question = l.Question,
                    Reply = l.Reply,
                    ToolNames = l.ToolNames,
                    ToolsJson = l.ToolsJson,
                    Iterations = l.Iterations,
                    PromptTokens = l.PromptTokens,
                    CompletionTokens = l.CompletionTokens,
                    DurationMs = l.DurationMs,
                    PlacesCount = l.PlacesCount,
                    HasGeo = l.HasGeo,
                    Streamed = l.Streamed,
                    NoResult = l.NoResult,
                    Error = l.Error,
                    Feedback = l.Feedback
                })
                .ToListAsync(ct);

            return new ChatLogPageDto { Total = total, Page = page, PageSize = pageSize, Items = items };
        }

        public async Task<ChatLogStatsDto> GetStatsAsync(int days, CancellationToken ct = default)
        {
            days = Math.Clamp(days, 1, 90);
            var since = DateTime.UtcNow.Date.AddDays(-(days - 1));
            var q = _db.AiChatLogs.AsNoTracking().Where(l => l.AskedAt >= since);

            var byDay = await q
                .GroupBy(l => l.AskedAt.Date)
                .Select(g => new ChatLogDayDto
                {
                    Day = g.Key,
                    Count = g.Count(),
                    Errors = g.Count(l => l.Error != null),
                    NoResult = g.Count(l => l.NoResult)
                })
                .OrderBy(d => d.Day)
                .ToListAsync(ct);

            var totals = await q
                .GroupBy(l => 1)
                .Select(g => new
                {
                    Total = g.Count(),
                    Up = g.Count(l => l.Feedback == 1),
                    Down = g.Count(l => l.Feedback == -1),
                    Anonymous = g.Count(l => l.UserId == null),
                    AvgMs = g.Average(l => (double)l.DurationMs),
                    Prompt = g.Sum(l => (long)l.PromptTokens),
                    Completion = g.Sum(l => (long)l.CompletionTokens)
                })
                .FirstOrDefaultAsync(ct);

            var uniqueUsers = await q.Where(l => l.UserId != null).Select(l => l.UserId).Distinct().CountAsync(ct);

            return new ChatLogStatsDto
            {
                Days = days,
                Total = totals?.Total ?? 0,
                Errors = byDay.Sum(d => d.Errors),
                NoResult = byDay.Sum(d => d.NoResult),
                ThumbsUp = totals?.Up ?? 0,
                ThumbsDown = totals?.Down ?? 0,
                UniqueUsers = uniqueUsers,
                AnonymousCount = totals?.Anonymous ?? 0,
                AvgDurationMs = Math.Round(totals?.AvgMs ?? 0),
                PromptTokens = totals?.Prompt ?? 0,
                CompletionTokens = totals?.Completion ?? 0,
                ByDay = byDay
            };
        }

        private static string? Truncate(string? s, int max)
            => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];
    }
}
