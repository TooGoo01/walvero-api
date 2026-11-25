using Loyalty.DataAccess.Abstractions;
using Loyalty.DataAccess.Entities.Base;

namespace Loyalty.DataAccess.Entities.Main
{
    /// <summary>
    /// AI köməkçiyə verilən bir sualın qeydi (analitika + keyfiyyət ölçümü üçün).
    /// Simulyator sorğuları yazılmır — yalnız real `/api/chatbot/Ask` və `AskStream`.
    /// </summary>
    public class AiChatLog : EntityBase, IEntity
    {
        /// <summary>App-a qaytarılan açıq id (rəy üçün) — ardıcıl Id təxmin edilməsin deyə Guid.</summary>
        public Guid PublicId { get; set; }

        public DateTime AskedAt { get; set; }

        /// <summary>Daxil olmuş istifadəçinin id-si; anonim sorğuda null.</summary>
        public int? UserId { get; set; }
        public bool IsAuth { get; set; }

        public string Question { get; set; } = string.Empty;
        public string? Reply { get; set; }

        /// <summary>Çağırılan tool-ların adları, vergüllə (filtr üçün).</summary>
        public string? ToolNames { get; set; }

        /// <summary>Tool çağırışları: [{name,args,ms,count}] JSON.</summary>
        public string? ToolsJson { get; set; }

        public int Iterations { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int DurationMs { get; set; }
        public int PlacesCount { get; set; }

        /// <summary>Sorğuda cihaz koordinatı var idi (koordinatın özü saxlanmır).</summary>
        public bool HasGeo { get; set; }
        public bool Streamed { get; set; }

        /// <summary>Axtarış tool-ları çağırılıb, amma heç biri nəticə qaytarmayıb.</summary>
        public bool NoResult { get; set; }

        /// <summary>Xəta kodu (http_error, max_iterations, length, exception, ...) və ya null.</summary>
        public string? Error { get; set; }

        public string? Deployment { get; set; }

        /// <summary>İstifadəçi rəyi: 1 = faydalı, -1 = faydasız, null = rəy yoxdur.</summary>
        public short? Feedback { get; set; }
        public DateTime? FeedbackAt { get; set; }
    }
}
