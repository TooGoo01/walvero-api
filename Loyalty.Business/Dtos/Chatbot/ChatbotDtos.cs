using System.Collections.Generic;

namespace Loyalty.Business.Dtos.Chatbot
{
    /// <summary>Flutter-dən gələn chatbot sorğusu. Backend stateless — tam mesaj tarixçəsi göndərilir.</summary>
    public class ChatbotAskRequest
    {
        public List<ChatMessageDto> Messages { get; set; } = new();
        public double? Lat { get; set; }   // "mənə yaxın" üçün cihaz GPS-i (opsional)
        public double? Lng { get; set; }
        public string? City { get; set; }  // opsional şəhər ipucu
    }

    public class ChatMessageDto
    {
        public string Role { get; set; } = "user";   // "user" | "assistant"
        public string Content { get; set; } = string.Empty;
    }

    /// <summary>Chatbot cavabı: təbii-dil mətn + (varsa) struktur məkan kartları.</summary>
    public class AssistantReply
    {
        public string Reply { get; set; } = string.Empty;
        public List<PlaceResultDto> Places { get; set; } = new();
        /// <summary>Davam sualları (istifadəçinin dilində, max 3) — app chip kimi göstərir.</summary>
        public List<string> Suggestions { get; set; } = new();
        /// <summary>Bu cavabın log id-si — rəy (👍/👎) göndərmək üçün. Log yazıla bilməyibsə null.</summary>
        public System.Guid? LogId { get; set; }
    }

    /// <summary>Cavaba rəy: Value 1 = faydalı, -1 = faydasız, 0 = rəyi geri götür.</summary>
    public class ChatbotFeedbackRequest
    {
        public System.Guid LogId { get; set; }
        public int Value { get; set; }
    }

    /// <summary>
    /// Streaming (SSE) hadisəsi. Type: "status" (tool işləyir; Kind = places|menu|offers|account),
    /// "delta" (cavab mətninin növbəti parçası; Text), "reset" (indiyə qədər göstərilən mətni sil).
    /// Yekun cavab ayrıca "done" hadisəsi ilə <see cref="AssistantReply"/> kimi gedir.
    /// </summary>
    public class AssistantStreamEvent
    {
        public string Type { get; set; } = string.Empty;
        public string? Text { get; set; }
        public string? Kind { get; set; }

        public static AssistantStreamEvent Delta(string text) => new() { Type = "delta", Text = text };
        public static AssistantStreamEvent Status(string kind) => new() { Type = "status", Kind = kind };
        public static AssistantStreamEvent Reset() => new() { Type = "reset" };
    }

    /// <summary>search_offers tool nəticəsi — aktiv kampaniya.</summary>
    public class OfferResultDto
    {
        public int? TenantId { get; set; }
        public string? Place { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Description { get; set; }
        public int? DiscountPercent { get; set; }
        public System.DateTime? ValidTo { get; set; }
        public string? Terms { get; set; }
    }

    // ---- Log (super admin analitika) ----
    public class ChatLogToolDto
    {
        public string Name { get; set; } = string.Empty;
        public string? Args { get; set; }
        public long Ms { get; set; }
        /// <summary>Axtarış tool-larında nəticə sayı; digərlərində null.</summary>
        public int? Count { get; set; }
    }

    public class ChatLogEntry
    {
        public string Question { get; set; } = string.Empty;
        public string? Reply { get; set; }
        public int? UserId { get; set; }
        public bool IsAuth { get; set; }
        public bool HasGeo { get; set; }
        public bool Streamed { get; set; }
        public int Iterations { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int DurationMs { get; set; }
        public int PlacesCount { get; set; }
        public string? Error { get; set; }
        public string? Deployment { get; set; }
        public List<ChatLogToolDto> Tools { get; set; } = new();
    }

    public class ChatLogFilter
    {
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 50;
        /// <summary>all | error | noresult | up | down</summary>
        public string? Kind { get; set; }
        public string? Search { get; set; }
        public int? Days { get; set; }
    }

    public class ChatLogItemDto
    {
        public System.Guid Id { get; set; }
        public System.DateTime AskedAt { get; set; }
        public int? UserId { get; set; }
        public bool IsAuth { get; set; }
        public string Question { get; set; } = string.Empty;
        public string? Reply { get; set; }
        public string? ToolNames { get; set; }
        public string? ToolsJson { get; set; }
        public int Iterations { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public int DurationMs { get; set; }
        public int PlacesCount { get; set; }
        public bool HasGeo { get; set; }
        public bool Streamed { get; set; }
        public bool NoResult { get; set; }
        public string? Error { get; set; }
        public short? Feedback { get; set; }
    }

    public class ChatLogPageDto
    {
        public int Total { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public List<ChatLogItemDto> Items { get; set; } = new();
    }

    public class ChatLogDayDto
    {
        public System.DateTime Day { get; set; }
        public int Count { get; set; }
        public int Errors { get; set; }
        public int NoResult { get; set; }
    }

    public class ChatLogStatsDto
    {
        public int Days { get; set; }
        public int Total { get; set; }
        public int Errors { get; set; }
        public int NoResult { get; set; }
        public int ThumbsUp { get; set; }
        public int ThumbsDown { get; set; }
        public int UniqueUsers { get; set; }
        public int AnonymousCount { get; set; }
        public double AvgDurationMs { get; set; }
        public long PromptTokens { get; set; }
        public long CompletionTokens { get; set; }
        public List<ChatLogDayDto> ByDay { get; set; } = new();
    }

    /// <summary>search_places tool-unun daxili sorğu modeli (model tərəfindən doldurulur).</summary>
    public class PlaceSearchQuery
    {
        public string[] Keywords { get; set; } = System.Array.Empty<string>();
        public string? CategoryName { get; set; }
        public string? City { get; set; }
        public double? Lat { get; set; }
        public double? Lng { get; set; }
        public double? RadiusKm { get; set; }
        public int Take { get; set; } = 8;
    }

    /// <summary>Bir məkan nəticəsi — Flutter kart kimi göstərir.</summary>
    public class PlaceResultDto
    {
        public int TenantId { get; set; }
        public int BranchId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? CategoryName { get; set; }
        public string? Address { get; set; }
        public double? DistanceKm { get; set; }
        public string? Keywords { get; set; }
        /// <summary>Sorğu tokenlərinə uyğun gələn menyu kateqoriyaları (AI əsaslandırması üçün), max 3.</summary>
        public List<string>? MenuHints { get; set; }
        public string? Phone { get; set; }
        public string? LogoUrl { get; set; }
        public string? LocationUrl { get; set; }
        /// <summary>Walvero-dakı məkanlar avto-verified; reference place-lərdə admin flag-ı.
        /// App-da logo küncündə mavi check kimi göstərilir.</summary>
        public bool Verified { get; set; } = true;
        /// <summary>true → xarici reference place (app-da kartı/menyusu yoxdur, yalnız məlumat).</summary>
        public bool NotInApp { get; set; } = false;
        public PlaceMenuDto Menu { get; set; } = new();
    }

    public class PlaceMenuDto
    {
        public bool InApp { get; set; }              // true → app-daxili menyu (tenantSlug/branchSlug)
        public string? TenantSlug { get; set; }
        public string? BranchSlug { get; set; }
        public string? ExternalMenuUrl { get; set; } // fallback xarici link
    }

    /// <summary>search_menu_items tool sorğusu — yeməyə/məhsula görə məkan axtarışı.</summary>
    public class MenuItemSearchQuery
    {
        public string[] Keywords { get; set; } = System.Array.Empty<string>(); // yemək adı: "lazanya", "vegan burger"
        /// <summary>Konkret məkan/filial adı — user "X-də Y neçəyədir?" soruşanda nəticələri o məkana daraldır.</summary>
        public string? PlaceName { get; set; }
        public double? Lat { get; set; }
        public double? Lng { get; set; }
        public double? RadiusKm { get; set; }
        public int Take { get; set; } = 8;
    }

    /// <summary>Menyu axtarışı nəticəsi: uyğun yemək + onu satan məkan (Flutter kartı = Place).</summary>
    public class MenuItemResultDto
    {
        public PlaceResultDto Place { get; set; } = new();
        public string DishName { get; set; } = string.Empty;
        public string? Description { get; set; }
        /// <summary>Effektiv (satış) qiymət — endirim varsa endirimli.</summary>
        public double Price { get; set; }
        /// <summary>Endirim aktivdirsə adi (endirimsiz) qiymət; yoxdursa null.</summary>
        public double? RegularPrice { get; set; }
        public string? CurrencySign { get; set; }
    }

    // ---- Şəxsi hesab tool-larının nəticələri (AI-a JSON kimi qaytarılır) ----
    public class MyCardDto
    {
        public int TenantId { get; set; }
        public string TenantName { get; set; } = string.Empty;
        public string ProgramName { get; set; } = string.Empty;
        public decimal CurrentPoints { get; set; }
        public int CurrentSteps { get; set; }
        public int CompletedCycles { get; set; }
    }

    public class MyTransactionDto
    {
        public string TenantName { get; set; } = string.Empty;
        public string? BranchName { get; set; }
        public string Type { get; set; } = string.Empty;      // Earned/Redeemed/Bonus/...
        public decimal Points { get; set; }
        public decimal? Amount { get; set; }
        public decimal BalanceAfter { get; set; }
        public System.DateTimeOffset OccurredAt { get; set; }
    }
}
