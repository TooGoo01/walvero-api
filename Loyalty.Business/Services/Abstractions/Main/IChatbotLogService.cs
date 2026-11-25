using Loyalty.Business.Dtos.Chatbot;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Loyalty.Business.Services.Abstractions.Main
{
    /// <summary>AI köməkçi sorğularının logu: yazma, rəy, super admin siyahısı və statistika.</summary>
    public interface IChatbotLogService
    {
        /// <summary>Qeydi yazır və açıq id-ni qaytarır. Yazma uğursuzdursa null (cavab yenə də gedir).</summary>
        Task<Guid?> SaveAsync(ChatLogEntry entry);

        /// <summary>value: 1 / -1 / 0 (rəyi sil). Qeyd tapılmasa false.</summary>
        Task<bool> SetFeedbackAsync(Guid publicId, int value, CancellationToken ct = default);

        Task<ChatLogPageDto> GetPagedAsync(ChatLogFilter filter, CancellationToken ct = default);
        Task<ChatLogStatsDto> GetStatsAsync(int days, CancellationToken ct = default);
    }

    /// <summary>search_offers tool-u: aktiv kampaniyalar (Offers) üzərində axtarış.</summary>
    public interface IAssistantOfferSearch
    {
        Task<System.Collections.Generic.List<OfferResultDto>> SearchAsync(
            string[] keywords, string? placeName, int take = 8, CancellationToken ct = default);
    }
}
